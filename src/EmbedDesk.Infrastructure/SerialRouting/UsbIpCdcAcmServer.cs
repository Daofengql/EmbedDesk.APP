using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EmbedDesk.Infrastructure.Serial;

namespace EmbedDesk.Infrastructure.SerialRouting;

public static class UsbIpCdcAcmConstants
{
    public const ushort VendorId = 0x1209;
    public const ushort ProductId = 0xED01;
    public const ushort BcdDevice = 0x0100;
    public const ushort ProtocolVersion = 0x0111;
    public const int UsbSpeedHigh = 3;
    public const int MaxQueuedToHostBytes = 256 * 1024;
}

/// <summary>
/// Pure-C# software USB CDC-ACM device exposed over the USB/IP v1.1.1 protocol to Windows usbip2_ude + inbox usbser.sys.
/// Wire constants adapted from vadimgrn/usbip-win2 (BSD-2-Clause, commit 77a781ea).
/// </summary>
public sealed class UsbIpCdcAcmDevice
{
    private const int ErrPipe = -32;       // -EPIPE (USB STALL)
    private const int ErrConnReset = -104; // -ECONNRESET (URB unlinked)

    private readonly object _sync = new();
    private readonly Queue<byte[]> _toHostChunks = new();
    private int _toHostQueuedBytes;
    private readonly List<PendingInUrb> _pendingBulkIn = [];
    private readonly List<PendingInUrb> _pendingIntIn = [];

    private UsbIpClientConnection? _connection;
    private byte _configurationValue = 1;
    private int _baudRate = 115200;
    private int _dataBits = 8;
    private Parity _parity = Parity.None;
    private StopBits _stopBits = StopBits.One;
    private bool _dtr;
    private bool _rts;
    private bool _hostReady;
    private bool _clientOpen;
    private long _droppedToHostBytes;
    private ushort _lastNotifiedSerialState;

    public UsbIpCdcAcmDevice(string busId, int deviceSlot, string serialNumber)
    {
        BusId = busId;
        DeviceSlot = deviceSlot;
        SerialNumber = serialNumber;
        DeviceId = (1u << 16) | (uint)(deviceSlot & 0xFFFF);
    }

    public string BusId { get; }
    public int DeviceSlot { get; }
    public uint DeviceId { get; }
    public string SerialNumber { get; }

    public bool IsConnected
    {
        get { lock (_sync) return _connection is not null; }
    }

    public long DroppedBytes => Interlocked.Read(ref _droppedToHostBytes);

    public VirtualSerialPeerState PeerState
    {
        get
        {
            lock (_sync)
            {
                return new VirtualSerialPeerState(_clientOpen, _baudRate, _dataBits, _parity, _stopBits, _dtr, _rts);
            }
        }
    }

    /// <summary>Bytes written by external Windows applications into this virtual COM port (Host -> Virtual Device).</summary>
    public event EventHandler<ReadOnlyMemory<byte>>? DataReceivedFromCom;

    /// <summary>Raised synchronously or on worker thread whenever the external app changes open state, baud/framing, or DTR/RTS.</summary>
    public event EventHandler<VirtualSerialPeerState>? PeerStateChanged;

    /// <summary>Raised when the kernel USB/IP connection attaches or detaches.</summary>
    public event EventHandler<bool>? ConnectionChanged;

