using System.Text;
using EmbedDesk.Core.Diagnostics;
using EmbedDesk.Core.Models;
using Xunit;

namespace EmbedDesk.Core.Tests;

public sealed class BluetoothProtocolTests
{
    [Fact]
    public void BluetoothAddressFormatter_FormatsAndParsesAllSeparators()
    {
        const ulong mac = 0xD885ACDE9F80UL;
        Assert.Equal("D8:85:AC:DE:9F:80", BluetoothAddressFormatter.Format(mac));

        Assert.True(BluetoothAddressFormatter.TryParse("d8:85:ac:de:9f:80", out var a));
        Assert.True(BluetoothAddressFormatter.TryParse("D8-85-AC-DE-9F-80", out var b));
        Assert.True(BluetoothAddressFormatter.TryParse("D885.ACDE.9F80", out var c));
        Assert.Equal(mac, a);
        Assert.Equal(mac, b);
        Assert.Equal(mac, c);

        Assert.False(BluetoothAddressFormatter.TryParse("D8:85:ZZ", out _));
        Assert.False(BluetoothAddressFormatter.TryParse("D8:85:AC:DE:9F", out _));
    }

    [Fact]
    public void BluetoothUuidCatalog_ResolvesShortAndCustomUuids()
    {
        Assert.True(BluetoothUuidCatalog.TryParseUuid("0x180F", out var battery));
        Assert.True(BluetoothUuidCatalog.TryParseUuid("FFE1", out var ffe1));
        Assert.Equal("0x180F", BluetoothUuidCatalog.FormatShortOrFull(battery));
        Assert.Contains("Battery", BluetoothUuidCatalog.DescribeService(battery), StringComparison.Ordinal);
        Assert.Contains("FFE1", BluetoothUuidCatalog.DescribeCharacteristic(ffe1), StringComparison.Ordinal);

        Assert.True(BluetoothUuidCatalog.TryParseUuid("6E400001-B5A3-F393-E0A9-E50E24DCCA9E", out var nus));
        Assert.False(BluetoothUuidCatalog.TryExtractShortUuid(nus, out _));
        Assert.Contains("Nordic UART", BluetoothUuidCatalog.DescribeService(nus), StringComparison.Ordinal);

        Assert.Contains("Espressif", BluetoothUuidCatalog.DescribeCompany(0x02E5), StringComparison.Ordinal);
        Assert.Equal("Read / WNR / Notify", BluetoothUuidCatalog.FormatProperties(
            BleGattProperties.Read | BleGattProperties.WriteWithoutResponse | BleGattProperties.Notify));
    }

    [Fact]
    public void BleAdStructureParser_DecodesFlagsNameUuidsAndManufacturerData()
    {
        var cfg = new BlePeripheralConfig
        {
            LocalName = "ESP32-Demo",
            ServiceUuid = BluetoothUuidCatalog.FromShortUuid(0xFFE0),
            ManufacturerCompanyId = 0x02E5,
            ManufacturerHex = "AA BB CC"
        };

        var raw = BleAdStructureParser.BuildAdvertisementPreviewBytes(cfg);
        var sections = BleAdStructureParser.ParseRawPayload(raw);

        Assert.Contains(sections, s => s.Type == 0x01 && s.Summary.Contains("LE General", StringComparison.Ordinal));
        Assert.Contains(sections, s => s.Type == 0x09 && s.Summary == "ESP32-Demo");
        Assert.Contains(sections, s => s.Type == 0x03 && s.Summary.Contains("0xFFE0", StringComparison.Ordinal));
        Assert.Contains(sections, s => s.Type == 0xFF && s.Summary.Contains("Espressif", StringComparison.Ordinal) && s.Summary.Contains("AA BB CC", StringComparison.Ordinal));
    }

    [Fact]
    public void BleMtuStreamFramer_ChunksRespectMtuMinusThreeHeader()
    {
        Assert.Equal(20, BleMtuStreamFramer.ComputeMaxWritePayload(23));
        Assert.Equal(244, BleMtuStreamFramer.ComputeMaxWritePayload(247));
        Assert.Equal(512, BleMtuStreamFramer.ComputeMaxWritePayload(600));

        var data = Encoding.ASCII.GetBytes(new string('A', 55));
        var chunkMax = BleMtuStreamFramer.ComputeMaxWritePayload(23); // 20 bytes
        var chunks = BleMtuStreamFramer.ChunkForMtu(data, chunkMax).ToArray();

        Assert.Equal(3, chunks.Length);
        Assert.Equal(20, chunks[0].Length);
        Assert.Equal(20, chunks[1].Length);
        Assert.Equal(15, chunks[2].Length);
    }

    [Fact]
    public void BleUartPresetCatalog_ProvidesStandardPresets()
    {
        var nus = BleUartPresetCatalog.FindById("nus");
        var ffe0 = BleUartPresetCatalog.FindById("ffe0");
        Assert.NotNull(nus);
        Assert.NotNull(ffe0);
        Assert.Equal(BluetoothUuidCatalog.NordicUartServiceUuid, nus.ServiceUuid);
        Assert.Equal(BluetoothUuidCatalog.FromShortUuid(0xFFE0), ffe0.ServiceUuid);
    }
}
