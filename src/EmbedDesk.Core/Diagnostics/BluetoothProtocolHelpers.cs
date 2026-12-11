using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using EmbedDesk.Core.Models;

namespace EmbedDesk.Core.Diagnostics;

public static class BluetoothAddressFormatter
{
    public static string Format(ulong address)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, address);
        return $"{bytes[2]:X2}:{bytes[3]:X2}:{bytes[4]:X2}:{bytes[5]:X2}:{bytes[6]:X2}:{bytes[7]:X2}";
    }

    public static bool TryParse(string? text, out ulong address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var hexOnly = new StringBuilder(12);
        foreach (var ch in text.Trim())
        {
            if (ch is ':' or '-' or ' ' or '.') continue;
            if (!Uri.IsHexDigit(ch)) return false;
            hexOnly.Append(ch);
        }

        if (hexOnly.Length != 12) return false;
        return ulong.TryParse(hexOnly.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address);
    }
}

public static class BluetoothUuidCatalog
{
    public static readonly Guid BluetoothBaseTail = Guid.Parse("00000000-0000-1000-8000-00805F9B34FB");
    public static readonly Guid SerialPortProfileUuid = Guid.Parse("00001101-0000-1000-8000-00805F9B34FB");
    public static readonly Guid NordicUartServiceUuid = Guid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E");
    public static readonly Guid NordicUartRxCharUuid = Guid.Parse("6E400002-B5A3-F393-E0A9-E50E24DCCA9E");
    public static readonly Guid NordicUartTxCharUuid = Guid.Parse("6E400003-B5A3-F393-E0A9-E50E24DCCA9E");

    private static readonly Dictionary<ushort, string> StandardServices = new()
    {
        [0x1800] = "Generic Access (通用访问)",
        [0x1801] = "Generic Attribute (通用属性)",
        [0x1802] = "Immediate Alert",
        [0x1803] = "Link Loss",
        [0x1804] = "Tx Power",
        [0x1805] = "Current Time",
        [0x180A] = "Device Information (设备信息)",
        [0x180D] = "Heart Rate (心率)",
        [0x180F] = "Battery Service (电池电量)",
        [0x1810] = "Blood Pressure",
        [0x1812] = "Human Interface Device (HID)",
        [0x1816] = "Cycling Speed & Cadence",
        [0x181A] = "Environmental Sensing (环境传感)",
        [0x181C] = "User Data",
        [0xFE59] = "Nordic DFU OTA",
        [0xFE95] = "Xiaomi MiBeacon",
        [0xFFE0] = "串口透传服务 (HM-10 / HC-08)",
        [0xFFF0] = "自定义透传服务 (FFF0)"
    };

    private static readonly Dictionary<ushort, string> StandardCharacteristics = new()
    {
        [0x2A00] = "Device Name (设备名称)",
        [0x2A01] = "Appearance (外观)",
        [0x2A04] = "Peripheral Preferred Connection Params",
        [0x2A05] = "Service Changed",
        [0x2A19] = "Battery Level (电池百分比)",
        [0x2A23] = "System ID",
        [0x2A24] = "Model Number String (型号)",
        [0x2A25] = "Serial Number String (序列号)",
        [0x2A26] = "Firmware Revision String (固件版本)",
        [0x2A27] = "Hardware Revision String (硬件版本)",
        [0x2A28] = "Software Revision String (软件版本)",
        [0x2A29] = "Manufacturer Name String (制造商)",
        [0x2A37] = "Heart Rate Measurement",
        [0x2A6E] = "Temperature (温度)",
        [0x2A6F] = "Humidity (湿度)",
        [0xFFE1] = "UART 读写/通知特征 (FFE1)",
        [0xFFE2] = "UART 写入特征 (FFE2)",
        [0xFFF1] = "自定义读取/通知特征 (FFF1)",
        [0xFFF2] = "自定义写入特征 (FFF2)"
    };

    private static readonly Dictionary<ushort, string> StandardDescriptors = new()
    {
        [0x2900] = "Characteristic Extended Properties",
        [0x2901] = "Characteristic User Description",
        [0x2902] = "Client Characteristic Configuration (CCCD)",
        [0x2903] = "Server Characteristic Configuration",
        [0x2904] = "Characteristic Presentation Format"
    };