    /// <summary>Queues bytes from EmbedDesk into the virtual COM port so external Windows software reads them.</summary>
    public int EnqueueToCom(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0;

        List<(UsbIpClientConnection Conn, uint Seqnum, byte[] Payload)> completions = [];
        lock (_sync)
        {
            var offset = 0;
            // Deliver directly into any waiting Bulk IN URBs first for lowest latency.
            while (offset < data.Length && _pendingBulkIn.Count > 0 && _connection is not null)
            {
                var urb = _pendingBulkIn[0];
                _pendingBulkIn.RemoveAt(0);
                var take = Math.Min(urb.MaxLength, data.Length - offset);
                var payload = data.Slice(offset, take).ToArray();
                completions.Add((_connection, urb.Seqnum, payload));
                offset += take;
            }

            if (offset < data.Length)
            {
                var remaining = data.Length - offset;
                if (_toHostQueuedBytes + remaining > UsbIpCdcAcmConstants.MaxQueuedToHostBytes)
                {
                    var overflow = (_toHostQueuedBytes + remaining) - UsbIpCdcAcmConstants.MaxQueuedToHostBytes;
                    DropOldestLocked(overflow);
                }

                var chunk = data[offset..].ToArray();
                if (chunk.Length > UsbIpCdcAcmConstants.MaxQueuedToHostBytes)
                {
                    var dropped = chunk.Length - UsbIpCdcAcmConstants.MaxQueuedToHostBytes;
                    Interlocked.Add(ref _droppedToHostBytes, dropped);
                    chunk = chunk[^UsbIpCdcAcmConstants.MaxQueuedToHostBytes..];
                }

                _toHostChunks.Enqueue(chunk);
                _toHostQueuedBytes += chunk.Length;
            }
        }

        foreach (var (conn, seqnum, payload) in completions)
        {
            _ = conn.SendRetSubmitAsync(seqnum, 0, payload);
        }

        return data.Length;
    }

    /// <summary>Clears any buffered data waiting to be read by the Windows application.</summary>
    public void DiscardPendingOutput()
    {
        lock (_sync)
        {
            _toHostChunks.Clear();
            _toHostQueuedBytes = 0;
        }
    }

    /// <summary>Updates virtual DCD / DSR carrier status sent over the CDC Interrupt IN endpoint.</summary>
    public void SetReady(bool ready)
    {
        (UsbIpClientConnection Conn, uint Seqnum, byte[] Payload)? notification = null;
        lock (_sync)
        {
            _hostReady = ready;
            var stateBits = ready ? (ushort)0x0003 : (ushort)0x0000; // bit 0 = DCD (bRxCarrier), bit 1 = DSR (bTxCarrier)
            if (stateBits != _lastNotifiedSerialState && _pendingIntIn.Count > 0 && _connection is not null)
            {
                var urb = _pendingIntIn[0];
                _pendingIntIn.RemoveAt(0);
                _lastNotifiedSerialState = stateBits;
                notification = (_connection, urb.Seqnum, BuildSerialStateNotification(stateBits));
            }
        }

        if (notification is { } n)
            _ = n.Conn.SendRetSubmitAsync(n.Seqnum, 0, n.Payload);
    }

    internal bool TryAttachConnection(UsbIpClientConnection connection)
    {
        lock (_sync)
        {
            if (_connection is not null) return false;
            _connection = connection;
            _pendingBulkIn.Clear();
            _pendingIntIn.Clear();
            _clientOpen = false;
            _lastNotifiedSerialState = 0;
        }
        ConnectionChanged?.Invoke(this, true);
        return true;
    }

    internal void DetachConnection(UsbIpClientConnection connection)
    {
        var notifyPeer = false;
        VirtualSerialPeerState snapshot = default!;
        lock (_sync)
        {
            if (!ReferenceEquals(_connection, connection)) return;
            _connection = null;
            _pendingBulkIn.Clear();
            _pendingIntIn.Clear();
            if (_clientOpen)
            {
                _clientOpen = false;
                notifyPeer = true;
                snapshot = new VirtualSerialPeerState(false, _baudRate, _dataBits, _parity, _stopBits, _dtr, _rts);
            }
        }
        if (notifyPeer) PeerStateChanged?.Invoke(this, snapshot);
        ConnectionChanged?.Invoke(this, false);
    }

