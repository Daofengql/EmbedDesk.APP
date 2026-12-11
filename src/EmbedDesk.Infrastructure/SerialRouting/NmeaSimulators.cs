using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace EmbedDesk.Infrastructure.SerialRouting;

/// <summary>
/// Pure .NET NMEA 0183 sentence generator with geodesic motion, Gaussian position jitter,
/// full fix quality fields, and standard XOR checksum calculation.
/// </summary>
public sealed class Nmea0183Generator
{
    private const double EarthRadiusMeters = 6_371_000.0;
    private const double KnotsToMetersPerSecond = 0.514444;
    private readonly Nmea0183Config _config;
    private readonly Random _rng;
    private double _latDeg;
    private double _lonDeg;
    private double _headingDeg;
    private double _elapsedSec;

    public Nmea0183Generator(Nmea0183Config config, int? seed = null)
    {
        _config = config ?? new Nmea0183Config();
        _rng = seed is { } s ? new Random(s) : new Random();
        _latDeg = Math.Clamp(_config.StartLatitude, -89.9999, 89.9999);
        _lonDeg = NormalizeLongitude(_config.StartLongitude);
        _headingDeg = NormalizeHeading(_config.TrueHeadingDeg);
    }

    public string NextBatch(DateTimeOffset utcNow, double deltaSeconds)
    {
        AdvanceMotion(Math.Max(0, deltaSeconds));
        var (lat, lon) = ApplyNoise(_latDeg, _lonDeg, _config.PositionNoiseMeters);
        var talker = NormalizeTalker(_config.TalkerId);
        var valid = _config.FixQuality != NmeaFixQuality.None;
        var statusChar = valid ? 'A' : 'V';
        var sats = Math.Clamp(_config.Satellites, 0, 24);
        var speedKnots = Math.Max(0, _config.SpeedKnots);
        var speedKmh = speedKnots * 1.852;
        var timeStr = utcNow.ToString("HHmmss.ff", CultureInfo.InvariantCulture);
        var dateStr = utcNow.ToString("ddMMyy", CultureInfo.InvariantCulture);
        var (latStr, latHem) = FormatLatitude(lat);
        var (lonStr, lonHem) = FormatLongitude(lon);
        var magVar = _config.MagneticVariationDeg;
        var magVarStr = magVar is { } mv ? Math.Abs(mv).ToString("0.0", CultureInfo.InvariantCulture) : string.Empty;
        var magDirStr = magVar is { } mv2 ? (mv2 >= 0 ? "E" : "W") : string.Empty;

        var sb = new StringBuilder(512);
        if (_config.EnableRmc)
        {
            AppendSentence(sb,
                $"{talker}RMC,{timeStr},{statusChar},{latStr},{latHem},{lonStr},{lonHem},{speedKnots.ToString("0.0", CultureInfo.InvariantCulture)},{_headingDeg.ToString("0.0", CultureInfo.InvariantCulture)},{dateStr},{magVarStr},{magDirStr},A");
        }
        if (_config.EnableGga)
        {
            AppendSentence(sb,
                $"{talker}GGA,{timeStr},{latStr},{latHem},{lonStr},{lonHem},{(int)_config.FixQuality},{sats.ToString("00", CultureInfo.InvariantCulture)},{_config.Hdop.ToString("0.0", CultureInfo.InvariantCulture)},{_config.AltitudeMeters.ToString("0.0", CultureInfo.InvariantCulture)},M,0.0,M,,");
        }
        if (_config.EnableGll)
        {
            AppendSentence(sb,
                $"{talker}GLL,{latStr},{latHem},{lonStr},{lonHem},{timeStr},{statusChar},A");
        }
        if (_config.EnableGsa)
        {
            var fixMode = valid ? 3 : 1;
            var prnFields = Enumerable.Range(1, 12)
                .Select(i => i <= sats ? (i + 1).ToString("00", CultureInfo.InvariantCulture) : string.Empty);
            AppendSentence(sb,
                $"{talker}GSA,A,{fixMode},{string.Join(',', prnFields)},{_config.Pdop.ToString("0.0", CultureInfo.InvariantCulture)},{_config.Hdop.ToString("0.0", CultureInfo.InvariantCulture)},{_config.Vdop.ToString("0.0", CultureInfo.InvariantCulture)}");
        }
        if (_config.EnableGsv)
        {
            var visible = Math.Clamp(sats, 1, 12);
            var totalMsgs = (visible + 3) / 4;
            for (var msg = 0; msg < totalMsgs; msg++)
            {
                var parts = new List<string>
                {
                    totalMsgs.ToString(CultureInfo.InvariantCulture),
                    (msg + 1).ToString(CultureInfo.InvariantCulture),
                    visible.ToString("00", CultureInfo.InvariantCulture)
                };
                for (var k = 0; k < 4; k++)
                {
                    var idx = msg * 4 + k;
                    if (idx >= visible) break;
                    var prn = (idx + 2).ToString("00", CultureInfo.InvariantCulture);
                    var elev = (20 + (idx * 17) % 65).ToString("00", CultureInfo.InvariantCulture);
                    var azim = ((idx * 37) % 360).ToString("000", CultureInfo.InvariantCulture);
                    var snr = (32 + (idx * 3) % 15).ToString("00", CultureInfo.InvariantCulture);
                    parts.Add(prn); parts.Add(elev); parts.Add(azim); parts.Add(snr);
                }
                AppendSentence(sb, $"{talker}GSV,{string.Join(',', parts)}");
            }
        }
        if (_config.EnableVtg)
        {
            var magHeading = magVar is { } mv3 ? NormalizeHeading(_headingDeg - mv3).ToString("0.0", CultureInfo.InvariantCulture) : string.Empty;
            AppendSentence(sb,
                $"{talker}VTG,{_headingDeg.ToString("0.0", CultureInfo.InvariantCulture)},T,{magHeading},M,{speedKnots.ToString("0.0", CultureInfo.InvariantCulture)},N,{speedKmh.ToString("0.0", CultureInfo.InvariantCulture)},K,A");
        }
        if (_config.EnableZda)
        {
            AppendSentence(sb,
                $"{talker}ZDA,{timeStr},{utcNow.Day:00},{utcNow.Month:00},{utcNow.Year:0000},00,00");
        }
        if (_config.EnableHdt)
        {
            AppendSentence(sb,
                $"{talker}HDT,{_headingDeg.ToString("0.0", CultureInfo.InvariantCulture)},T");
        }

        if (sb.Length == 0)
        {
            AppendSentence(sb, $"{talker}RMC,{timeStr},{statusChar},{latStr},{latHem},{lonStr},{lonHem},0.0,0.0,{dateStr},,,A");
        }
        return sb.ToString();
    }

