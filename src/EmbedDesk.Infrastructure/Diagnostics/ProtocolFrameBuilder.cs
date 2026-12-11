using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace EmbedDesk.Infrastructure.Diagnostics;

public enum PayloadChecksumMode
{
    None,
    ModbusCrc16LoHi,
    ModbusCrc16HiLo,
    Crc16CcittXmodem,
    Crc16CcittFalse,
    Sum8,
    Xor8
}

public static class PayloadChecksumCodec
{
    public static IReadOnlyList<PayloadChecksumMode> AllModes { get; } =
    [
        PayloadChecksumMode.None,
        PayloadChecksumMode.ModbusCrc16LoHi,
        PayloadChecksumMode.ModbusCrc16HiLo,
        PayloadChecksumMode.Crc16CcittXmodem,
        PayloadChecksumMode.Crc16CcittFalse,
        PayloadChecksumMode.Sum8,
        PayloadChecksumMode.Xor8
    ];

    public static string GetDisplayName(PayloadChecksumMode mode) => mode switch
    {
        PayloadChecksumMode.None => "无校验",
        PayloadChecksumMode.ModbusCrc16LoHi => "Modbus CRC16 (低位在前)",
        PayloadChecksumMode.ModbusCrc16HiLo => "Modbus CRC16 (高位在前)",
        PayloadChecksumMode.Crc16CcittXmodem => "CRC16-CCITT (XMODEM)",
        PayloadChecksumMode.Crc16CcittFalse => "CRC16-CCITT (FALSE)",
        PayloadChecksumMode.Sum8 => "SUM8 (累加和)",
        PayloadChecksumMode.Xor8 => "XOR8 (异或 BCC)",
        _ => "无校验"
    };

    public static string GetShortName(PayloadChecksumMode mode) => mode switch
    {
        PayloadChecksumMode.None => "无",
        PayloadChecksumMode.ModbusCrc16LoHi => "CRC16-MB",
        PayloadChecksumMode.ModbusCrc16HiLo => "CRC16-MB(BE)",
        PayloadChecksumMode.Crc16CcittXmodem => "CRC16-XMODEM",
        PayloadChecksumMode.Crc16CcittFalse => "CRC16-FALSE",
        PayloadChecksumMode.Sum8 => "SUM8",
        PayloadChecksumMode.Xor8 => "XOR8",
        _ => "无"
    };

    public static ushort ComputeModbusCrc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (ushort)((crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0));
        }
        return crc;
    }

    public static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data, ushort initialValue)
    {
        var crc = initialValue;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var bit = 0; bit < 8; bit++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0));
        }
        return crc;
    }

    public static byte ComputeModbusLrc(ReadOnlySpan<byte> data)
    {
        byte sum = 0;
        foreach (var b in data) sum = unchecked((byte)(sum + b));
        return unchecked((byte)-sum);
    }

    public static byte[] ComputeCheckBytes(ReadOnlySpan<byte> payload, PayloadChecksumMode mode)
    {
        if (mode == PayloadChecksumMode.None || payload.IsEmpty) return [];
        switch (mode)
        {
            case PayloadChecksumMode.ModbusCrc16LoHi:
            {
                var crc = ComputeModbusCrc16(payload);
                return [(byte)(crc & 0xFF), (byte)(crc >> 8)];
            }
            case PayloadChecksumMode.ModbusCrc16HiLo:
            {
                var crc = ComputeModbusCrc16(payload);
                return [(byte)(crc >> 8), (byte)(crc & 0xFF)];
            }
            case PayloadChecksumMode.Crc16CcittXmodem:
            {
                var crc = ComputeCrc16Ccitt(payload, 0x0000);
                return [(byte)(crc >> 8), (byte)(crc & 0xFF)];
            }
            case PayloadChecksumMode.Crc16CcittFalse:
            {
                var crc = ComputeCrc16Ccitt(payload, 0xFFFF);
                return [(byte)(crc >> 8), (byte)(crc & 0xFF)];
            }
            case PayloadChecksumMode.Sum8:
            {
                byte sum = 0;
                foreach (var b in payload) sum = unchecked((byte)(sum + b));
                return [sum];
            }
            case PayloadChecksumMode.Xor8:
            {
                byte xor = 0;
                foreach (var b in payload) xor ^= b;
                return [xor];
            }
            default:
                return [];
        }
    }

    public static byte[] AppendChecksum(byte[] payload, PayloadChecksumMode mode)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (mode == PayloadChecksumMode.None || payload.Length == 0) return payload;
        var tail = ComputeCheckBytes(payload, mode);
        if (tail.Length == 0) return payload;
        var output = new byte[payload.Length + tail.Length];
        Buffer.BlockCopy(payload, 0, output, 0, payload.Length);
        Buffer.BlockCopy(tail, 0, output, payload.Length, tail.Length);
        return output;
    }

    public static string FormatPreview(ReadOnlySpan<byte> payload, PayloadChecksumMode mode)
    {
        var tail = ComputeCheckBytes(payload, mode);
        if (tail.Length == 0) return string.Empty;
        return "+ " + string.Join(' ', tail.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
    }
}

public enum ModbusTransportMode
{
    Rtu,
    Tcp,
    Ascii
}

public enum ModbusFunctionCode : byte
{
    ReadCoils = 0x01,
    ReadDiscreteInputs = 0x02,
    ReadHoldingRegisters = 0x03,
    ReadInputRegisters = 0x04,
    WriteSingleCoil = 0x05,
    WriteSingleRegister = 0x06,
    WriteMultipleCoils = 0x0F,
    WriteMultipleRegisters = 0x10
}

public enum ModbusRegisterDataType
{
    UInt16,
    Int16,
    Hex16,
    UInt32Abcd,
    UInt32Cdab,
    Float32Abcd,
    Float32Cdab
}

public sealed record ModbusRequestOptions
{
    public ModbusTransportMode Transport { get; init; } = ModbusTransportMode.Rtu;
    public byte SlaveId { get; init; } = 1;
    public ModbusFunctionCode FunctionCode { get; init; } = ModbusFunctionCode.ReadHoldingRegisters;
    public ushort StartAddress { get; init; }
    public ushort Quantity { get; init; } = 2;
    public string WriteValuesText { get; init; } = "1";
    public ModbusRegisterDataType RegisterDataType { get; init; } = ModbusRegisterDataType.UInt16;
    public ushort TransactionId { get; init; } = 1;
    public bool WrapWithDtu { get; init; }
    public string DtuPrefix { get; init; } = string.Empty;
    public bool DtuPrefixHex { get; init; } = true;
    public string DtuSuffix { get; init; } = string.Empty;
    public bool DtuSuffixHex { get; init; } = true;
}