    internal async Task HandleSubmitAsync(
        UsbIpClientConnection connection,
        uint seqnum,
        uint direction,
        uint endpoint,
        int transferLength,
        ReadOnlyMemory<byte> setup,
        byte[]? outData,
        CancellationToken ct)
    {
        if (endpoint == 0)
        {
            await HandleControlAsync(connection, seqnum, direction, transferLength, setup, outData, ct).ConfigureAwait(false);
            return;
        }

        // Endpoint 1 IN: CDC Notification Interrupt pipe
        if (endpoint == 1 && direction == 1)
        {
            byte[]? immediate = null;
            lock (_sync)
            {
                var desired = _hostReady ? (ushort)0x0003 : (ushort)0x0000;
                if (desired != _lastNotifiedSerialState)
                {
                    _lastNotifiedSerialState = desired;
                    immediate = BuildSerialStateNotification(desired);
                }
                else
                {
                    _pendingIntIn.Add(new PendingInUrb(seqnum, Math.Max(1, transferLength)));
                }
            }
            if (immediate is not null)
                await connection.SendRetSubmitAsync(seqnum, 0, immediate, ct).ConfigureAwait(false);
            return;
        }

        // Endpoint 2 OUT: Data written by external Windows app to COM port
        if (endpoint == 2 && direction == 0)
        {
            var payload = outData ?? [];
            await connection.SendRetSubmitAsync(seqnum, 0, actualLengthOut: payload.Length, ct: ct).ConfigureAwait(false);
            if (payload.Length > 0)
            {
                EnsureClientMarkedOpen();
                DataReceivedFromCom?.Invoke(this, payload);
            }
            return;
        }

        // Endpoint 2 IN: External Windows app reading from COM port
        if (endpoint == 2 && direction == 1)
        {
            byte[]? readyPayload = null;
            var becameOpen = false;
            VirtualSerialPeerState peerSnapshot = default!;
            lock (_sync)
            {
                if (!_clientOpen)
                {
                    _clientOpen = true;
                    becameOpen = true;
                    peerSnapshot = new VirtualSerialPeerState(true, _baudRate, _dataBits, _parity, _stopBits, _dtr, _rts);
                }

                if (_toHostQueuedBytes > 0)
                {
                    readyPayload = DequeueUpToLocked(Math.Max(1, transferLength));
                }
                else
                {
                    _pendingBulkIn.Add(new PendingInUrb(seqnum, Math.Max(1, transferLength)));
                }
            }

            if (becameOpen) PeerStateChanged?.Invoke(this, peerSnapshot);
            if (readyPayload is not null)
                await connection.SendRetSubmitAsync(seqnum, 0, readyPayload, ct).ConfigureAwait(false);
            return;
        }

        await connection.SendRetSubmitAsync(seqnum, ErrPipe, ct: ct).ConfigureAwait(false);
    }

    internal async Task HandleUnlinkAsync(UsbIpClientConnection connection, uint seqnum, uint unlinkSeqnum, CancellationToken ct)
    {
        var unlinked = false;
        var becameClosed = false;
        VirtualSerialPeerState peerSnapshot = default!;

        lock (_sync)
        {
            var bulkIdx = _pendingBulkIn.FindIndex(u => u.Seqnum == unlinkSeqnum);
            if (bulkIdx >= 0)
            {
                _pendingBulkIn.RemoveAt(bulkIdx);
                unlinked = true;
                if (_pendingBulkIn.Count == 0 && !_dtr && _clientOpen)
                {
                    _clientOpen = false;
                    becameClosed = true;
                    peerSnapshot = new VirtualSerialPeerState(false, _baudRate, _dataBits, _parity, _stopBits, _dtr, _rts);
                }
            }
            else
            {
                var intIdx = _pendingIntIn.FindIndex(u => u.Seqnum == unlinkSeqnum);
                if (intIdx >= 0)
                {
                    _pendingIntIn.RemoveAt(intIdx);
                    unlinked = true;
                }
            }
        }

        await connection.SendRetUnlinkAsync(seqnum, unlinked ? ErrConnReset : 0, ct).ConfigureAwait(false);
        if (becameClosed) PeerStateChanged?.Invoke(this, peerSnapshot);
    }

    private static (byte BmRequestType, byte BRequest, ushort WValue, int MaxLen) ParseSetupHeader(
        ReadOnlySpan<byte> setup,
        int transferLength)
    {
        var wValue = BinaryPrimitives.ReadUInt16LittleEndian(setup[2..4]);
        var wLength = BinaryPrimitives.ReadUInt16LittleEndian(setup[6..8]);
        return (setup[0], setup[1], wValue, Math.Min(wLength, Math.Max(0, transferLength)));
    }

