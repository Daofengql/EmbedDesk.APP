using System.Buffers.Binary;
using System.Text;
using EmbedDesk.Infrastructure.Diagnostics;
using Xunit;

namespace EmbedDesk.Core.Tests;

public sealed class ProtocolFrameBuilderTests
{
    [Fact]
    public void PayloadChecksumCodec_ComputesStandardVectorsAccurately()
    {
        var modbusReq = new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02 };
        var appendedLoHi = PayloadChecksumCodec.AppendChecksum(modbusReq, PayloadChecksumMode.ModbusCrc16LoHi);
        Assert.Equal(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02, 0xC4, 0x0B }, appendedLoHi);
        Assert.Equal("+ C4 0B", PayloadChecksumCodec.FormatPreview(modbusReq, PayloadChecksumMode.ModbusCrc16LoHi));

        var appendedHiLo = PayloadChecksumCodec.AppendChecksum(modbusReq, PayloadChecksumMode.ModbusCrc16HiLo);
        Assert.Equal(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02, 0x0B, 0xC4 }, appendedHiLo);

        var check = "123456789"u8.ToArray();
        Assert.Equal(new byte[] { 0x31, 0xC3 }, PayloadChecksumCodec.ComputeCheckBytes(check, PayloadChecksumMode.Crc16CcittXmodem));
        Assert.Equal(new byte[] { 0x29, 0xB1 }, PayloadChecksumCodec.ComputeCheckBytes(check, PayloadChecksumMode.Crc16CcittFalse));
        Assert.Equal(new byte[] { 0x06 }, PayloadChecksumCodec.ComputeCheckBytes(modbusReq, PayloadChecksumMode.Sum8));
        Assert.Equal(new byte[] { 0x00 }, PayloadChecksumCodec.ComputeCheckBytes(modbusReq, PayloadChecksumMode.Xor8));
        Assert.Empty(PayloadChecksumCodec.ComputeCheckBytes(modbusReq, PayloadChecksumMode.None));
    }

    [Fact]
    public void ModbusFrameCodec_BuildsRtuTcpAsciiAndDtuWrappedFrames()
    {
        // RTU 03 Read Holding Registers
        var rtuRead = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu,
            SlaveId = 1,
            FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress = 0,
            Quantity = 2
        });
        Assert.Equal("01 03 00 00 00 02 C4 0B", rtuRead.HexDisplay);

        // TCP 03 Read Holding Registers with MBAP TxId=7
        var tcpRead = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Tcp,
            SlaveId = 1,
            FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress = 0,
            Quantity = 2,
            TransactionId = 7
        });
        Assert.Equal("00 07 00 00 00 06 01 03 00 00 00 02", tcpRead.HexDisplay);

        // ASCII 03 Read Holding Registers (LRC of 01 03 00 00 00 02 = 0xFA)
        var asciiRead = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Ascii,
            SlaveId = 1,
            FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress = 0,
            Quantity = 2
        });
        Assert.True(asciiRead.IsAsciiWire);
        Assert.Equal(":010300000002FA\r\n", asciiRead.TextDisplay);

        // Write Single Coil ON -> 0xFF00
        var writeCoil = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu,
            SlaveId = 2,
            FunctionCode = ModbusFunctionCode.WriteSingleCoil,
            StartAddress = 0x0010,
            WriteValuesText = "ON"
        });
        Assert.Equal(new byte[] { 0x02, 0x05, 0x00, 0x10, 0xFF, 0x00 }, writeCoil.Bytes[..6]);

        // Write Multiple Coils 1,0,1,1 (LSB-first: bit0=1, bit1=0, bit2=1, bit3=1 -> 0x0D)
        var writeCoils = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu,
            SlaveId = 1,
            FunctionCode = ModbusFunctionCode.WriteMultipleCoils,
            StartAddress = 0,
            WriteValuesText = "1,0,1,1"
        });
        Assert.Equal(new byte[] { 0x01, 0x0F, 0x00, 0x00, 0x00, 0x04, 0x01, 0x0D }, writeCoils.Bytes[..8]);

        // Write Multiple Registers Float32 ABCD (23.5f = 0x41BC0000)
        var writeFloat = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu,
            SlaveId = 1,
            FunctionCode = ModbusFunctionCode.WriteMultipleRegisters,
            StartAddress = 100,
            RegisterDataType = ModbusRegisterDataType.Float32Abcd,
            WriteValuesText = "23.5"
        });
        Assert.Equal(new byte[] { 0x01, 0x10, 0x00, 0x64, 0x00, 0x02, 0x04, 0x41, 0xBC, 0x00, 0x00 }, writeFloat.Bytes[..11]);

        // DTU prefix/suffix wrap
        var wrapped = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu,
            SlaveId = 1,
            FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress = 0,
            Quantity = 2,
            WrapWithDtu = true,
            DtuPrefix = "FE 01",
            DtuPrefixHex = true,
            DtuSuffix = "0D 0A",
            DtuSuffixHex = true
        });
        Assert.Equal("FE 01 01 03 00 00 00 02 C4 0B 0D 0A", wrapped.HexDisplay);
    }

    [Fact]
    public void ModbusFrameCodec_ParsesResponsesAndExceptionsAndRejectsCorruptCrc()
    {
        // RTU 03 response containing 2 registers forming Float32 ABCD = 23.5f (0x41BC, 0x0000)
        var body = new byte[] { 0x01, 0x03, 0x04, 0x41, 0xBC, 0x00, 0x00 };
        var rtuResp = PayloadChecksumCodec.AppendChecksum(body, PayloadChecksumMode.ModbusCrc16LoHi);

        Assert.True(ModbusFrameCodec.TryParseResponse(rtuResp, ModbusTransportMode.Rtu, 100, out var parsed));
        Assert.False(parsed.IsException);
        Assert.Equal(2, parsed.Registers.Count);
        Assert.Equal((ushort)100, parsed.Registers[0].Address);
        Assert.Equal((ushort)0x41BC, parsed.Registers[0].RawUInt16);
        Assert.Contains("F32(ABCD)=23.5", parsed.DetailText, StringComparison.Ordinal);

        // Corrupt last CRC byte -> must reject
        rtuResp[^1] ^= 0xFF;
        Assert.False(ModbusFrameCodec.TryParseResponse(rtuResp, ModbusTransportMode.Rtu, 100, out var bad));
        Assert.Contains("CRC16", bad.Summary, StringComparison.Ordinal);

        // TCP exception frame (0x83, 0x02 = Illegal Data Address)
        var tcpEx = new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x03, 0x01, 0x83, 0x02 };
        Assert.True(ModbusFrameCodec.TryParseResponse(tcpEx, ModbusTransportMode.Tcp, 0, out var exResp));
        Assert.True(exResp.IsException);
        Assert.Equal((byte)0x02, exResp.ExceptionCode);
        Assert.Contains("非法数据地址", exResp.Summary, StringComparison.Ordinal);

        // RTU 01 coil response (0b00001011 -> [0]=ON,[1]=ON,[2]=OFF,[3]=ON)
        var coilResp = PayloadChecksumCodec.AppendChecksum([0x01, 0x01, 0x01, 0x0B], PayloadChecksumMode.ModbusCrc16LoHi);
        Assert.True(ModbusFrameCodec.TryParseResponse(coilResp, ModbusTransportMode.Rtu, 0, out var coils));
        Assert.Equal(8, coils.Coils.Count);
        Assert.True(coils.Coils[0]);
        Assert.True(coils.Coils[1]);
        Assert.False(coils.Coils[2]);
        Assert.True(coils.Coils[3]);
    }

    [Fact]
    public void ModbusSlaveSimulator_DemoResetAndDirectAccess_WorkAcrossAllAreas()
    {
        var sim = new ModbusSlaveSimulator();
        sim.PopulateDemoData(0);

        Assert.NotEmpty(sim.SnapshotRegisters(ModbusRegisterArea.HoldingRegisters, 0, 8));
        Assert.NotEmpty(sim.SnapshotRegisters(ModbusRegisterArea.InputRegisters, 0, 8));
        Assert.NotEmpty(sim.SnapshotBits(ModbusRegisterArea.Coils, 0, 8));
        Assert.NotEmpty(sim.SnapshotBits(ModbusRegisterArea.DiscreteInputs, 0, 8));

        sim.SetHoldingRegister(50, 0x1234);
        sim.SetInputRegister(51, 0x5678);
        sim.SetCoil(12, true);
        sim.SetDiscreteInput(13, true);

        Assert.Equal((ushort)0x1234, sim.GetHoldingRegister(50));
        Assert.Equal((ushort)0x5678, sim.GetInputRegister(51));
        Assert.True(sim.GetCoil(12));
        Assert.True(sim.GetDiscreteInput(13));

        sim.ResetAll();
        Assert.Equal((ushort)0, sim.GetHoldingRegister(50));
        Assert.Equal((ushort)0, sim.GetInputRegister(51));
        Assert.False(sim.GetCoil(12));
        Assert.False(sim.GetDiscreteInput(13));
    }

    [Theory]
    [InlineData(ModbusTransportMode.Rtu)]
    [InlineData(ModbusTransportMode.Tcp)]
    [InlineData(ModbusTransportMode.Ascii)]
    public void ModbusSlaveSimulator_RoundTripsAllFunctionsAcrossTransports(ModbusTransportMode transport)
    {
        var sim = new ModbusSlaveSimulator();
        sim.SetCoil(10, true);
        sim.SetCoil(11, false);
        sim.SetDiscreteInput(20, true);
        sim.SetDiscreteInput(21, false);
        sim.SetDiscreteInput(22, true);
        sim.SetInputRegister(200, 0x1234);
        sim.SetInputRegister(201, 0xABCD);
        sim.SetHoldingRegister(100, 0x41BC);
        sim.SetHoldingRegister(101, 0x0000);

        var opts = new ModbusSlaveOptions { Transport = transport, SlaveId = 1 };

        // 01 Read Coils
        var r01 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = transport, SlaveId = 1, FunctionCode = ModbusFunctionCode.ReadCoils,
            StartAddress = 10, Quantity = 2, TransactionId = 11
        });
        Assert.True(sim.TryProcessIncomingChunk(r01.Bytes, opts, out var res01));
        Assert.True(res01.Matched);
        Assert.False(res01.IsException);
        Assert.True(ModbusFrameCodec.TryParseResponse(res01.ResponseBytes, transport, 10, out var p01));
        Assert.True(p01.Coils[0]);
        Assert.False(p01.Coils[1]);

        // 02 Read Discrete Inputs
        var r02 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = transport, SlaveId = 1, FunctionCode = ModbusFunctionCode.ReadDiscreteInputs,
            StartAddress = 20, Quantity = 3, TransactionId = 12
        });
        Assert.True(sim.TryProcessIncomingChunk(r02.Bytes, opts, out var res02));
        Assert.True(ModbusFrameCodec.TryParseResponse(res02.ResponseBytes, transport, 20, out var p02));
        Assert.True(p02.Coils[0]);
        Assert.False(p02.Coils[1]);
        Assert.True(p02.Coils[2]);

        // 03 Read Holding Registers (Float32 ABCD = 23.5)
        var r03 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = transport, SlaveId = 1, FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress = 100, Quantity = 2, TransactionId = 13
        });
        Assert.True(sim.TryProcessIncomingChunk(r03.Bytes, opts, out var res03));
        Assert.True(ModbusFrameCodec.TryParseResponse(res03.ResponseBytes, transport, 100, out var p03));
        Assert.Contains("F32(ABCD)=23.5", p03.DetailText, StringComparison.Ordinal);
        if (transport == ModbusTransportMode.Tcp)
        {
            Assert.Equal((ushort)13, BinaryPrimitives.ReadUInt16BigEndian(res03.ResponseBytes.AsSpan(0, 2)));
        }

        // 04 Read Input Registers
        var r04 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = transport, SlaveId = 1, FunctionCode = ModbusFunctionCode.ReadInputRegisters,
            StartAddress = 200, Quantity = 2, TransactionId = 14
        });
        Assert.True(sim.TryProcessIncomingChunk(r04.Bytes, opts, out var res04));
        Assert.True(ModbusFrameCodec.TryParseResponse(res04.ResponseBytes, transport, 200, out var p04));
        Assert.Equal((ushort)0x1234, p04.Registers[0].RawUInt16);
        Assert.Equal((ushort)0xABCD, p04.Registers[1].RawUInt16);

        // 05 Write Single Coil
        var r05 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = transport, SlaveId = 1, FunctionCode = ModbusFunctionCode.WriteSingleCoil,
            StartAddress = 11, WriteValuesText = "ON", TransactionId = 15
        });
        Assert.True(sim.TryProcessIncomingChunk(r05.Bytes, opts, out var res05));
        Assert.True(res05.Matched);
        Assert.Equal(ModbusRegisterArea.Coils, res05.TouchedArea);
        Assert.True(sim.GetCoil(11));
        Assert.True(ModbusFrameCodec.TryParseResponse(res05.ResponseBytes, transport, 11, out _));

        // 06 Write Single Register
        var r06 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = transport, SlaveId = 1, FunctionCode = ModbusFunctionCode.WriteSingleRegister,
            StartAddress = 102, WriteValuesText = "4660", TransactionId = 16
        });
        Assert.True(sim.TryProcessIncomingChunk(r06.Bytes, opts, out var res06));
        Assert.Equal((ushort)4660, sim.GetHoldingRegister(102));
        Assert.True(ModbusFrameCodec.TryParseResponse(res06.ResponseBytes, transport, 102, out _));

        // 0F Write Multiple Coils
        var r0F = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = transport, SlaveId = 1, FunctionCode = ModbusFunctionCode.WriteMultipleCoils,
            StartAddress = 30, WriteValuesText = "1,0,1,1", TransactionId = 17
        });
        Assert.True(sim.TryProcessIncomingChunk(r0F.Bytes, opts, out var res0F));
        Assert.True(sim.GetCoil(30));
        Assert.False(sim.GetCoil(31));
        Assert.True(sim.GetCoil(32));
        Assert.True(sim.GetCoil(33));
        Assert.True(ModbusFrameCodec.TryParseResponse(res0F.ResponseBytes, transport, 30, out _));

        // 10 Write Multiple Registers (Float32 ABCD = 12.5 -> 0x4148, 0x0000)
        var r10 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = transport, SlaveId = 1, FunctionCode = ModbusFunctionCode.WriteMultipleRegisters,
            StartAddress = 110, RegisterDataType = ModbusRegisterDataType.Float32Abcd,
            WriteValuesText = "12.5", TransactionId = 18
        });
        Assert.True(sim.TryProcessIncomingChunk(r10.Bytes, opts, out var res10));
        Assert.Equal((ushort)0x4148, sim.GetHoldingRegister(110));
        Assert.Equal((ushort)0x0000, sim.GetHoldingRegister(111));
        Assert.True(ModbusFrameCodec.TryParseResponse(res10.ResponseBytes, transport, 110, out _));
    }

    [Fact]
    public void ModbusSlaveSimulator_HandlesCrcMismatchBroadcastAndExceptions()
    {
        var sim = new ModbusSlaveSimulator();
        var opts = new ModbusSlaveOptions { Transport = ModbusTransportMode.Rtu, SlaveId = 1 };

        // Bad CRC ignored
        var req = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu, SlaveId = 1, FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress = 0, Quantity = 1
        });
        var corrupt = (byte[])req.Bytes.Clone();
        corrupt[^1] ^= 0xFF;
        Assert.False(sim.TryProcessIncomingChunk(corrupt, opts, out _));
        sim.ClearRxBuffer();

        // Station ID mismatch is consumed from buffer as Matched=false with no reply unless RespondToAnySlaveId = true
        var reqSlave5 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu, SlaveId = 5, FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress = 0, Quantity = 1
        });
        Assert.True(sim.TryProcessIncomingChunk(reqSlave5.Bytes, opts, out var mismatch));
        Assert.False(mismatch.Matched);
        Assert.Empty(mismatch.ResponseBytes);
        Assert.True(sim.TryProcessIncomingChunk(reqSlave5.Bytes, opts with { RespondToAnySlaveId = true }, out var anyRes));
        Assert.True(anyRes.Matched);
        Assert.Equal((byte)5, anyRes.RequestSlaveId);
        Assert.Equal((byte)5, anyRes.ResponseBytes[0]);

        // Broadcast write mutates memory with no reply
        var broadcastWrite = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu, SlaveId = 0, FunctionCode = ModbusFunctionCode.WriteSingleRegister,
            StartAddress = 5, WriteValuesText = "777"
        });
        Assert.True(sim.TryProcessIncomingChunk(broadcastWrite.Bytes, opts, out var bcRes));
        Assert.True(bcRes.Matched);
        Assert.True(bcRes.IsBroadcastNoReply);
        Assert.Empty(bcRes.ResponseBytes);
        Assert.Equal((ushort)777, sim.GetHoldingRegister(5));

        // Unknown function code -> exception 0x01
        var unknownFc = PayloadChecksumCodec.AppendChecksum([0x01, 0x17, 0x00, 0x00, 0x00, 0x01], PayloadChecksumMode.ModbusCrc16LoHi);
        Assert.True(sim.TryProcessIncomingChunk(unknownFc, opts, out var ex01));
        Assert.True(ex01.IsException);
        Assert.True(ModbusFrameCodec.TryParseResponse(ex01.ResponseBytes, ModbusTransportMode.Rtu, 0, out var parsed01));
        Assert.Equal((byte)0x01, parsed01.ExceptionCode);

        // Invalid single coil value -> exception 0x03
        var badCoilVal = PayloadChecksumCodec.AppendChecksum([0x01, 0x05, 0x00, 0x00, 0x12, 0x34], PayloadChecksumMode.ModbusCrc16LoHi);
        Assert.True(sim.TryProcessIncomingChunk(badCoilVal, opts, out var ex03));
        Assert.True(ex03.IsException);
        Assert.True(ModbusFrameCodec.TryParseResponse(ex03.ResponseBytes, ModbusTransportMode.Rtu, 0, out var parsed03));
        Assert.Equal((byte)0x03, parsed03.ExceptionCode);

        // Forced exception 0x04 must not mutate registers on write
        var write10 = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu, SlaveId = 1, FunctionCode = ModbusFunctionCode.WriteSingleRegister,
            StartAddress = 6, WriteValuesText = "888"
        });
        Assert.True(sim.TryProcessIncomingChunk(write10.Bytes, opts with { ForcedExceptionCode = 0x04 }, out var ex04));
        Assert.True(ex04.IsException);
        Assert.Equal((ushort)0, sim.GetHoldingRegister(6));
        Assert.True(ModbusFrameCodec.TryParseResponse(ex04.ResponseBytes, ModbusTransportMode.Rtu, 0, out var parsed04));
        Assert.Equal((byte)0x04, parsed04.ExceptionCode);
    }

    [Fact]
    public void ModbusSlaveSimulator_ReassemblesFragmentedAndDtuWrappedMultiFrames()
    {
        var sim = new ModbusSlaveSimulator();
        sim.SetHoldingRegister(0, 0x1122);
        var opts = new ModbusSlaveOptions
        {
            Transport = ModbusTransportMode.Rtu,
            SlaveId = 1,
            WrapWithDtu = true,
            DtuPrefix = "AA 55",
            DtuPrefixHex = true,
            DtuSuffix = "0D 0A",
            DtuSuffixHex = true
        };

        var reqOpts = new ModbusRequestOptions
        {
            Transport = ModbusTransportMode.Rtu,
            SlaveId = 1,
            FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
            StartAddress = 0,
            Quantity = 1,
            WrapWithDtu = true,
            DtuPrefix = "AA 55",
            DtuPrefixHex = true,
            DtuSuffix = "0D 0A",
            DtuSuffixHex = true
        };
        var frame1 = ModbusFrameCodec.BuildRequest(reqOpts).Bytes;
        var frame2 = ModbusFrameCodec.BuildRequest(reqOpts with
        {
            FunctionCode = ModbusFunctionCode.WriteSingleRegister,
            WriteValuesText = "99"
        }).Bytes;

        var combined = new byte[frame1.Length + frame2.Length];
        frame1.CopyTo(combined, 0);
        frame2.CopyTo(combined, frame1.Length);

        var matched = new List<ModbusSlaveProcessResult>();
        // Feed fragmented slices of sizes 3, 5, 7, remaining
        int pos = 0;
        foreach (int slice in new[] { 3, 5, 7, combined.Length })
        {
            int take = Math.Min(slice, combined.Length - pos);
            if (take <= 0) break;
            matched.AddRange(sim.ProcessIncomingChunk(combined.AsSpan(pos, take), opts));
            pos += take;
        }

        Assert.Equal(2, matched.Count);
        Assert.Equal((byte)0x03, matched[0].FunctionCode);
        Assert.Equal((byte)0x06, matched[1].FunctionCode);
        Assert.Equal((ushort)99, sim.GetHoldingRegister(0));
        // Verify DTU prefix/suffix present on slave response
        Assert.Equal(new byte[] { 0xAA, 0x55 }, matched[0].ResponseBytes[..2]);
        Assert.Equal(new byte[] { 0x0D, 0x0A }, matched[0].ResponseBytes[^2..]);
    }
}