public sealed record ModbusBuiltFrame(
    byte[] Bytes,
    string HexDisplay,
    string TextDisplay,
    bool IsAsciiWire,
    ushort TransactionId,
    string Summary);

public sealed record ModbusParsedRegister(
    ushort Address,
    ushort RawUInt16,
    short SignedInt16,
    string Hex);

public sealed record ModbusParsedResponse(
    bool IsValid,
    bool IsException,
    ModbusTransportMode Transport,
    byte SlaveId,
    byte FunctionCode,
    byte? ExceptionCode,
    string Summary,
    string DetailText,
    IReadOnlyList<bool> Coils,
    IReadOnlyList<ModbusParsedRegister> Registers);

public static class ModbusFrameCodec
{
    public static ModbusBuiltFrame BuildRequest(ModbusRequestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pdu = BuildPdu(options, out var pduSummary);

        byte[] core;
        var isAscii = false;
        switch (options.Transport)
        {
            case ModbusTransportMode.Rtu:
            {
                var body = new byte[1 + pdu.Length];
                body[0] = options.SlaveId;
                Buffer.BlockCopy(pdu, 0, body, 1, pdu.Length);
                core = PayloadChecksumCodec.AppendChecksum(body, PayloadChecksumMode.ModbusCrc16LoHi);
                break;
            }
            case ModbusTransportMode.Tcp:
            {
                core = new byte[7 + pdu.Length];
                BinaryPrimitives.WriteUInt16BigEndian(core.AsSpan(0, 2), options.TransactionId);
                BinaryPrimitives.WriteUInt16BigEndian(core.AsSpan(2, 2), 0); // Protocol ID = Modbus
                BinaryPrimitives.WriteUInt16BigEndian(core.AsSpan(4, 2), (ushort)(1 + pdu.Length));
                core[6] = options.SlaveId;
                Buffer.BlockCopy(pdu, 0, core, 7, pdu.Length);
                break;
            }
            case ModbusTransportMode.Ascii:
            {
                var body = new byte[1 + pdu.Length];
                body[0] = options.SlaveId;
                Buffer.BlockCopy(pdu, 0, body, 1, pdu.Length);
                var lrc = PayloadChecksumCodec.ComputeModbusLrc(body);
                var sb = new StringBuilder(1 + (body.Length + 1) * 2 + 2);
                sb.Append(':');
                foreach (var b in body) sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
                sb.Append(lrc.ToString("X2", CultureInfo.InvariantCulture));
                sb.Append("\r\n");
                core = Encoding.ASCII.GetBytes(sb.ToString());
                isAscii = true;
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(options));
        }

        var finalBytes = options.WrapWithDtu
            ? DtuFrameHelper.Wrap(core, options.DtuPrefix, options.DtuPrefixHex, options.DtuSuffix, options.DtuSuffixHex)
            : core;

        var hex = ByteUtilities.Encode(finalBytes, ByteFormat.Hex);
        var text = isAscii && !options.WrapWithDtu ? Encoding.ASCII.GetString(finalBytes) : hex;
        var modeTag = options.Transport switch
        {
            ModbusTransportMode.Tcp => $"TCP Tx={options.TransactionId}",
            ModbusTransportMode.Ascii => "ASCII",
            _ => "RTU"
        };
        var dtuTag = options.WrapWithDtu ? " + DTU" : string.Empty;
        return new ModbusBuiltFrame(
            finalBytes,
            hex,
            text,
            isAscii && !options.WrapWithDtu,
            options.TransactionId,
            $"Modbus {modeTag}{dtuTag} · 从站 {options.SlaveId} · {pduSummary} ({finalBytes.Length} B)");
    }

