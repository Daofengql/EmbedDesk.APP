using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EmbedDesk.Infrastructure.Remote;

namespace EmbedDesk.App.RemoteDesktop;

public sealed record DesktopCapture(byte[] PngBytes, int Width, int Height, long FrameSequence);

/// <summary>Provider-neutral desktop automation boundary. Coordinates are remote pixels.</summary>
public interface IDesktopAutomationSession
{
    string Protocol { get; }
    bool IsConnected { get; }
    int Width { get; }
    int Height { get; }
    long FrameSequence { get; }
    Task<DesktopCapture> CaptureAsync(long afterFrameSequence, int waitMs, CancellationToken cancellationToken = default);
    Task PointerAsync(int x, int y, string action, string button, int amount, CancellationToken cancellationToken = default);
    Task KeyAsync(string key, string action, CancellationToken cancellationToken = default);
    Task HotkeyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken = default);
    Task TextAsync(string text, CancellationToken cancellationToken = default);
    Task ReleaseAllAsync(CancellationToken cancellationToken = default);
}

/// <summary>VNC automation over the visible session's RFB client.</summary>
public sealed class VncDesktopAutomationSession(VncClient client) : IDesktopAutomationSession
{
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly HashSet<uint> _pressedKeys = [];
    private byte _buttons;
    private int _lastX, _lastY;
    private bool _disposed;

    public string Protocol => "vnc";
    public bool IsConnected => !_disposed && client.IsConnected;
    public int Width => client.Width;
    public int Height => client.Height;
    public long FrameSequence => client.FrameSequence;

    public async Task<DesktopCapture> CaptureAsync(long afterFrameSequence, int waitMs, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var snapshot = await client.CaptureSnapshotAsync(afterFrameSequence, waitMs, cancellationToken);
        var png = await Task.Run(() => EncodePng(snapshot), cancellationToken);
        return new DesktopCapture(png, snapshot.Width, snapshot.Height, snapshot.FrameSequence);
    }

    public async Task PointerAsync(int x, int y, string action, string button, int amount,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var normalized = (action ?? string.Empty).Trim().ToLowerInvariant();
        var mask = ParseButton(button);
        if (normalized is not ("move" or "down" or "up" or "click" or "double_click" or "scroll"))
            throw new ArgumentException("action must be move, down, up, click, double_click or scroll.");
        if (normalized is not ("move" or "scroll") && mask == 0)
            throw new ArgumentException("button must be left, middle or right.");
        ValidateCoordinates(x, y);
        await _inputGate.WaitAsync(cancellationToken);
        try
        {
            _lastX = x; _lastY = y;
            switch (normalized)
            {
                case "move":
                    await client.SendPointerAsync(x, y, _buttons, cancellationToken);
                    break;
                case "down":
                    _buttons |= mask;
                    await client.SendPointerAsync(x, y, _buttons, cancellationToken);
                    break;
                case "up":
                    _buttons &= (byte)~mask;
                    await client.SendPointerAsync(x, y, _buttons, cancellationToken);
                    break;
                case "click":
                case "double_click":
                {
                    var count = normalized == "double_click" ? 2 : 1;
                    for (var i = 0; i < count; i++)
                    {
                        await client.SendPointerAsync(x, y, (byte)(_buttons | mask), cancellationToken);
                        await client.SendPointerAsync(x, y, _buttons, cancellationToken);
                        if (i + 1 < count) await Task.Delay(70, cancellationToken);
                    }
                    break;
                }
                case "scroll":
                {
                    var notches = Math.Clamp(amount, -20, 20);
                    if (notches == 0) throw new ArgumentException("amount must be non-zero for scroll.");
                    for (var i = 0; i < Math.Abs(notches); i++)
                    {
                        var wheel = notches > 0 ? (byte)8 : (byte)16;
                        await client.SendPointerAsync(x, y, (byte)(_buttons | wheel), cancellationToken);
                        await client.SendPointerAsync(x, y, _buttons, cancellationToken);
                        await Task.Delay(20, cancellationToken);
                    }
                    break;
                }
            }
        }
        finally { _inputGate.Release(); }
    }

    public async Task KeyAsync(string key, string action, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        var keysym = ParseKeySym(key);
        var normalized = (action ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is not ("press" or "down" or "up")) throw new ArgumentException("action must be press, down or up.");
        await _inputGate.WaitAsync(cancellationToken);
        try
        {
            if (normalized is "press" or "down")
            {
                await client.SendKeyAsync(keysym, true, cancellationToken);
                if (normalized == "down") _pressedKeys.Add(keysym);
            }
            if (normalized is "press" or "up")
            {
                await client.SendKeyAsync(keysym, false, cancellationToken);
                _pressedKeys.Remove(keysym);
            }
        }
        finally { _inputGate.Release(); }
    }