    private async Task HandleControlAsync(
        UsbIpClientConnection connection,
        uint seqnum,
        uint direction,
        int transferLength,
        ReadOnlyMemory<byte> setupMemory,
        byte[]? outData,
        CancellationToken ct)
    {
        var (bmRequestType, bRequest, wValue, maxLen) = ParseSetupHeader(setupMemory.Span, transferLength);

        // Standard Device / Interface / Endpoint Requests
        if ((bmRequestType & 0x60) == 0x00)
        {
            switch (bRequest)
            {
                case 0x06: // GET_DESCRIPTOR
                {
                    var descType = (byte)(wValue >> 8);
                    var descIndex = (byte)(wValue & 0xFF);
                    var descriptor = BuildDescriptor(descType, descIndex);
                    if (descriptor is null)
                    {
                        await connection.SendRetSubmitAsync(seqnum, ErrPipe, ct: ct).ConfigureAwait(false);
                        return;
                    }
                    var slice = descriptor.Length > maxLen ? descriptor[..maxLen] : descriptor;
                    await connection.SendRetSubmitAsync(seqnum, 0, slice, ct).ConfigureAwait(false);
                    return;
                }
                case 0x00: // GET_STATUS
                {
                    var status = new byte[Math.Min(2, maxLen)];
                    await connection.SendRetSubmitAsync(seqnum, 0, status, ct).ConfigureAwait(false);
                    return;
                }
                case 0x01: // CLEAR_FEATURE
                case 0x03: // SET_FEATURE
                case 0x05: // SET_ADDRESS
                case 0x0B: // SET_INTERFACE
                {
                    await connection.SendRetSubmitAsync(seqnum, 0, actualLengthOut: 0, ct: ct).ConfigureAwait(false);
                    return;
                }
                case 0x08: // GET_CONFIGURATION
                {
                    byte cfg;
                    lock (_sync) cfg = _configurationValue;
                    await connection.SendRetSubmitAsync(seqnum, 0, maxLen > 0 ? [cfg] : [], ct).ConfigureAwait(false);
                    return;
                }
                case 0x09: // SET_CONFIGURATION
                {
                    lock (_sync) _configurationValue = (byte)(wValue & 0xFF);
                    await connection.SendRetSubmitAsync(seqnum, 0, actualLengthOut: 0, ct: ct).ConfigureAwait(false);
                    return;
                }
                case 0x0A: // GET_INTERFACE
                {
                    await connection.SendRetSubmitAsync(seqnum, 0, maxLen > 0 ? [0] : [], ct).ConfigureAwait(false);
                    return;
                }
            }
        }

        // CDC-ACM Class Requests (Type = Class (0x20), Recipient = Interface (0x01))
        if ((bmRequestType & 0x60) == 0x20)
        {
            switch (bRequest)
            {
                case 0x20: // SET_LINE_CODING (OUT, 7 bytes)
                {
                    VirtualSerialPeerState? updated = null;
                    if (outData is { Length: >= 7 })
                    {
                        var baud = (int)Math.Clamp(BinaryPrimitives.ReadUInt32LittleEndian(outData.AsSpan(0, 4)), 50u, 12_000_000u);
                        var stop = outData[4] switch { 1 => StopBits.OnePointFive, 2 => StopBits.Two, _ => StopBits.One };
                        var parity = outData[5] switch { 1 => Parity.Odd, 2 => Parity.Even, 3 => Parity.Mark, 4 => Parity.Space, _ => Parity.None };
                        var dataBits = Math.Clamp((int)outData[6], 5, 8);
                        lock (_sync)
                        {
                            _baudRate = baud;
                            _stopBits = stop;
                            _parity = parity;
                            _dataBits = dataBits;
                            updated = new VirtualSerialPeerState(_clientOpen, _baudRate, _dataBits, _parity, _stopBits, _dtr, _rts);
                        }
                    }
                    await connection.SendRetSubmitAsync(seqnum, 0, actualLengthOut: outData?.Length ?? 0, ct: ct).ConfigureAwait(false);
                    if (updated is not null) PeerStateChanged?.Invoke(this, updated);
                    return;
                }
                case 0x21: // GET_LINE_CODING (IN, 7 bytes)
                {
                    var payload = new byte[7];
                    lock (_sync)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), (uint)_baudRate);
                        payload[4] = _stopBits switch { StopBits.OnePointFive => (byte)1, StopBits.Two => (byte)2, _ => (byte)0 };
                        payload[5] = _parity switch { Parity.Odd => (byte)1, Parity.Even => (byte)2, Parity.Mark => (byte)3, Parity.Space => (byte)4, _ => (byte)0 };
                        payload[6] = (byte)_dataBits;
                    }
                    var slice = payload.Length > maxLen ? payload[..maxLen] : payload;
                    await connection.SendRetSubmitAsync(seqnum, 0, slice, ct).ConfigureAwait(false);
                    return;
                }
                case 0x22: // SET_CONTROL_LINE_STATE (OUT, 0 bytes; wValue bit0=DTR, bit1=RTS)
                {
                    var dtr = (wValue & 0x0001) != 0;
                    var rts = (wValue & 0x0002) != 0;
                    VirtualSerialPeerState updated;
                    lock (_sync)
                    {
                        _dtr = dtr;
                        _rts = rts;
                        if (dtr) _clientOpen = true;
                        else if (_pendingBulkIn.Count == 0) _clientOpen = false;
                        updated = new VirtualSerialPeerState(_clientOpen, _baudRate, _dataBits, _parity, _stopBits, _dtr, _rts);
                    }
                    await connection.SendRetSubmitAsync(seqnum, 0, actualLengthOut: 0, ct: ct).ConfigureAwait(false);
                    PeerStateChanged?.Invoke(this, updated);
                    return;
                }
                case 0x23: // SEND_BREAK
                {
                    await connection.SendRetSubmitAsync(seqnum, 0, actualLengthOut: 0, ct: ct).ConfigureAwait(false);
                    return;
                }
            }
        }

        // Unrecognized request -> STALL cleanly
        await connection.SendRetSubmitAsync(seqnum, ErrPipe, ct: ct).ConfigureAwait(false);
    }

    private byte[]? BuildDescriptor(byte descriptorType, byte descriptorIndex)
    {
        return descriptorType switch
        {
            0x01 => BuildDeviceDescriptor(),
            0x02 => BuildConfigurationDescriptor(otherSpeed: false),
            0x03 => BuildStringDescriptor(descriptorIndex),
            0x06 => BuildDeviceQualifierDescriptor(),
            0x07 => BuildConfigurationDescriptor(otherSpeed: true),
            _ => null
        };
    }

    private static byte[] BuildDeviceDescriptor()
    {
        var d = new byte[18];
        d[0] = 18;
        d[1] = 0x01; // DEVICE
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(2, 2), 0x0200); // USB 2.00
        d[4] = 0x02; // CDC
        d[5] = 0x00;
        d[6] = 0x00;
        d[7] = 64;   // bMaxPacketSize0
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8, 2), UsbIpCdcAcmConstants.VendorId);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(10, 2), UsbIpCdcAcmConstants.ProductId);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(12, 2), UsbIpCdcAcmConstants.BcdDevice);
        d[14] = 1; // iManufacturer
        d[15] = 2; // iProduct
        d[16] = 3; // iSerialNumber
        d[17] = 1; // bNumConfigurations
        return d;
    }

    private static byte[] BuildDeviceQualifierDescriptor() =>
    [
        10, 0x06,
        0x00, 0x02, // USB 2.00
        0x02, 0x00, 0x00,
        64,
        1,
        0
    ];

    private static byte[] BuildConfigurationDescriptor(bool otherSpeed)
    {
        var maxBulkLo = otherSpeed ? (byte)0x40 : (byte)0x00;
        var maxBulkHi = otherSpeed ? (byte)0x00 : (byte)0x02;
        var cfgType = otherSpeed ? (byte)0x07 : (byte)0x02;
        return
        [
            // Configuration Descriptor (9)
            9, cfgType, 67, 0, 2, 1, 0, 0x80, 50,
            // Interface 0: CDC Communication Control (9)
            9, 0x04, 0, 0, 1, 0x02, 0x02, 0x01, 0,
            // CDC Header Functional Descriptor (5)
            5, 0x24, 0x00, 0x10, 0x01,
            // CDC Call Management Functional Descriptor (5)
            5, 0x24, 0x01, 0x00, 0x01,
            // CDC ACM Functional Descriptor (4): Line Coding + Control Line State + Break
            4, 0x24, 0x02, 0x06,
            // CDC Union Functional Descriptor (5): Control=0, Data=1
            5, 0x24, 0x06, 0x00, 0x01,
            // Endpoint 0x81 Interrupt IN (7)
            7, 0x05, 0x81, 0x03, 16, 0, 8,
            // Interface 1: CDC Data (9)
            9, 0x04, 1, 0, 2, 0x0A, 0x00, 0x00, 0,
            // Endpoint 0x02 Bulk OUT (7)
            7, 0x05, 0x02, 0x02, maxBulkLo, maxBulkHi, 0,
            // Endpoint 0x82 Bulk IN (7)
            7, 0x05, 0x82, 0x02, maxBulkLo, maxBulkHi, 0
        ];
    }

    private byte[]? BuildStringDescriptor(byte index)
    {
        if (index == 0) return [4, 0x03, 0x09, 0x04]; // English (US)
        var text = index switch
        {
            1 => "EmbedDesk",
            2 => "EmbedDesk Virtual COM Port",
            3 => SerialNumber,
            _ => null
        };
        if (text is null) return null;
        var utf16 = Encoding.Unicode.GetBytes(text);
        var buf = new byte[2 + utf16.Length];
        buf[0] = (byte)buf.Length;
        buf[1] = 0x03;
        utf16.CopyTo(buf, 2);
        return buf;
    }

    private static byte[] BuildSerialStateNotification(ushort stateBits) =>
    [
        0xA1, 0x20, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00,
        (byte)(stateBits & 0xFF), (byte)((stateBits >> 8) & 0xFF)
    ];

    private void EnsureClientMarkedOpen()
    {
        VirtualSerialPeerState? snapshot = null;
        lock (_sync)
        {
            if (!_clientOpen)
            {
                _clientOpen = true;
                snapshot = new VirtualSerialPeerState(true, _baudRate, _dataBits, _parity, _stopBits, _dtr, _rts);
            }
        }
        if (snapshot is not null) PeerStateChanged?.Invoke(this, snapshot);
    }

    private byte[] DequeueUpToLocked(int maxBytes)
    {
        using var ms = new MemoryStream(Math.Min(maxBytes, _toHostQueuedBytes));
        while (ms.Length < maxBytes && _toHostChunks.Count > 0)
        {
            var head = _toHostChunks.Peek();
            var need = maxBytes - (int)ms.Length;
            if (head.Length <= need)
            {
                _toHostChunks.Dequeue();
                _toHostQueuedBytes -= head.Length;
                ms.Write(head, 0, head.Length);
            }
            else
            {
                ms.Write(head, 0, need);
                var remainder = head[need..];
                _toHostChunks.Dequeue();
                // Re-insert remainder at front preserving FIFO order
                var rest = _toHostChunks.ToArray();
                _toHostChunks.Clear();
                _toHostChunks.Enqueue(remainder);
                foreach (var item in rest) _toHostChunks.Enqueue(item);
                _toHostQueuedBytes -= need;
            }
        }
        return ms.ToArray();
    }

    private void DropOldestLocked(int bytesToDrop)
    {
        var dropped = 0;
        while (dropped < bytesToDrop && _toHostChunks.Count > 0)
        {
            var head = _toHostChunks.Dequeue();
            _toHostQueuedBytes -= head.Length;
            dropped += head.Length;
        }
        Interlocked.Add(ref _droppedToHostBytes, dropped);
    }

    internal byte[] SerializeUsbIpDeviceInfo()
    {
        var buf = new byte[312];
        WriteAscii(buf.AsSpan(0, 256), $"/sys/devices/embeddesk/{BusId}");
        WriteAscii(buf.AsSpan(256, 32), BusId);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(288, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(292, 4), (uint)DeviceSlot);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(296, 4), UsbIpCdcAcmConstants.UsbSpeedHigh);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(300, 2), UsbIpCdcAcmConstants.VendorId);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(302, 2), UsbIpCdcAcmConstants.ProductId);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(304, 2), UsbIpCdcAcmConstants.BcdDevice);
        buf[306] = 0x02; // bDeviceClass = CDC
        buf[307] = 0x00; // bDeviceSubClass
        buf[308] = 0x00; // bDeviceProtocol
        buf[309] = 1;    // bConfigurationValue
        buf[310] = 1;    // bNumConfigurations
        buf[311] = 2;    // bNumInterfaces
        return buf;
    }

    private static void WriteAscii(Span<byte> dest, string value)
    {
        dest.Clear();
        var bytes = Encoding.ASCII.GetBytes(value);
        bytes.AsSpan(0, Math.Min(bytes.Length, dest.Length - 1)).CopyTo(dest);
    }

    private readonly record struct PendingInUrb(uint Seqnum, int MaxLength);
}