    public static bool TryParseResponse(
        ReadOnlySpan<byte> rawFrame,
        ModbusTransportMode mode,
        ushort? requestStartAddress,
        out ModbusParsedResponse response)
    {
        response = new ModbusParsedResponse(false, false, mode, 0, 0, null, "无效报文", string.Empty, [], []);
        if (rawFrame.Length < 4) return false;

        byte slaveId;
        ReadOnlySpan<byte> pdu;

        if (mode == ModbusTransportMode.Rtu)
        {
            if (rawFrame.Length < 5) return false;
            var expectedCrc = PayloadChecksumCodec.ComputeModbusCrc16(rawFrame[..^2]);
            var actualCrc = BinaryPrimitives.ReadUInt16LittleEndian(rawFrame[^2..]);
            if (expectedCrc != actualCrc)
            {
                response = response with { Summary = $"RTU CRC16 校验失败（期望 {expectedCrc:X4}，实际 {actualCrc:X4}）" };
                return false;
            }
            slaveId = rawFrame[0];
            pdu = rawFrame[1..^2];
        }
        else if (mode == ModbusTransportMode.Tcp)
        {
            if (rawFrame.Length < 9) return false;
            var proto = BinaryPrimitives.ReadUInt16BigEndian(rawFrame.Slice(2, 2));
            var len = BinaryPrimitives.ReadUInt16BigEndian(rawFrame.Slice(4, 2));
            if (proto != 0 || len < 2 || rawFrame.Length < 6 + len)
            {
                response = response with { Summary = "Modbus TCP MBAP 头或长度不匹配" };
                return false;
            }
            slaveId = rawFrame[6];
            pdu = rawFrame.Slice(7, len - 1);
        }
        else
        {
            var text = Encoding.ASCII.GetString(rawFrame).Trim();
            if (!text.StartsWith(':') || text.Length < 9 || (text.Length - 1) % 2 != 0)
            {
                response = response with { Summary = "Modbus ASCII 帧格式无效（需以 : 开头）" };
                return false;
            }
            byte[] decoded;
            try { decoded = Convert.FromHexString(text[1..]); }
            catch (FormatException) { return false; }
            if (decoded.Length < 4) return false;
            var expectedLrc = PayloadChecksumCodec.ComputeModbusLrc(decoded.AsSpan(0, decoded.Length - 1));
            if (expectedLrc != decoded[^1])
            {
                response = response with { Summary = $"ASCII LRC 校验失败（期望 {expectedLrc:X2}，实际 {decoded[^1]:X2}）" };
                return false;
            }
            slaveId = decoded[0];
            pdu = decoded.AsSpan(1, decoded.Length - 2);
        }

        if (pdu.Length < 2) return false;
        var fc = pdu[0];

        if ((fc & 0x80) != 0)
        {
            var exCode = pdu[1];
            var baseFc = (byte)(fc & 0x7F);
            var reason = DescribeException(exCode);
            response = new ModbusParsedResponse(
                IsValid: true,
                IsException: true,
                mode,
                slaveId,
                baseFc,
                exCode,
                $"从站 {slaveId} 返回异常 (0x{fc:X2})：{exCode:X2} {reason}",
                $"功能码 0x{baseFc:X2} 执行失败，异常码 0x{exCode:X2}（{reason}）。",
                [],
                []);
            return true;
        }

        var startAddr = requestStartAddress ?? 0;
        switch (fc)
        {
            case 0x01:
            case 0x02:
            {
                var byteCount = pdu[1];
                if (pdu.Length < 2 + byteCount) return false;
                var coils = new List<bool>(byteCount * 8);
                for (var b = 0; b < byteCount; b++)
                {
                    var val = pdu[2 + b];
                    for (var bit = 0; bit < 8; bit++)
                        coils.Add(((val >> bit) & 1) != 0);
                }
                var sb = new StringBuilder();
                for (var i = 0; i < coils.Count; i++)
                {
                    if (i > 0) sb.Append(i % 8 == 0 ? '\n' : "  ");
                    sb.Append(CultureInfo.InvariantCulture, $"[{(ushort)(startAddr + i)}]={((coils[i]) ? "ON" : "OFF")}");
                }
                response = new ModbusParsedResponse(true, false, mode, slaveId, fc, null,
                    $"从站 {slaveId} · 读{(fc == 1 ? "线圈" : "离散输入")}成功（{coils.Count} 位）",
                    sb.ToString(), coils, []);
                return true;
            }

            case 0x03:
            case 0x04:
            {
                var byteCount = pdu[1];
                if (byteCount % 2 != 0 || pdu.Length < 2 + byteCount) return false;
                var regCount = byteCount / 2;
                var regs = new List<ModbusParsedRegister>(regCount);
                var sb = new StringBuilder();
                for (var i = 0; i < regCount; i++)
                {
                    var u16 = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(2 + i * 2, 2));
                    var s16 = unchecked((short)u16);
                    var addr = unchecked((ushort)(startAddr + i));
                    var hex = $"0x{u16:X4}";
                    regs.Add(new ModbusParsedRegister(addr, u16, s16, hex));
                    sb.AppendLine(CultureInfo.InvariantCulture, $"[{addr}] {hex}  U16={u16}  I16={s16}");
                }
                if (regCount >= 2)
                {
                    sb.AppendLine("── 32位组合视图 (成对寄存器) ──");
                    for (var i = 0; i + 1 < regCount; i += 2)
                    {
                        var r0 = regs[i].RawUInt16;
                        var r1 = regs[i + 1].RawUInt16;
                        var abcd = ((uint)r0 << 16) | r1;
                        var cdab = ((uint)r1 << 16) | r0;
                        var fAbcd = BitConverter.UInt32BitsToSingle(abcd);
                        var fCdab = BitConverter.UInt32BitsToSingle(cdab);
                        sb.AppendLine(CultureInfo.InvariantCulture,
                            $"[{regs[i].Address}..{regs[i + 1].Address}] U32={abcd}  F32(ABCD)={fAbcd:G6}  F32(CDAB)={fCdab:G6}");
                    }
                }
                response = new ModbusParsedResponse(true, false, mode, slaveId, fc, null,
                    $"从站 {slaveId} · 读{(fc == 3 ? "保持" : "输入")}寄存器成功（{regCount} 个）",
                    sb.ToString().TrimEnd(), [], regs);
                return true;
            }

            case 0x05:
            case 0x06:
            case 0x0F:
            case 0x10:
            {
                if (pdu.Length < 5) return false;
                var addr = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                var valOrQty = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                var detail = fc switch
                {
                    0x05 => $"写单线圈 [{addr}] = {(valOrQty == 0xFF00 ? "ON (0xFF00)" : $"OFF (0x{valOrQty:X4})")}",
                    0x06 => $"写单寄存器 [{addr}] = {valOrQty} (0x{valOrQty:X4} / I16={unchecked((short)valOrQty)})",
                    0x0F => $"写多线圈确认：起始地址 {addr}，共 {valOrQty} 个",
                    _ => $"写多寄存器确认：起始地址 {addr}，共 {valOrQty} 个"
                };
                response = new ModbusParsedResponse(true, false, mode, slaveId, fc, null,
                    $"从站 {slaveId} · 写入确认 (0x{fc:X2})", detail, [], []);
                return true;
            }

            default:
                response = new ModbusParsedResponse(true, false, mode, slaveId, fc, null,
                    $"从站 {slaveId} · 功能码 0x{fc:X2}（{pdu.Length - 1} B 负载）",
                    ByteUtilities.Encode(pdu[1..].ToArray(), ByteFormat.Hex), [], []);
                return true;
        }
    }

    public static ushort ParseUInt16Flexible(string text, string fieldName)
    {
        var s = (text ?? string.Empty).Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ushort.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexVal)) return hexVal;
        }
        else if (ushort.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decVal))
        {
            return decVal;
        }
        throw new FormatException($"{fieldName} 需要 0–65535 的十进制或 0x 十六进制整数。");
    }

    private static byte[] BuildPdu(ModbusRequestOptions options, out string summary)
    {
        switch (options.FunctionCode)
        {
            case ModbusFunctionCode.ReadCoils:
            case ModbusFunctionCode.ReadDiscreteInputs:
            {
                var qty = Math.Clamp((int)options.Quantity, 1, 2000);
                var pdu = new byte[5];
                pdu[0] = (byte)options.FunctionCode;
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), options.StartAddress);
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), (ushort)qty);
                summary = $"{(options.FunctionCode == ModbusFunctionCode.ReadCoils ? "01 读线圈" : "02 读离散")} @{options.StartAddress}×{qty}";
                return pdu;
            }
            case ModbusFunctionCode.ReadHoldingRegisters:
            case ModbusFunctionCode.ReadInputRegisters:
            {
                var qty = Math.Clamp((int)options.Quantity, 1, 125);
                var pdu = new byte[5];
                pdu[0] = (byte)options.FunctionCode;
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), options.StartAddress);
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), (ushort)qty);
                summary = $"{(options.FunctionCode == ModbusFunctionCode.ReadHoldingRegisters ? "03 读保持" : "04 读输入")} @{options.StartAddress}×{qty}";
                return pdu;
            }
            case ModbusFunctionCode.WriteSingleCoil:
            {
                var on = ParseCoilBool(options.WriteValuesText);
                var pdu = new byte[5];
                pdu[0] = 0x05;
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), options.StartAddress);
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), on ? (ushort)0xFF00 : (ushort)0x0000);
                summary = $"05 写线圈 @{options.StartAddress}={(on ? "ON" : "OFF")}";
                return pdu;
            }
            case ModbusFunctionCode.WriteSingleRegister:
            {
                var reg = ParseSingleRegisterWord(options.WriteValuesText, options.RegisterDataType);
                var pdu = new byte[5];
                pdu[0] = 0x06;
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), options.StartAddress);
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), reg);
                summary = $"06 写寄存器 @{options.StartAddress}=0x{reg:X4} ({reg})";
                return pdu;
            }
            case ModbusFunctionCode.WriteMultipleCoils:
            {
                var bits = ParseCoilList(options.WriteValuesText);
                if (bits.Count is 0 or > 1968)
                    throw new FormatException("写多个线圈需要至少 1 个（最多 1968 个）0/1 值，例如 1,0,1,1。");
                var byteCount = (bits.Count + 7) / 8;
                var pdu = new byte[6 + byteCount];
                pdu[0] = 0x0F;
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), options.StartAddress);
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), (ushort)bits.Count);
                pdu[5] = (byte)byteCount;
                for (var i = 0; i < bits.Count; i++)
                {
                    if (bits[i]) pdu[6 + (i / 8)] |= (byte)(1 << (i % 8));
                }
                summary = $"0F 写多线圈 @{options.StartAddress}×{bits.Count}";
                return pdu;
            }
            case ModbusFunctionCode.WriteMultipleRegisters:
            {
                var words = ParseMultipleRegisterWords(options.WriteValuesText, options.RegisterDataType);
                if (words.Count is 0 or > 123)
                    throw new FormatException("写多个寄存器需要 1–123 个寄存器值，使用逗号或空格分隔。");
                var byteCount = words.Count * 2;
                var pdu = new byte[6 + byteCount];
                pdu[0] = 0x10;
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1, 2), options.StartAddress);
                BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3, 2), (ushort)words.Count);
                pdu[5] = (byte)byteCount;
                for (var i = 0; i < words.Count; i++)
                    BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(6 + i * 2, 2), words[i]);
                summary = $"10 写多寄存器 @{options.StartAddress}×{words.Count}";
                return pdu;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(options));
        }
    }

    private static bool ParseCoilBool(string text)
    {
        var s = (text ?? string.Empty).Trim().ToUpperInvariant();
        if (s is "1" or "ON" or "TRUE" or "FF00" or "0XFF00") return true;
        if (s is "0" or "OFF" or "FALSE" or "0000" or "0X0000" or "") return false;
        throw new FormatException("单线圈值支持 1/ON/true 或 0/OFF/false。");
    }

    private static List<bool> ParseCoilList(string text)
    {
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0) return [];
        var list = new List<bool>();
        var tokens = raw.Split([',', ' ', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 1 && tokens[0].Length > 1 && tokens[0].All(c => c is '0' or '1'))
        {
            foreach (var c in tokens[0]) list.Add(c == '1');
            return list;
        }
        foreach (var tok in tokens) list.Add(ParseCoilBool(tok));
        return list;
    }

    private static ushort ParseSingleRegisterWord(string text, ModbusRegisterDataType type)
    {
        var s = (text ?? string.Empty).Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || type == ModbusRegisterDataType.Hex16)
        {
            var hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
            if (ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var u)) return u;
            throw new FormatException($"无法解析十六进制寄存器值：{s}");
        }
        if (type == ModbusRegisterDataType.Int16 || s.StartsWith('-'))
        {
            if (short.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i16)) return unchecked((ushort)i16);
            throw new FormatException($"Int16 数值需在 -32768 至 32767 之间：{s}");
        }
        if (ushort.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u16)) return u16;
        throw new FormatException($"UInt16 数值需在 0 至 65535 之间：{s}");
    }

    private static List<ushort> ParseMultipleRegisterWords(string text, ModbusRegisterDataType type)
    {
        var tokens = (text ?? string.Empty).Split([',', ' ', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var words = new List<ushort>(tokens.Length * 2);
        foreach (var tok in tokens)
        {
            switch (type)
            {
                case ModbusRegisterDataType.UInt16:
                case ModbusRegisterDataType.Int16:
                case ModbusRegisterDataType.Hex16:
                    words.Add(ParseSingleRegisterWord(tok, type));
                    break;
                case ModbusRegisterDataType.UInt32Abcd:
                case ModbusRegisterDataType.UInt32Cdab:
                {
                    var u32 = tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                        ? uint.Parse(tok[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                        : uint.Parse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    var hi = (ushort)(u32 >> 16);
                    var lo = (ushort)(u32 & 0xFFFF);
                    if (type == ModbusRegisterDataType.UInt32Abcd) { words.Add(hi); words.Add(lo); }
                    else { words.Add(lo); words.Add(hi); }
                    break;
                }
                case ModbusRegisterDataType.Float32Abcd:
                case ModbusRegisterDataType.Float32Cdab:
                {
                    var f = float.Parse(tok, NumberStyles.Float, CultureInfo.InvariantCulture);
                    var bits = BitConverter.SingleToUInt32Bits(f);
                    var hi = (ushort)(bits >> 16);
                    var lo = (ushort)(bits & 0xFFFF);
                    if (type == ModbusRegisterDataType.Float32Abcd) { words.Add(hi); words.Add(lo); }
                    else { words.Add(lo); words.Add(hi); }
                    break;
                }
            }
        }
        return words;
    }

    private static string DescribeException(byte code) => code switch
    {
        0x01 => "非法功能码",
        0x02 => "非法数据地址",
        0x03 => "非法数据值",
        0x04 => "从站设备故障",
        0x05 => "已确认（耗时处理中）",
        0x06 => "从站设备忙",
        0x08 => "存储奇偶校验错",
        0x0A => "网关路径不可用",
        0x0B => "网关目标设备无响应",
        _ => "未知异常"
    };
}

public enum ModbusRegisterArea
{
    HoldingRegisters,
    InputRegisters,
    Coils,
    DiscreteInputs
}

public sealed record ModbusSlaveOptions
{
    public ModbusTransportMode Transport { get; init; } = ModbusTransportMode.Rtu;
    public byte SlaveId { get; init; } = 1;
    public bool RespondToAnySlaveId { get; init; }
    public byte? ForcedExceptionCode { get; init; }
    public bool WrapWithDtu { get; init; }
    public string DtuPrefix { get; init; } = string.Empty;
    public bool DtuPrefixHex { get; init; } = true;
    public string DtuSuffix { get; init; } = string.Empty;
    public bool DtuSuffixHex { get; init; } = true;
}

public sealed record ModbusSlaveProcessResult(
    bool Matched,
    bool IsBroadcastNoReply,
    bool IsException,
    byte RequestSlaveId,
    byte FunctionCode,
    string Summary,
    string DetailText,
    byte[] ResponseBytes,
    ModbusRegisterArea? TouchedArea,
    ushort TouchedStartAddress,
    ushort TouchedCount);

/// <summary>
/// Thread-safe simulated Modbus slave register &amp; coil memory + request/response processor
/// supporting RTU, TCP (MBAP) and ASCII for function codes 0x01..0x06, 0x0F and 0x10.
/// </summary>
public sealed class ModbusSlaveSimulator
{
    private readonly object _gate = new();
    private readonly Dictionary<ushort, bool> _coils = new();
    private readonly Dictionary<ushort, bool> _discreteInputs = new();
    private readonly Dictionary<ushort, ushort> _holdingRegisters = new();
    private readonly Dictionary<ushort, ushort> _inputRegisters = new();
    private readonly List<byte> _rxBuffer = new();
    private DateTime _lastRxUtc = DateTime.MinValue;

    public void ResetAll()
    {
        lock (_gate)
        {
            _coils.Clear();
            _discreteInputs.Clear();
            _holdingRegisters.Clear();
            _inputRegisters.Clear();
        }
    }

    public void PopulateDemoData(ushort startAddress = 0)
    {
        lock (_gate)
        {
            for (var i = 0; i < 8; i++)
            {
                var addr = unchecked((ushort)(startAddress + i));
                _coils[addr] = (i % 2) == 0;
                _discreteInputs[addr] = (i % 3) == 0;
                _holdingRegisters[addr] = unchecked((ushort)(1000 + i * 111));
                _inputRegisters[addr] = unchecked((ushort)(2500 + i * 25));
            }
            // Write sample IEEE-754 Float32 (23.5 -> 0x41BC 0x0000) to first pair for quick testing
            _holdingRegisters[startAddress] = 0x41BC;
            _holdingRegisters[unchecked((ushort)(startAddress + 1))] = 0x0000;
        }
    }

    public bool GetCoil(ushort address)
    {
        lock (_gate) return _coils.TryGetValue(address, out var v) && v;
    }

    public bool GetDiscreteInput(ushort address)
    {
        lock (_gate) return _discreteInputs.TryGetValue(address, out var v) && v;
    }

    public ushort GetHoldingRegister(ushort address)
    {
        lock (_gate) return _holdingRegisters.TryGetValue(address, out var v) ? v : (ushort)0;
    }

    public ushort GetInputRegister(ushort address)
    {
        lock (_gate) return _inputRegisters.TryGetValue(address, out var v) ? v : (ushort)0;
    }

    public void SetCoil(ushort address, bool value)
    {
        lock (_gate) _coils[address] = value;
    }

    public void SetDiscreteInput(ushort address, bool value)
    {
        lock (_gate) _discreteInputs[address] = value;
    }

    public void SetHoldingRegister(ushort address, ushort value)
    {
        lock (_gate) _holdingRegisters[address] = value;
    }

    public void SetInputRegister(ushort address, ushort value)
    {
        lock (_gate) _inputRegisters[address] = value;
    }

    public ushort[] SnapshotRegisters(ModbusRegisterArea area, ushort startAddress, int count)
    {
        count = Math.Clamp(count, 1, 128);
        var result = new ushort[count];
        lock (_gate)
        {
            var dict = area == ModbusRegisterArea.InputRegisters ? _inputRegisters : _holdingRegisters;
            for (var i = 0; i < count; i++)
            {
                var addr = unchecked((ushort)(startAddress + i));
                result[i] = dict.TryGetValue(addr, out var v) ? v : (ushort)0;
            }
        }
        return result;
    }

    public bool[] SnapshotBits(ModbusRegisterArea area, ushort startAddress, int count)
    {
        count = Math.Clamp(count, 1, 128);
        var result = new bool[count];
        lock (_gate)
        {
            var dict = area == ModbusRegisterArea.DiscreteInputs ? _discreteInputs : _coils;
            for (var i = 0; i < count; i++)
            {
                var addr = unchecked((ushort)(startAddress + i));
                result[i] = dict.TryGetValue(addr, out var v) && v;
            }
        }
        return result;
    }

    public void ClearRxBuffer()
    {
        lock (_gate) _rxBuffer.Clear();
    }

    /// <summary>
    /// Feeds raw incoming bytes from serial or TCP/UDP into a bounded frame buffer and processes any complete Modbus requests.
    /// </summary>
    public IReadOnlyList<ModbusSlaveProcessResult> ProcessIncomingChunk(ReadOnlySpan<byte> chunk, ModbusSlaveOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (chunk.IsEmpty) return [];

        var results = new List<ModbusSlaveProcessResult>();
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastRxUtc).TotalMilliseconds > 600 || _rxBuffer.Count + chunk.Length > 2048)
                _rxBuffer.Clear();
            _lastRxUtc = now;
            foreach (var b in chunk) _rxBuffer.Add(b);

            while (_rxBuffer.Count > 0)
            {
                var span = _rxBuffer.ToArray().AsSpan();
                if (!TryExtractAndProcessLocked(span, options, out var consumed, out var result))
                    break;

                results.Add(result);
                if (consumed <= 0 || consumed >= _rxBuffer.Count)
                {
                    _rxBuffer.Clear();
                    break;
                }
                _rxBuffer.RemoveRange(0, consumed);
            }
        }
        return results;
    }

    public bool TryProcessIncomingChunk(ReadOnlySpan<byte> chunk, ModbusSlaveOptions options, out ModbusSlaveProcessResult result)
    {
        var list = ProcessIncomingChunk(chunk, options);
        if (list.Count > 0)
        {
            result = list[0];
            return true;
        }
        result = default!;
        return false;
    }

    public bool TryProcessRequestFrame(ReadOnlySpan<byte> rawFrame, ModbusSlaveOptions options, out ModbusSlaveProcessResult result)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_gate)
        {
            return TryExtractAndProcessLocked(rawFrame, options, out _, out result);
        }
    }

    private bool TryExtractAndProcessLocked(
        ReadOnlySpan<byte> rawFrame,
        ModbusSlaveOptions options,
        out int consumedLength,
        out ModbusSlaveProcessResult result)
    {
        consumedLength = rawFrame.Length;
        result = new ModbusSlaveProcessResult(false, false, false, 0, 0, "未识别的请求帧", string.Empty, [], null, 0, 0);

        var inner = rawFrame;
        var dtuPrefixLen = 0;
        ReadOnlySpan<byte> dtuSuffix = [];
        if (options.WrapWithDtu)
        {
            var prefix = DtuFrameHelper.DecodeOptionalBytes(options.DtuPrefix, options.DtuPrefixHex);
            var suffix = DtuFrameHelper.DecodeOptionalBytes(options.DtuSuffix, options.DtuSuffixHex);
            if (prefix.Length > 0)
            {
                if (inner.Length < prefix.Length || !inner[..prefix.Length].SequenceEqual(prefix))
                    return false;
                dtuPrefixLen = prefix.Length;
                inner = inner[prefix.Length..];
            }
            dtuSuffix = suffix;
        }

        byte slaveId;
        ushort txId = 0;
        byte[] pduBytes;
        int innerConsumed;

        switch (options.Transport)
        {
            case ModbusTransportMode.Rtu:
            {
                if (inner.Length < 5) return false;
                var candidateLen = DetermineRtuRequestLength(inner);
                if (candidateLen > 0 && inner.Length >= candidateLen)
                {
                    var expectedCrc = PayloadChecksumCodec.ComputeModbusCrc16(inner[..(candidateLen - 2)]);
                    var actualCrc = BinaryPrimitives.ReadUInt16LittleEndian(inner.Slice(candidateLen - 2, 2));
                    if (expectedCrc != actualCrc) return false;
                    slaveId = inner[0];
                    pduBytes = inner.Slice(1, candidateLen - 3).ToArray();
                    innerConsumed = candidateLen;
                }
                else if (candidateLen == 0)
                {
                    var rtuSpan = inner;
                    if (!dtuSuffix.IsEmpty)
                    {
                        var suffixPos = inner.Length >= 5 ? inner[5..].IndexOf(dtuSuffix) : -1;
                        if (suffixPos < 0) return false;
                        rtuSpan = inner[..(5 + suffixPos)];
                    }
                    if (rtuSpan.Length < 5) return false;
                    var expectedCrc = PayloadChecksumCodec.ComputeModbusCrc16(rtuSpan[..^2]);
                    var actualCrc = BinaryPrimitives.ReadUInt16LittleEndian(rtuSpan[^2..]);
                    if (expectedCrc != actualCrc) return false;
                    slaveId = rtuSpan[0];
                    pduBytes = rtuSpan[1..^2].ToArray();
                    innerConsumed = rtuSpan.Length;
                }
                else
                {
                    return false;
                }
                break;
            }
            case ModbusTransportMode.Tcp:
            {
                if (inner.Length < 8) return false;
                txId = BinaryPrimitives.ReadUInt16BigEndian(inner.Slice(0, 2));
                var proto = BinaryPrimitives.ReadUInt16BigEndian(inner.Slice(2, 2));
                var len = BinaryPrimitives.ReadUInt16BigEndian(inner.Slice(4, 2));
                if (proto != 0 || len < 2 || inner.Length < 6 + len) return false;
                slaveId = inner[6];
                pduBytes = inner.Slice(7, len - 1).ToArray();
                innerConsumed = 6 + len;
                break;
            }
            case ModbusTransportMode.Ascii:
            {
                var startIdx = inner.IndexOf((byte)':');
                if (startIdx < 0) return false;
                var slice = inner[startIdx..];
                var lfIdx = slice.IndexOf((byte)'\n');
                var lineSpan = lfIdx >= 0 ? slice[..(lfIdx + 1)] : slice;
                var text = Encoding.ASCII.GetString(lineSpan).Trim();
                if (!text.StartsWith(':') || text.Length < 9 || (text.Length - 1) % 2 != 0) return false;
                byte[] decoded;
                try { decoded = Convert.FromHexString(text[1..]); }
                catch (FormatException) { return false; }
                if (decoded.Length < 4) return false;
                var expectedLrc = PayloadChecksumCodec.ComputeModbusLrc(decoded.AsSpan(0, decoded.Length - 1));
                if (expectedLrc != decoded[^1]) return false;
                slaveId = decoded[0];
                pduBytes = decoded.AsSpan(1, decoded.Length - 2).ToArray();
                innerConsumed = startIdx + lineSpan.Length;
                break;
            }
            default:
                return false;
        }

        if (!dtuSuffix.IsEmpty)
        {
            if (inner.Length < innerConsumed + dtuSuffix.Length ||
                !inner.Slice(innerConsumed, dtuSuffix.Length).SequenceEqual(dtuSuffix))
                return false;
        }
        consumedLength = dtuPrefixLen + innerConsumed + dtuSuffix.Length;

        ReadOnlySpan<byte> pdu = pduBytes;
        var consumedReqSlice = rawFrame[..Math.Min(rawFrame.Length, consumedLength)];
        if (pdu.IsEmpty) return false;
        var fc = pdu[0];

        if (!options.RespondToAnySlaveId && slaveId != 0 && slaveId != options.SlaveId)
        {
            result = new ModbusSlaveProcessResult(
                false, false, false, slaveId, fc,
                $"已忽略请求：目标站号 {slaveId} ≠ 从机 {options.SlaveId}",
                $"收到站号 {slaveId} 功能码 0x{fc:X2}，本机监听站号 {options.SlaveId}。",
                [], null, 0, 0);
            return true;
        }

        byte[] respPdu;
        string opSummary;
        string opDetail;
        var isException = false;
        ModbusRegisterArea? touchedArea = null;
        ushort touchedStart = 0;
        ushort touchedCount = 0;

        if (options.ForcedExceptionCode is { } injected)
        {
            isException = true;
            respPdu = [(byte)(fc | 0x80), injected];
            opSummary = $"从机模拟异常响应 0x{fc | 0x80:X2} (异常码 0x{injected:X2})";
            opDetail = $"请求站号 {slaveId} 功能码 0x{fc:X2} -> 按模拟设置返回异常码 0x{injected:X2}";
        }
        else
        {
            respPdu = ExecutePduLocked(fc, pdu, out isException, out opSummary, out opDetail, out touchedArea, out touchedStart, out touchedCount);
        }

        var isBroadcast = slaveId == 0 && options.Transport != ModbusTransportMode.Tcp;
        byte[] respWire = isBroadcast
            ? []
            : EncodeSlaveFrame(options, slaveId, txId, respPdu);

        var respHex = respWire.Length == 0
            ? "(广播帧不回复)"
            : (options.Transport == ModbusTransportMode.Ascii && !options.WrapWithDtu
                ? Encoding.ASCII.GetString(respWire).TrimEnd()
                : ByteUtilities.Encode(respWire, ByteFormat.Hex));

        var reqHex = ByteUtilities.Encode(consumedReqSlice.ToArray(), ByteFormat.Hex);
        var fullDetail = new StringBuilder()
            .AppendLine(opDetail)
            .AppendLine(CultureInfo.InvariantCulture, $"请求：{reqHex}")
            .Append(CultureInfo.InvariantCulture, $"应答：{respHex}")
            .ToString();

        result = new ModbusSlaveProcessResult(
            Matched: true,
            IsBroadcastNoReply: isBroadcast,
            IsException: isException,
            RequestSlaveId: slaveId,
            FunctionCode: fc,
            Summary: $"站号 {slaveId} · {opSummary}",
            DetailText: fullDetail,
            ResponseBytes: respWire,
            TouchedArea: touchedArea,
            TouchedStartAddress: touchedStart,
            TouchedCount: touchedCount);
        return true;
    }

    private static int DetermineRtuRequestLength(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 2) return 0;
        return frame[1] switch
        {
            0x01 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 => 8,
            0x0F or 0x10 => frame.Length >= 7 ? 9 + frame[6] : 9,
            _ => 0
        };
    }

    private byte[] ExecutePduLocked(
        byte fc,
        ReadOnlySpan<byte> pdu,
        out bool isException,
        out string summary,
        out string detail,
        out ModbusRegisterArea? touchedArea,
        out ushort touchedStart,
        out ushort touchedCount)
    {
        isException = false;
        touchedArea = null;
        touchedStart = 0;
        touchedCount = 0;

        switch (fc)
        {
            case 0x01:
            case 0x02:
            {
                if (pdu.Length != 5) return MakeException(fc, 0x03, "报文长度无效", out isException, out summary, out detail);
                var start = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                var qty = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                if (qty is 0 or > 2000) return MakeException(fc, 0x03, $"线圈数量 {qty} 越界 (1–2000)", out isException, out summary, out detail);

                var area = fc == 0x01 ? ModbusRegisterArea.Coils : ModbusRegisterArea.DiscreteInputs;
                var dict = fc == 0x01 ? _coils : _discreteInputs;
                var byteCount = (qty + 7) / 8;
                var resp = new byte[2 + byteCount];
                resp[0] = fc;
                resp[1] = (byte)byteCount;
                for (var i = 0; i < qty; i++)
                {
                    var addr = unchecked((ushort)(start + i));
                    if (dict.TryGetValue(addr, out var bit) && bit)
                        resp[2 + (i / 8)] |= (byte)(1 << (i % 8));
                }
                touchedArea = area;
                touchedStart = start;
                touchedCount = qty;
                var kindLabel = fc == 0x01 ? "读线圈" : "读离散输入";
                summary = $"{fc:X2} {kindLabel} @{start}×{qty}";
                detail = $"主站读取 {(fc == 0x01 ? "0x 线圈" : "1x 离散输入")} [{start}..{unchecked((ushort)(start + qty - 1))}]，共 {qty} 位";
                return resp;
            }

            case 0x03:
            case 0x04:
            {
                if (pdu.Length != 5) return MakeException(fc, 0x03, "报文长度无效", out isException, out summary, out detail);
                var start = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                var qty = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                if (qty is 0 or > 125) return MakeException(fc, 0x03, $"寄存器数量 {qty} 越界 (1–125)", out isException, out summary, out detail);

                var area = fc == 0x03 ? ModbusRegisterArea.HoldingRegisters : ModbusRegisterArea.InputRegisters;
                var dict = fc == 0x03 ? _holdingRegisters : _inputRegisters;
                var byteCount = qty * 2;
                var resp = new byte[2 + byteCount];
                resp[0] = fc;
                resp[1] = (byte)byteCount;
                for (var i = 0; i < qty; i++)
                {
                    var addr = unchecked((ushort)(start + i));
                    var val = dict.TryGetValue(addr, out var v) ? v : (ushort)0;
                    BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(2 + i * 2, 2), val);
                }
                touchedArea = area;
                touchedStart = start;
                touchedCount = qty;
                var kindLabel = fc == 0x03 ? "读保持寄存器" : "读输入寄存器";
                summary = $"{fc:X2} {kindLabel} @{start}×{qty}";
                detail = $"主站读取 {(fc == 0x03 ? "4x 保持" : "3x 输入")}寄存器 [{start}..{unchecked((ushort)(start + qty - 1))}]，共 {qty} 个";
                return resp;
            }

            case 0x05:
            {
                if (pdu.Length != 5) return MakeException(fc, 0x03, "报文长度无效", out isException, out summary, out detail);
                var addr = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                var rawVal = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                if (rawVal is not 0xFF00 and not 0x0000)
                    return MakeException(fc, 0x03, $"单线圈写入值 0x{rawVal:X4} 非法（仅允许 FF00/0000）", out isException, out summary, out detail);
                var bit = rawVal == 0xFF00;
                _coils[addr] = bit;
                touchedArea = ModbusRegisterArea.Coils;
                touchedStart = addr;
                touchedCount = 1;
                summary = $"05 写单线圈 @{addr}={(bit ? "ON" : "OFF")}";
                detail = $"主站写入 0x 线圈 [{addr}] = {(bit ? "ON (1)" : "OFF (0)")}";
                return pdu[..5].ToArray();
            }

            case 0x06:
            {
                if (pdu.Length != 5) return MakeException(fc, 0x03, "报文长度无效", out isException, out summary, out detail);
                var addr = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                var val = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                _holdingRegisters[addr] = val;
                touchedArea = ModbusRegisterArea.HoldingRegisters;
                touchedStart = addr;
                touchedCount = 1;
                summary = $"06 写单寄存器 @{addr}={val}";
                detail = $"主站写入 4x 保持寄存器 [{addr}] = {val} (0x{val:X4})";
                return pdu[..5].ToArray();
            }

            case 0x0F:
            {
                if (pdu.Length < 6) return MakeException(fc, 0x03, "写多线圈报文过短", out isException, out summary, out detail);
                var start = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                var qty = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                var byteCount = pdu[5];
                if (qty is 0 or > 1968 || byteCount != (qty + 7) / 8 || pdu.Length < 6 + byteCount)
                    return MakeException(fc, 0x03, $"写多线圈参数或字节数不一致 (qty={qty}, bytes={byteCount})", out isException, out summary, out detail);
                for (var i = 0; i < qty; i++)
                {
                    var addr = unchecked((ushort)(start + i));
                    var bit = ((pdu[6 + (i / 8)] >> (i % 8)) & 1) != 0;
                    _coils[addr] = bit;
                }
                touchedArea = ModbusRegisterArea.Coils;
                touchedStart = start;
                touchedCount = qty;
                var resp = new byte[5];
                resp[0] = 0x0F;
                BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(1, 2), start);
                BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(3, 2), qty);
                summary = $"0F 写多线圈 @{start}×{qty}";
                detail = $"主站写入 0x 线圈 [{start}..{unchecked((ushort)(start + qty - 1))}]，共 {qty} 位";
                return resp;
            }

            case 0x10:
            {
                if (pdu.Length < 6) return MakeException(fc, 0x03, "写多寄存器报文过短", out isException, out summary, out detail);
                var start = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                var qty = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                var byteCount = pdu[5];
                if (qty is 0 or > 123 || byteCount != qty * 2 || pdu.Length < 6 + byteCount)
                    return MakeException(fc, 0x03, $"写多寄存器参数或字节数不一致 (qty={qty}, bytes={byteCount})", out isException, out summary, out detail);
                for (var i = 0; i < qty; i++)
                {
                    var addr = unchecked((ushort)(start + i));
                    _holdingRegisters[addr] = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(6 + i * 2, 2));
                }
                touchedArea = ModbusRegisterArea.HoldingRegisters;
                touchedStart = start;
                touchedCount = qty;
                var resp = new byte[5];
                resp[0] = 0x10;
                BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(1, 2), start);
                BinaryPrimitives.WriteUInt16BigEndian(resp.AsSpan(3, 2), qty);
                summary = $"10 写多寄存器 @{start}×{qty}";
                detail = $"主站写入 4x 保持寄存器 [{start}..{unchecked((ushort)(start + qty - 1))}]，共 {qty} 个";
                return resp;
            }

            default:
                return MakeException(fc, 0x01, $"不支持的功能码 0x{fc:X2}", out isException, out summary, out detail);
        }
    }

    private static byte[] MakeException(byte fc, byte exCode, string msg, out bool isException, out string summary, out string detail)
    {
        isException = true;
        summary = $"异常 0x{fc | 0x80:X2} (0x{exCode:X2})";
        detail = $"请求功能码 0x{fc:X2} 被拒绝：{msg}，返回异常码 0x{exCode:X2}";
        return [(byte)(fc | 0x80), exCode];
    }

    private static byte[] EncodeSlaveFrame(ModbusSlaveOptions options, byte slaveId, ushort txId, byte[] pdu)
    {
        byte[] core;
        switch (options.Transport)
        {
            case ModbusTransportMode.Rtu:
            {
                var body = new byte[1 + pdu.Length];
                body[0] = slaveId;
                Buffer.BlockCopy(pdu, 0, body, 1, pdu.Length);
                core = PayloadChecksumCodec.AppendChecksum(body, PayloadChecksumMode.ModbusCrc16LoHi);
                break;
            }
            case ModbusTransportMode.Tcp:
            {
                core = new byte[7 + pdu.Length];
                BinaryPrimitives.WriteUInt16BigEndian(core.AsSpan(0, 2), txId);
                BinaryPrimitives.WriteUInt16BigEndian(core.AsSpan(2, 2), 0);
                BinaryPrimitives.WriteUInt16BigEndian(core.AsSpan(4, 2), (ushort)(1 + pdu.Length));
                core[6] = slaveId;
                Buffer.BlockCopy(pdu, 0, core, 7, pdu.Length);
                break;
            }
            case ModbusTransportMode.Ascii:
            {
                var body = new byte[1 + pdu.Length];
                body[0] = slaveId;
                Buffer.BlockCopy(pdu, 0, body, 1, pdu.Length);
                var lrc = PayloadChecksumCodec.ComputeModbusLrc(body);
                var sb = new StringBuilder(1 + (body.Length + 1) * 2 + 2);
                sb.Append(':');
                foreach (var b in body) sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
                sb.Append(lrc.ToString("X2", CultureInfo.InvariantCulture));
                sb.Append("\r\n");
                core = Encoding.ASCII.GetBytes(sb.ToString());
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(options));
        }

        return options.WrapWithDtu
            ? DtuFrameHelper.Wrap(core, options.DtuPrefix, options.DtuPrefixHex, options.DtuSuffix, options.DtuSuffixHex)
            : core;
    }
}

