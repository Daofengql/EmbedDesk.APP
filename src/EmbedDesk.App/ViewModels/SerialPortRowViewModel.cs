using CommunityToolkit.Mvvm.ComponentModel;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;

namespace EmbedDesk.App.ViewModels;

public sealed class SerialPortRowViewModel : ObservableObject
{
    private bool _isSelected;
    private bool _isOpen;
    private bool _isAvailable = true;
    private bool _isShared;
    private int _baudRate = 115200;
    private int _customBaudRate;
    private int _dataBits = 8;
    private System.IO.Ports.Parity _parity;
    private System.IO.Ports.StopBits _stopBits = System.IO.Ports.StopBits.One;
    private System.IO.Ports.Handshake _handshake;
    private bool _dtrEnable;
    private bool _rtsEnable;
    private int _readBufferSize = 64 * 1024;
    private int _readTimeoutMs = 500;
    private int _writeTimeoutMs = 500;

    private string _displayName;
    private string _description;

    public SerialPortRowViewModel(SerialPortDescriptor descriptor)
    {
        PortName = descriptor.PortName;
        _displayName = descriptor.DisplayName;
        _description = descriptor.Description ?? "未提供描述";
        Manufacturer = descriptor.Manufacturer ?? "-";
    }

    public string PortName { get; }
    public string DisplayName => _displayName;
    public string Description => _description;
    public string Manufacturer { get; }

    internal void UpdateDescriptorMetadata(string displayName, string? description)
    {
        var changed = false;
        if (!string.Equals(_displayName, displayName, StringComparison.Ordinal))
        {
            _displayName = displayName;
            OnPropertyChanged(nameof(DisplayName));
            changed = true;
        }
        var desc = description ?? "未提供描述";
        if (!string.Equals(_description, desc, StringComparison.Ordinal))
        {
            _description = desc;
            OnPropertyChanged(nameof(Description));
            changed = true;
        }
        if (changed) OnPropertyChanged(nameof(SelectionLabel));
    }
    public bool IsRemote { get; init; }
    public bool IsAvailable { get => _isAvailable; set { if (SetProperty(ref _isAvailable, value)) OnPropertyChanged(nameof(SelectionLabel)); } }
    public bool IsShared { get => _isShared; set { if (SetProperty(ref _isShared, value)) OnPropertyChanged(nameof(SelectionLabel)); } }
    public string SelectionLabel => $"{(IsRemote ? DisplayName : PortName + "  ·  " + DisplayName)}{(IsAvailable ? string.Empty : " · 离线")}{(IsShared ? " · 已共享预留" : string.Empty)}";
    public int DataBits { get => _dataBits; set { if (SetProperty(ref _dataBits, value)) SettingsChanged?.Invoke(this); } }
    public System.IO.Ports.Parity Parity { get => _parity; set { if (SetProperty(ref _parity, value)) SettingsChanged?.Invoke(this); } }
    public System.IO.Ports.StopBits StopBits { get => _stopBits; set { if (SetProperty(ref _stopBits, value)) SettingsChanged?.Invoke(this); } }
    public System.IO.Ports.Handshake Handshake { get => _handshake; set { if (SetProperty(ref _handshake, value)) SettingsChanged?.Invoke(this); } }
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
    public bool DtrEnable { get => _dtrEnable; set { if (SetProperty(ref _dtrEnable, value)) SettingsChanged?.Invoke(this); } }
    public bool RtsEnable { get => _rtsEnable; set { if (SetProperty(ref _rtsEnable, value)) SettingsChanged?.Invoke(this); } }
    public int ReadBufferSize { get => _readBufferSize; set { if (SetProperty(ref _readBufferSize, Math.Clamp(value, 4096, 1024 * 1024))) SettingsChanged?.Invoke(this); } }
    public int ReadTimeoutMs { get => _readTimeoutMs; set { if (SetProperty(ref _readTimeoutMs, Math.Clamp(value, 100, 30000))) SettingsChanged?.Invoke(this); } }
    public int WriteTimeoutMs { get => _writeTimeoutMs; set { if (SetProperty(ref _writeTimeoutMs, Math.Clamp(value, 100, 30000))) SettingsChanged?.Invoke(this); } }
    public bool IsOpen
    {
        get => _isOpen;
        set { if (SetProperty(ref _isOpen, value)) { OnPropertyChanged(nameof(Status)); OnPropertyChanged(nameof(CanConfigure)); } }
    }
    public bool CanConfigure => !IsOpen;
    public string Status => IsOpen ? "已连接" : "未连接";
    public int BaudRate
    {
        get => _baudRate;
        set { if (SetProperty(ref _baudRate, value)) { OnPropertyChanged(nameof(EffectiveBaudRate)); SettingsChanged?.Invoke(this); } }
    }
    public int CustomBaudRate
    {
        get => _customBaudRate;
        set { if (SetProperty(ref _customBaudRate, value)) { OnPropertyChanged(nameof(EffectiveBaudRate)); OnPropertyChanged(nameof(CustomBaudRateText)); SettingsChanged?.Invoke(this); } }
    }
    internal Action<SerialPortRowViewModel>? SettingsChanged { get; set; }
    public string CustomBaudRateText
    {
        get => CustomBaudRate > 0 ? CustomBaudRate.ToString() : string.Empty;
        set => CustomBaudRate = string.IsNullOrWhiteSpace(value) ? 0 : int.Parse(value);
    }
    public string EffectiveBaudRate => CustomBaudRate > 0 ? CustomBaudRate.ToString() : BaudRate.ToString();

    public SerialPortSettings ToSettings() => new()
    {
        PortName = PortName,
        BaudRate = CustomBaudRate > 0 ? CustomBaudRate : BaudRate,
        DataBits = DataBits,
        Parity = Parity,
        StopBits = StopBits,
        Handshake = Handshake,
        DtrEnable = DtrEnable,
        RtsEnable = RtsEnable,
        ReadBufferSize = ReadBufferSize,
        ReadTimeoutMs = ReadTimeoutMs,
        WriteTimeoutMs = WriteTimeoutMs
    };
}