    public async Task HotkeyAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        if (keys is null || keys.Count is < 1 or > 8) throw new ArgumentException("keys must contain 1-8 key names.");
        var symbols = keys.Select(ParseKeySym).ToArray();
        await _inputGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var keysym in symbols)
            {
                await client.SendKeyAsync(keysym, true, cancellationToken);
                _pressedKeys.Add(keysym);
            }
            for (var i = symbols.Length - 1; i >= 0; i--)
            {
                await client.SendKeyAsync(symbols[i], false, cancellationToken);
                _pressedKeys.Remove(symbols[i]);
            }
        }
        finally { _inputGate.Release(); }
    }

    public async Task TextAsync(string text, CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        if (string.IsNullOrEmpty(text)) throw new ArgumentException("text is required.");
        if (text.Length > 4096) throw new ArgumentOutOfRangeException(nameof(text), "text is limited to 4096 UTF-16 code units per call.");
        await _inputGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var rune in text.EnumerateRunes())
            {
                var keysym = rune.Value <= 255 ? (uint)rune.Value : (uint)(0x01000000 | rune.Value);
                await client.SendKeyAsync(keysym, true, cancellationToken);
                await client.SendKeyAsync(keysym, false, cancellationToken);
            }
        }
        finally { _inputGate.Release(); }
    }

    public async Task ReleaseAllAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        await _inputGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var keysym in _pressedKeys.Reverse().ToArray())
                try { await client.SendKeyAsync(keysym, false, cancellationToken); } catch { }
            _pressedKeys.Clear();
            try { await client.SendPointerAsync(_lastX, _lastY, 0, cancellationToken); } catch { }
            _buttons = 0;
        }
        finally { _inputGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        try { await ReleaseAllAsync(); } catch { }
        _disposed = true;
        _inputGate.Dispose();
    }

    private void EnsureConnected()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!client.IsConnected) throw new IOException("DESKTOP_SESSION_CLOSED: VNC session is not connected.");
    }

    private void ValidateCoordinates(int x, int y)
    {
        var width = client.Width; var height = client.Height;
        if (width <= 0 || height <= 0) throw new IOException("DESKTOP_NOT_READY: VNC framebuffer dimensions are unavailable.");
        if (x < 0 || y < 0 || x >= width || y >= height)
            throw new ArgumentOutOfRangeException(nameof(x), $"DESKTOP_COORDINATES_OUT_OF_RANGE: point ({x},{y}) is outside {width}x{height}.");
    }

    private static byte ParseButton(string value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "left" or "l" => 1,
        "middle" or "m" => 2,
        "right" or "r" => 4,
        "none" or "" => 0,
        _ => throw new ArgumentException("button must be left, middle or right.")
    };

    private static uint ParseKeySym(string value)
    {
        var key = (value ?? string.Empty).Trim();
        var normalized = key.ToLowerInvariant();
        var named = normalized switch
        {
            "backspace" or "back" => 0xff08u,
            "tab" => 0xff09u,
            "enter" or "return" => 0xff0du,
            "escape" or "esc" => 0xff1bu,
            "space" => 0x20u,
            "home" => 0xff50u,
            "left" => 0xff51u,
            "up" => 0xff52u,
            "right" => 0xff53u,
            "down" => 0xff54u,
            "pageup" or "page_up" => 0xff55u,
            "pagedown" or "page_down" => 0xff56u,
            "end" => 0xff57u,
            "insert" => 0xff63u,
            "delete" or "del" => 0xffffu,
            "shift" => 0xffe1u,
            "control" or "ctrl" => 0xffe3u,
            "alt" => 0xffe9u,
            "win" or "meta" => 0xffebu,
            "capslock" or "caps_lock" => 0xffe5u,
            "numlock" or "num_lock" => 0xff7fu,
            _ => 0u
        };
        if (named != 0) return named;
        if (normalized.Length is >= 2 and <= 3 && normalized[0] == 'f' && int.TryParse(normalized[1..], out var function) && function is >= 1 and <= 24)
            return (uint)(0xffbe + function - 1);
        var runes = key.EnumerateRunes().ToArray();
        if (runes.Length != 1) throw new ArgumentException($"Unsupported key name: {value}");
        return runes[0].Value <= 255 ? (uint)runes[0].Value : (uint)(0x01000000 | runes[0].Value);
    }

    private static byte[] EncodePng(VncSnapshot snapshot)
    {
        var source = BitmapSource.Create(snapshot.Width, snapshot.Height, 96, 96, PixelFormats.Bgr32, null,
            snapshot.Pixels, snapshot.Width * 4);
        source.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}