    private static readonly Dictionary<Guid, string> FullUuidNames = new()
    {
        [SerialPortProfileUuid] = "Serial Port Profile (SPP)",
        [NordicUartServiceUuid] = "Nordic UART Service (NUS 透传)",
        [NordicUartRxCharUuid] = "NUS RX (主机写入 -> 从机接收)",
        [NordicUartTxCharUuid] = "NUS TX (从机发送 -> 主机 Notify)"
    };

    private static readonly Dictionary<ushort, string> CompanyIds = new()
    {
        [0x0002] = "Intel",
        [0x0006] = "Microsoft",
        [0x000A] = "Qualcomm",
        [0x000D] = "Texas Instruments",
        [0x004C] = "Apple",
        [0x0059] = "Nordic Semiconductor",
        [0x005D] = "Realtek Semiconductor",
        [0x0075] = "Samsung Electronics",
        [0x00E0] = "Google",
        [0x0131] = "Cypress / Infineon",
        [0x015D] = "Estimote",
        [0x02E5] = "Espressif Systems (乐鑫)",
        [0x038F] = "Xiaomi (小米)",
        [0x060D] = "Huawei (华为)",
        [0x0757] = "Telink Semiconductor (泰凌微)",
        [0x0822] = "Shenzhen Goodix / BLE Vendor",
        [0x0A12] = "WCH / Qinheng (沁恒)"
    };

    public static bool TryExtractShortUuid(Guid uuid, out ushort shortId)
    {
        var bytes = uuid.ToByteArray();
        var baseBytes = BluetoothBaseTail.ToByteArray();
        if (bytes[4..].SequenceEqual(baseBytes[4..]))
        {
            var high = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2, 2));
            if (high == 0)
            {
                shortId = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0, 2));
                return true;
            }
        }
        shortId = 0;
        return false;
    }

    public static Guid FromShortUuid(ushort shortId)
    {
        var bytes = BluetoothBaseTail.ToByteArray();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0, 2), shortId);
        return new Guid(bytes);
    }

    public static bool TryParseUuid(string? text, out Guid uuid)
    {
        uuid = Guid.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];

        if (trimmed.Length == 4 && ushort.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var shortId))
        {
            uuid = FromShortUuid(shortId);
            return true;
        }
        return Guid.TryParse(trimmed, out uuid);
    }

    public static string FormatShortOrFull(Guid uuid) =>
        TryExtractShortUuid(uuid, out var shortId) ? $"0x{shortId:X4}" : uuid.ToString().ToUpperInvariant();

    public static string DescribeService(Guid uuid)
    {
        if (FullUuidNames.TryGetValue(uuid, out var exact)) return exact;
        if (TryExtractShortUuid(uuid, out var shortId) && StandardServices.TryGetValue(shortId, out var name))
            return name;
        return $"自定义服务 ({FormatShortOrFull(uuid)})";
    }

    public static string DescribeCharacteristic(Guid uuid)
    {
        if (FullUuidNames.TryGetValue(uuid, out var exact)) return exact;
        if (TryExtractShortUuid(uuid, out var shortId) && StandardCharacteristics.TryGetValue(shortId, out var name))
            return name;
        return $"特征值 ({FormatShortOrFull(uuid)})";
    }

    public static string DescribeDescriptor(Guid uuid)
    {
        if (TryExtractShortUuid(uuid, out var shortId) && StandardDescriptors.TryGetValue(shortId, out var name))
            return name;
        return $"描述符 ({FormatShortOrFull(uuid)})";
    }

    public static string DescribeCompany(ushort companyId) =>
        CompanyIds.TryGetValue(companyId, out var name) ? $"{name} (0x{companyId:X4})" : $"未知厂商 (0x{companyId:X4})";

    public static string FormatProperties(BleGattProperties props)
    {
        if (props == BleGattProperties.None) return "None";
        var parts = new List<string>(5);
        if (props.HasFlag(BleGattProperties.Read)) parts.Add("Read");
        if (props.HasFlag(BleGattProperties.Write)) parts.Add("Write");
        if (props.HasFlag(BleGattProperties.WriteWithoutResponse)) parts.Add("WNR");
        if (props.HasFlag(BleGattProperties.Notify)) parts.Add("Notify");
        if (props.HasFlag(BleGattProperties.Indicate)) parts.Add("Indicate");
        if (props.HasFlag(BleGattProperties.Broadcast)) parts.Add("Bcast");
        return string.Join(" / ", parts);
    }
}