internal sealed class UsbIpClientConnection : IAsyncDisposable
{
    private const uint CmdSubmit = 1;
    private const uint CmdUnlink = 2;
    private const uint RetSubmit = 3;
    private const uint RetUnlink = 4;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _disposed;

    public UsbIpClientConnection(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
    }

    public NetworkStream Stream => _stream;

    public async Task SendRawAsync(byte[] payload, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await _stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { }
        finally { _writeLock.Release(); }
    }

    public async Task SendRetSubmitAsync(uint seqnum, int status, byte[]? inData = null, CancellationToken ct = default, int? actualLengthOut = null)
    {
        var actualLength = inData is not null ? inData.Length : (actualLengthOut ?? 0);
        var total = 48 + (inData?.Length ?? 0);
        var buf = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), RetSubmit);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), seqnum);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(20, 4), status);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(24, 4), actualLength);
        if (inData is { Length: > 0 }) inData.CopyTo(buf, 48);
        await SendRawAsync(buf, ct).ConfigureAwait(false);
    }

    public async Task SendRetUnlinkAsync(uint seqnum, int status, CancellationToken ct = default)
    {
        var buf = new byte[48];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), RetUnlink);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), seqnum);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(20, 4), status);
        await SendRawAsync(buf, ct).ConfigureAwait(false);
    }

    public async Task RunUrbLoopAsync(UsbIpCdcAcmDevice device, CancellationToken ct)
    {
        var hdr = new byte[48];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactOrEofAsync(_stream, hdr, ct).ConfigureAwait(false)) break;
                var cmd = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
                var seqnum = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(4, 4));
                var direction = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(12, 4));
                var ep = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(16, 4));

                if (cmd == CmdSubmit)
                {
                    var transferLen = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(24, 4));
                    var setup = hdr.AsSpan(40, 8).ToArray();
                    byte[]? outData = null;
                    if (direction == 0 && transferLen > 0)
                    {
                        if (transferLen > 1024 * 1024) break; // safety guard
                        outData = new byte[transferLen];
                        if (!await ReadExactOrEofAsync(_stream, outData, ct).ConfigureAwait(false)) break;
                    }
                    await device.HandleSubmitAsync(this, seqnum, direction, ep, transferLen, setup, outData, ct).ConfigureAwait(false);
                }
                else if (cmd == CmdUnlink)
                {
                    var unlinkSeq = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(20, 4));
                    await device.HandleUnlinkAsync(this, seqnum, unlinkSeq, ct).ConfigureAwait(false);
                }
                else
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    internal static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        try { _client.Close(); } catch { }
        _client.Dispose();
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Loopback TCP USB/IP v1.1.1 server bound on 127.0.0.1:0 (ephemeral port) so it never conflicts with port 3240.
/// </summary>
public sealed class UsbIpCdcAcmServer : IAsyncDisposable
{
    private const ushort OpReqImport = 0x8003;
    private const ushort OpRepImport = 0x0003;
    private const ushort OpReqDevList = 0x8005;
    private const ushort OpRepDevList = 0x0005;

