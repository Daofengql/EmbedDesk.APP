using System.Globalization;
using System.IO.Ports;
using System.Windows.Data;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.App.Controls;

public sealed class SerialOptionLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (parameter is string mode)
        {
            return (mode, value) switch
            {
                ("BufferSize", int bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MiB" : $"{bytes / 1024} KiB",
                ("FrameTimeout", int ms) => ms <= 0 ? "关闭" : $"{ms} ms",
                ("IoTimeout", int ms) => $"{ms} ms",
                ("ChecksumShort", PayloadChecksumMode checksum) => PayloadChecksumCodec.GetShortName(checksum),
                _ => value
            };
        }

        return value switch
        {
            PayloadChecksumMode checksum => PayloadChecksumCodec.GetDisplayName(checksum),
            Parity.None => "N · 无校验",
            Parity.Odd => "O · 奇校验",
            Parity.Even => "E · 偶校验",
            Parity.Mark => "M · 标记",
            Parity.Space => "S · 空格",
            StopBits.One => "1",
            StopBits.OnePointFive => "1.5",
            StopBits.Two => "2",
            Handshake.None => "无流控",
            Handshake.RequestToSend => "RTS / CTS",
            Handshake.XOnXOff => "XON / XOFF",
            Handshake.RequestToSendXOnXOff => "RTS/CTS + XON/XOFF",
            SerialLineEnding.None => "无行尾",
            SerialLineEnding.CrLf => "CRLF (\\r\\n)",
            SerialLineEnding.Lf => "LF (\\n)",
            SerialLineEnding.Cr => "CR (\\r)",
            _ => value
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