public static class BleUartPresetCatalog
{
    public static IReadOnlyList<BleUartPreset> All { get; } =
    [
        new("nus", "Nordic UART (NUS 6E400001)",
            BluetoothUuidCatalog.NordicUartServiceUuid,
            BluetoothUuidCatalog.NordicUartRxCharUuid,
            BluetoothUuidCatalog.NordicUartTxCharUuid,
            PreferWriteWithoutResponse: true),
        new("ffe0", "HM-10 / HC-08 (FFE0 / FFE1)",
            BluetoothUuidCatalog.FromShortUuid(0xFFE0),
            BluetoothUuidCatalog.FromShortUuid(0xFFE1),
            BluetoothUuidCatalog.FromShortUuid(0xFFE1),
            PreferWriteWithoutResponse: true),
        new("fff0", "通用透传模组 (FFF0: FFF2写 / FFF1通知)",
            BluetoothUuidCatalog.FromShortUuid(0xFFF0),
            BluetoothUuidCatalog.FromShortUuid(0xFFF2),
            BluetoothUuidCatalog.FromShortUuid(0xFFF1),
            PreferWriteWithoutResponse: true),
        new("ch914x", "WCH CH9141 / CH9143 (FFF0)",
            BluetoothUuidCatalog.FromShortUuid(0xFFF0),
            BluetoothUuidCatalog.FromShortUuid(0xFFF2),
            BluetoothUuidCatalog.FromShortUuid(0xFFF1),
            PreferWriteWithoutResponse: true)
    ];

    public static BleUartPreset? FindById(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}

public static class BleAdStructureParser
{
    public static IReadOnlyList<BleAdStructure> ParseRawPayload(ReadOnlySpan<byte> payload)
    {
        var list = new List<BleAdStructure>();
        var idx = 0;
        while (idx < payload.Length)
        {
            var len = payload[idx++];
            if (len == 0) break;
            if (idx + len > payload.Length) break;
            var type = payload[idx];
            var data = payload.Slice(idx + 1, len - 1).ToArray();
            list.Add(DescribeSection(type, data));
            idx += len;
        }
        return list;
    }

    public static BleAdStructure DescribeSection(byte type, byte[] data)
    {
        var typeName = type switch
        {
            0x01 => "Flags",
            0x02 => "Incomplete 16-bit UUIDs",
            0x03 => "Complete 16-bit UUIDs",
            0x04 => "Incomplete 32-bit UUIDs",
            0x05 => "Complete 32-bit UUIDs",
            0x06 => "Incomplete 128-bit UUIDs",
            0x07 => "Complete 128-bit UUIDs",
            0x08 => "Shortened Local Name",
            0x09 => "Complete Local Name",
            0x0A => "Tx Power Level",
            0x16 => "Service Data (16-bit)",
            0x19 => "Appearance",
            0xFF => "Manufacturer Data",
            _ => $"AD 0x{type:X2}"
        };

        var summary = DescribeData(type, data);
        return new BleAdStructure(type, typeName, data, summary);
    }

    public static string DecodeHexPayload(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return Convert.ToHexString(ParseOptionalHex(text));
    }