    public static string FormatSentence(string bodyWithoutDollarOrChecksum)
    {
        var checksum = ComputeChecksum(bodyWithoutDollarOrChecksum);
        return $"${bodyWithoutDollarOrChecksum}*{checksum:X2}\r\n";
    }

    public static byte ComputeChecksum(string body)
    {
        byte xor = 0;
        foreach (var ch in body) xor ^= (byte)ch;
        return xor;
    }

    private void AdvanceMotion(double dtSec)
    {
        if (dtSec <= 0 || _config.MotionMode == NmeaMotionMode.Static) return;
        _elapsedSec += dtSec;
        if (_config.MotionMode == NmeaMotionMode.Circle)
        {
            _headingDeg = NormalizeHeading(_config.TrueHeadingDeg + _elapsedSec * 6.0);
        }
        var distance = Math.Max(0, _config.SpeedKnots) * KnotsToMetersPerSecond * dtSec;
        if (distance <= 0) return;
        var radHeading = _headingDeg * Math.PI / 180.0;
        var dNorth = distance * Math.Cos(radHeading);
        var dEast = distance * Math.Sin(radHeading);
        var latRad = _latDeg * Math.PI / 180.0;
        _latDeg = Math.Clamp(_latDeg + (dNorth / EarthRadiusMeters) * (180.0 / Math.PI), -89.9999, 89.9999);
        var cosLat = Math.Max(0.01, Math.Cos(latRad));
        _lonDeg = NormalizeLongitude(_lonDeg + (dEast / (EarthRadiusMeters * cosLat)) * (180.0 / Math.PI));
    }