public sealed record DtuQuickTemplate(string Name, string Payload, bool IsHex, bool AppendCrLf, string Description);

public static class DtuFrameHelper
{
    public static IReadOnlyList<DtuQuickTemplate> BuiltinTemplates { get; } =
    [
        new("DTU 注册包 (HEX)", "FE 01 00 08 30 30 30 31", true, false, "示例 8 字节 DTU 设备登录注册包"),
        new("DTU 心跳包 (ASCII)", "HEARTBEAT", false, true, "常用文本心跳包（自动追加 CRLF）"),
        new("进入 AT 透传指令 (+++)", "+++", false, false, "串口 DTU 退出透传进入配置态（无换行）"),
        new("确认进入 AT (a)", "a", false, false, "有人/合宙等 DTU 收到 +++ 回复 a 后发送确认"),
        new("查询版本 (AT+VER?)", "AT+VER?", false, true, "查询 DTU 固件版本"),
        new("查询信号 (AT+CSQ?)", "AT+CSQ?", false, true, "查询 4G/NB-IoT 信号强度 RSSI"),
        new("查询连接 (AT+SOCK?)", "AT+SOCK?", false, true, "查询目标服务器与端口配置"),
        new("退出 AT 回透传 (AT+ENTM)", "AT+ENTM", false, true, "退出 AT 配置并恢复数据透传")
    ];

    public static byte[] Wrap(byte[] innerPayload, string? prefix, bool prefixHex, string? suffix, bool suffixHex)
    {
        ArgumentNullException.ThrowIfNull(innerPayload);
        var head = DecodeOptionalBytes(prefix, prefixHex);
        var tail = DecodeOptionalBytes(suffix, suffixHex);
        if (head.Length == 0 && tail.Length == 0) return innerPayload;

        var result = new byte[head.Length + innerPayload.Length + tail.Length];
        if (head.Length > 0) Buffer.BlockCopy(head, 0, result, 0, head.Length);
        Buffer.BlockCopy(innerPayload, 0, result, head.Length, innerPayload.Length);
        if (tail.Length > 0) Buffer.BlockCopy(tail, 0, result, head.Length + innerPayload.Length, tail.Length);
        return result;
    }

    public static byte[] DecodeOptionalBytes(string? text, bool isHex)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return isHex
            ? ByteUtilities.Decode(text, ByteFormat.Hex)
            : Encoding.UTF8.GetBytes(text);
    }
}