    private readonly ConcurrentDictionary<string, UsbIpCdcAcmDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, UsbIpClientConnection> _connections = new();
    private readonly object _gate = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _boundPort;
    private bool _disposed;

    public int BoundPort => Volatile.Read(ref _boundPort);
    public bool IsRunning => _listener is not null;

    public void EnsureStarted()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) return;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _listener = listener;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        }
    }

    public void RegisterDevice(UsbIpCdcAcmDevice device)
    {
        EnsureStarted();
        _devices[device.BusId] = device;
    }

    public void UnregisterDevice(string busId)
    {
        _devices.TryRemove(busId, out _);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(tcp, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { tcp?.Dispose(); if (ct.IsCancellationRequested) break; }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        var connId = Guid.NewGuid();
        var conn = new UsbIpClientConnection(tcp);
        _connections[connId] = conn;
        UsbIpCdcAcmDevice? attachedDevice = null;

        try
        {
            var common = new byte[8];
            if (!await UsbIpClientConnection.ReadExactOrEofAsync(conn.Stream, common, ct).ConfigureAwait(false))
                return;

            var code = BinaryPrimitives.ReadUInt16BigEndian(common.AsSpan(2, 2));
            if (code == OpReqDevList)
            {
                var devices = _devices.Values.ToArray();
                using var ms = new MemoryStream(12 + devices.Length * 320);
                var hdr = new byte[12];
                BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(0, 2), UsbIpCdcAcmConstants.ProtocolVersion);
                BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(2, 2), OpRepDevList);
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(4, 4), 0); // ST_OK
                BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(8, 4), (uint)devices.Length);
                ms.Write(hdr);
                foreach (var dev in devices)
                {
                    ms.Write(dev.SerializeUsbIpDeviceInfo());
                    // 2 interfaces: CDC Control (02/02/01) + CDC Data (0A/00/00)
                    ms.Write([0x02, 0x02, 0x01, 0x00, 0x0A, 0x00, 0x00, 0x00]);
                }
                await conn.SendRawAsync(ms.ToArray(), ct).ConfigureAwait(false);
                return;
            }

            if (code == OpReqImport)
            {
                var busIdBuf = new byte[32];
                if (!await UsbIpClientConnection.ReadExactOrEofAsync(conn.Stream, busIdBuf, ct).ConfigureAwait(false))
                    return;
                var nul = Array.IndexOf(busIdBuf, (byte)0);
                var busId = Encoding.ASCII.GetString(busIdBuf, 0, nul >= 0 ? nul : busIdBuf.Length);

                if (!_devices.TryGetValue(busId, out var device))
                {
                    await SendImportErrorAsync(conn, status: 4, ct).ConfigureAwait(false); // ST_NODEV
                    return;
                }
                if (!device.TryAttachConnection(conn))
                {
                    await SendImportErrorAsync(conn, status: 2, ct).ConfigureAwait(false); // ST_DEV_BUSY
                    return;
                }

                attachedDevice = device;
                var reply = new byte[8 + 312];
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(0, 2), UsbIpCdcAcmConstants.ProtocolVersion);
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2, 2), OpRepImport);
                BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(4, 4), 0); // ST_OK
                device.SerializeUsbIpDeviceInfo().CopyTo(reply, 8);
                await conn.SendRawAsync(reply, ct).ConfigureAwait(false);

                await conn.RunUrbLoopAsync(device, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            attachedDevice?.DetachConnection(conn);
            _connections.TryRemove(connId, out _);
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static Task SendImportErrorAsync(UsbIpClientConnection conn, uint status, CancellationToken ct)
    {
        var reply = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(0, 2), UsbIpCdcAcmConstants.ProtocolVersion);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2, 2), OpRepImport);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(4, 4), status);
        return conn.SendRawAsync(reply, ct);
    }

    public async ValueTask DisposeAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            listener = _listener;
            cts = _cts;
            acceptLoop = _acceptLoop;
            _listener = null;
            _cts = null;
            _acceptLoop = null;
            Volatile.Write(ref _boundPort, 0);
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        foreach (var kvp in _connections.ToArray())
        {
            await kvp.Value.DisposeAsync().ConfigureAwait(false);
        }
        _connections.Clear();
        if (acceptLoop is not null)
        {
            try { await acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        cts?.Dispose();
    }
}