    private (double Lat, double Lon) ApplyNoise(double lat, double lon, double noiseMeters)
    {
        if (noiseMeters <= 0) return (lat, lon);
        // Box-Muller Gaussian offset
        var u1 = Math.Max(1e-9, _rng.NextDouble());
        var u2 = _rng.NextDouble();
        var r = Math.Sqrt(-2.0 * Math.Log(u1)) * noiseMeters;
        var theta = 2.0 * Math.PI * u2;
        var dNorth = r * Math.Cos(theta);
        var dEast = r * Math.Sin(theta);
        var cosLat = Math.Max(0.01, Math.Cos(lat * Math.PI / 180.0));
        return (
            Math.Clamp(lat + (dNorth / EarthRadiusMeters) * (180.0 / Math.PI), -89.9999, 89.9999),
            NormalizeLongitude(lon + (dEast / (EarthRadiusMeters * cosLat)) * (180.0 / Math.PI)));
    }

    private static void AppendSentence(StringBuilder sb, string body)
    {
        sb.Append('$').Append(body).Append('*').Append(ComputeChecksum(body).ToString("X2", CultureInfo.InvariantCulture)).Append("\r\n");
    }

    private static (string Value, char Hemisphere) FormatLatitude(double latDeg)
    {
        var hem = latDeg >= 0 ? 'N' : 'S';
        var abs = Math.Abs(latDeg);
        var deg = (int)Math.Floor(abs);
        var min = (abs - deg) * 60.0;
        return ($"{deg:00}{min.ToString("00.0000", CultureInfo.InvariantCulture)}", hem);
    }

    private static (string Value, char Hemisphere) FormatLongitude(double lonDeg)
    {
        var hem = lonDeg >= 0 ? 'E' : 'W';
        var abs = Math.Abs(lonDeg);
        var deg = (int)Math.Floor(abs);
        var min = (abs - deg) * 60.0;
        return ($"{deg:000}{min.ToString("00.0000", CultureInfo.InvariantCulture)}", hem);
    }

    private static string NormalizeTalker(string? talker)
    {
        if (string.IsNullOrWhiteSpace(talker)) return "GP";
        var letters = new string(talker.Trim().ToUpperInvariant().Where(char.IsAsciiLetter).ToArray());
        return letters.Length >= 2 ? letters[..2] : "GP";
    }

    private static double NormalizeHeading(double deg)
    {
        var h = deg % 360.0;
        return h < 0 ? h + 360.0 : h;
    }