    public static byte[] ParseOptionalHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || ch is '-' or ':') continue;
            sb.Append(ch);
        }
        var hex = sb.ToString();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        if (hex.Length == 0 || hex.Length % 2 != 0)
            throw new FormatException("十六进制广播载荷长度必须为偶数。");
        return Convert.FromHexString(hex);
    }

    public static byte[] BuildAdvertisementPreviewBytes(BlePeripheralConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var buf = new List<byte>(31);

        // Flags (0x01): LE General Discoverable (0x02) + BR/EDR Not Supported (0x04)
        buf.Add(2);
        buf.Add(0x01);
        buf.Add(config.IsDiscoverable ? (byte)0x06 : (byte)0x04);

        // Complete or Shortened Local Name
        if (!string.IsNullOrWhiteSpace(config.LocalName))
        {
            var nameBytes = Encoding.UTF8.GetBytes(config.LocalName.Trim());
            var take = Math.Min(nameBytes.Length, 20);
            buf.Add((byte)(take + 1));
            buf.Add(take == nameBytes.Length ? (byte)0x09 : (byte)0x08);
            buf.AddRange(nameBytes.AsSpan(0, take).ToArray());
        }

        // Service UUID if space remains in 31-byte legacy AD packet
        if (BluetoothUuidCatalog.TryExtractShortUuid(config.ServiceUuid, out var shortSvc) && buf.Count + 4 <= 31)
        {
            buf.Add(3);
            buf.Add(0x03);
            buf.Add((byte)(shortSvc & 0xFF));
            buf.Add((byte)(shortSvc >> 8));
        }

        if (config.ManufacturerCompanyId is { } cid)
        {
            var mPayload = ParseOptionalHex(config.ManufacturerHex);
            if (buf.Count + 4 + mPayload.Length <= 31)
            {
                buf.Add((byte)(3 + mPayload.Length));
                buf.Add(0xFF);
                buf.Add((byte)(cid & 0xFF));
                buf.Add((byte)(cid >> 8));
                buf.AddRange(mPayload);
            }
        }

        return [.. buf];
    }

    private static string DescribeData(byte type, byte[] data)
    {
        switch (type)
        {
            case 0x01 when data.Length >= 1:
            {
                var flags = new List<string>();
                if ((data[0] & 0x01) != 0) flags.Add("LE Limited");
                if ((data[0] & 0x02) != 0) flags.Add("LE General Discoverable");
                if ((data[0] & 0x04) != 0) flags.Add("BR/EDR Not Supported");
                return flags.Count > 0 ? string.Join(" | ", flags) : $"0x{data[0]:X2}";
            }
            case 0x08:
            case 0x09:
                return Encoding.UTF8.GetString(data);
            case 0x0A when data.Length >= 1:
                return $"{unchecked((sbyte)data[0])} dBm";
            case 0x02 or 0x03 when data.Length >= 2:
            {
                var ids = new List<string>();
                for (var i = 0; i + 1 < data.Length; i += 2)
                {
                    var shortId = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i, 2));
                    ids.Add($"0x{shortId:X4} ({BluetoothUuidCatalog.DescribeService(BluetoothUuidCatalog.FromShortUuid(shortId))})");
                }
                return string.Join(", ", ids);
            }
            case 0x06 or 0x07 when data.Length >= 16:
            {
                var ids = new List<string>();
                for (var i = 0; i + 15 < data.Length; i += 16)
                {
                    var guid = new Guid(data.AsSpan(i, 16));
                    ids.Add($"{guid} ({BluetoothUuidCatalog.DescribeService(guid)})");
                }
                return string.Join(", ", ids);
            }
            case 0x16 when data.Length >= 2:
            {
                var svc = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
                var hex = BitConverter.ToString(data, 2).Replace('-', ' ');
                return data.Length > 2 ? $"SVC 0x{svc:X4}: {hex}" : $"SVC 0x{svc:X4}";
            }
            case 0xFF when data.Length >= 2:
            {
                var cid = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
                var hex = data.Length > 2 ? BitConverter.ToString(data, 2).Replace('-', ' ') : "(空)";
                return $"{BluetoothUuidCatalog.DescribeCompany(cid)}: {hex}";
            }
            default:
                return data.Length == 0 ? "(空)" : BitConverter.ToString(data).Replace('-', ' ');
        }
    }
}

public static class BleMtuStreamFramer
{
    public const int DefaultAttMtu = 23;

    public static int ComputeMaxWritePayload(int negotiatedMtu) =>
        Math.Clamp(negotiatedMtu - 3, 20, 512);

    public static IEnumerable<ReadOnlyMemory<byte>> ChunkForMtu(ReadOnlyMemory<byte> payload, int maxChunkSize)
    {
        var chunkSize = Math.Clamp(maxChunkSize, 1, 512);
        if (payload.IsEmpty) yield break;

        for (var offset = 0; offset < payload.Length; offset += chunkSize)
        {
            var len = Math.Min(chunkSize, payload.Length - offset);
            yield return payload.Slice(offset, len);
        }
    }
}