    private static double NormalizeLongitude(double lon)
    {
        var l = ((lon + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        return l;
    }
}

/// <summary>
/// Pure .NET NMEA 2000 PGN simulator outputting standard serial gateway framing
/// (Actisense NGT-1 ASCII or SeaSmart $PCDIN) for marine/CAN-over-serial testing.
/// </summary>
public sealed class Nmea2000Generator
{
    private const double EarthRadiusMeters = 6_371_000.0;
    private readonly Nmea2000Config _config;
    private double _latDeg;
    private double _lonDeg;
    private byte _sid;

    public Nmea2000Generator(Nmea2000Config config)
    {
        _config = config ?? new Nmea2000Config();
        _latDeg = Math.Clamp(_config.StartLatitude, -89.9999, 89.9999);
        _lonDeg = _config.StartLongitude;
    }

    public string NextBatch(DateTimeOffset utcNow, double deltaSeconds)
    {
        if (deltaSeconds > 0 && _config.SpeedKnots > 0)
        {
            var dist = _config.SpeedKnots * 0.514444 * deltaSeconds;
            var rad = _config.HeadingDeg * Math.PI / 180.0;
            _latDeg = Math.Clamp(_latDeg + (dist * Math.Cos(rad) / EarthRadiusMeters) * (180.0 / Math.PI), -89.9999, 89.9999);
            var cosLat = Math.Max(0.01, Math.Cos(_latDeg * Math.PI / 180.0));
            _lonDeg += (dist * Math.Sin(rad) / (EarthRadiusMeters * cosLat)) * (180.0 / Math.PI);
        }

        _sid++;
        var sb = new StringBuilder(384);

        if (_config.EnablePosition)
        {
            // PGN 129025: Position, Rapid Update (Lat 1e-7 deg, Lon 1e-7 deg)
            var data = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0, 4), (int)Math.Round(_latDeg * 1e7));
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4, 4), (int)Math.Round(_lonDeg * 1e7));
            AppendFrame(sb, utcNow, 129025, 2, data);
        }
        if (_config.EnableCogSog)
        {
            // PGN 129026: COG & SOG, Rapid Update
            var data = new byte[8];
            data[0] = _sid;
            data[1] = 0xFC; // True COG ref
            var cogRad = (_config.HeadingDeg * Math.PI / 180.0);
            var sogMs = Math.Max(0, _config.SpeedKnots * 0.514444);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2, 2), (ushort)Math.Clamp(Math.Round(cogRad * 10000.0), 0, 65534));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), (ushort)Math.Clamp(Math.Round(sogMs * 100.0), 0, 65534));
            data[6] = 0xFF; data[7] = 0xFF;
            AppendFrame(sb, utcNow, 129026, 2, data);
        }
        if (_config.EnableHeading)
        {
            // PGN 127250: Vessel Heading
            var data = new byte[8];
            data[0] = _sid;
            var hdgRad = _config.HeadingDeg * Math.PI / 180.0;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1, 2), (ushort)Math.Clamp(Math.Round(hdgRad * 10000.0), 0, 65534));
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(3, 2), 0x7FFF);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(5, 2), 0x7FFF);
            data[7] = 0xFC; // True
            AppendFrame(sb, utcNow, 127250, 2, data);
        }
        if (_config.EnableDepth)
        {
            // PGN 128267: Water Depth
            var data = new byte[8];
            data[0] = _sid;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1, 4), (uint)Math.Clamp(Math.Round(Math.Max(0, _config.WaterDepthMeters) * 100.0), 0, uint.MaxValue - 1));
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(5, 2), 0);
            data[7] = 0xFF;
            AppendFrame(sb, utcNow, 128267, 3, data);
        }
        if (_config.EnableWind)
        {
            // PGN 130306: Wind Data
            var data = new byte[8];
            data[0] = _sid;
            var windMs = Math.Max(0, _config.WindSpeedKnots * 0.514444);
            var windRad = _config.WindAngleDeg * Math.PI / 180.0;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(1, 2), (ushort)Math.Clamp(Math.Round(windMs * 100.0), 0, 65534));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(3, 2), (ushort)Math.Clamp(Math.Round(windRad * 10000.0), 0, 65534));
            data[5] = 0x02; // Apparent wind
            data[6] = 0xFF; data[7] = 0xFF;
            AppendFrame(sb, utcNow, 130306, 2, data);
        }

        return sb.ToString();
    }

    private void AppendFrame(StringBuilder sb, DateTimeOffset utcNow, uint pgn, byte priority, byte[] data)
    {
        if (_config.Format == Nmea2000WireFormat.SeaSmartPcdin)
        {
            var tsMs = (uint)(utcNow.ToUnixTimeMilliseconds() & 0xFFFFFFFF);
            var hexData = Convert.ToHexString(data);
            var body = $"PCDIN,{pgn:X6},{tsMs:X8},{_config.SourceAddress:X2},{hexData}";
            sb.Append(Nmea0183Generator.FormatSentence(body));
        }
        else
        {
            // Actisense ASCII: HH:MM:SS.mmm R PGN SRC DST D0 D1 D2 D3 D4 D5 D6 D7
            var time = utcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var canId = ((uint)priority << 26) | (pgn << 8) | _config.SourceAddress;
            sb.Append(time).Append(" R ").Append(canId.ToString("X8", CultureInfo.InvariantCulture));
            for (var i = 0; i < data.Length; i++)
                sb.Append(' ').Append(data[i].ToString("X2", CultureInfo.InvariantCulture));
            sb.Append("\r\n");
        }
    }
}
