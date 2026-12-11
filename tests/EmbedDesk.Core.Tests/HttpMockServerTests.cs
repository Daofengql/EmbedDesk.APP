using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EmbedDesk.Infrastructure.Networking;
using Xunit;

namespace EmbedDesk.Core.Tests;

public sealed class HttpMockServerTests
{
    [Fact]
    public async Task FallbackTemplateRendersPlaceholdersAndRecordsWire()
    {
        await using var server = new HttpMockServer();
        await server.StartAsync(new HttpMockServerOptions
        {
            ListenAddress = "127.0.0.1",
            Port = 0,
            Fallback = new HttpMockFallbackConfig
            {
                StatusCode = 202,
                ResponseBody = "{\"method\":\"{{method}}\",\"path\":\"{{path}}\",\"tag\":\"{{query.tag}}\",\"body\":\"{{body}}\"}"
            }
        });

        var port = server.SnapshotStatus().BoundPort;
        using var client = new HttpClient();
        var response = await client.PostAsync(
            $"http://127.0.0.1:{port}/telemetry/node1?tag=v2",
            new StringContent("sensor=42", Encoding.UTF8, "text/plain"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("POST", json.GetProperty("method").GetString());
        Assert.Equal("/telemetry/node1", json.GetProperty("path").GetString());
        Assert.Equal("v2", json.GetProperty("tag").GetString());
        Assert.Equal("sensor=42", json.GetProperty("body").GetString());

        var record = Assert.Single(server.SnapshotRequests());
        Assert.Equal("默认兜底", record.MatchedRuleName);
        Assert.Equal("sensor=42", Encoding.UTF8.GetString(record.BodyBytes));
        Assert.Contains("POST /telemetry/node1?tag=v2 HTTP/1.1", Encoding.ASCII.GetString(record.RawWireBytes), StringComparison.Ordinal);
        Assert.Contains("curl -X POST", HttpMockServer.BuildCurlCommand(record), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RoutesMatchParametersFiltersAndEchoMode()
    {
        await using var server = new HttpMockServer();
        await server.StartAsync(new HttpMockServerOptions
        {
            ListenAddress = "127.0.0.1",
            Port = 0,
            Rules =
            [
                new HttpMockRouteRule
                {
                    Name = "Filtered Device Route",
                    Method = "GET",
                    PathPattern = "/devices/{devId}/config",
                    QueryFilter = "env=prod",
                    HeaderFilter = "X-Token: secret-1",
                    Mode = HttpMockResponseMode.Template,
                    StatusCode = 200,
                    ResponseBody = "{\"id\":\"{{param.devId}}\",\"token\":\"{{header.X-Token}}\"}"
                },
                new HttpMockRouteRule
                {
                    Name = "Device Echo Fallback",
                    Method = "ANY",
                    PathPattern = "/devices/*",
                    Mode = HttpMockResponseMode.Echo,
                    StatusCode = 200
                }
            ]
        });

        var port = server.SnapshotStatus().BoundPort;
        using var client = new HttpClient();

        using var matchingReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/devices/esp32-a/config?env=prod");
        matchingReq.Headers.Add("X-Token", "secret-1");
        var matchedResp = await client.SendAsync(matchingReq);
        Assert.Equal(HttpStatusCode.OK, matchedResp.StatusCode);
        var matchedJson = JsonDocument.Parse(await matchedResp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("esp32-a", matchedJson.GetProperty("id").GetString());
        Assert.Equal("secret-1", matchedJson.GetProperty("token").GetString());

        // Missing header falls through to /devices/* Echo rule
        var echoResp = await client.PostAsync(
            $"http://127.0.0.1:{port}/devices/esp32-a/log?k=1",
            new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, echoResp.StatusCode);
        var echoJson = JsonDocument.Parse(await echoResp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Device Echo Fallback", echoJson.GetProperty("matchedRule").GetString());
        Assert.Equal("{\"ok\":true}", echoJson.GetProperty("body").GetString());
    }

    [Fact]
    public async Task ChunkedRequestAndMultipartAttachmentsAreDecoded()
    {
        await using var server = new HttpMockServer();
        await server.StartAsync(new HttpMockServerOptions
        {
            ListenAddress = "127.0.0.1",
            Port = 0,
            Fallback = new HttpMockFallbackConfig { EchoRequest = true, StatusCode = 200 }
        });
        var port = server.SnapshotStatus().BoundPort;

        // 1. Raw chunked request
        using (var tcp = new TcpClient("127.0.0.1", port))
        await using (var stream = tcp.GetStream())
        {
            var rawChunked =
                "POST /chunked HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                "Transfer-Encoding: chunked\r\n" +
                "Connection: close\r\n\r\n" +
                "5\r\nhello\r\n" +
                "6;ext=1\r\n world\r\n" +
                "0\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(rawChunked));
            var buf = new byte[4096];
            var sb = new StringBuilder();
            while (true)
            {
                var n = await stream.ReadAsync(buf);
                if (n <= 0) break;
                sb.Append(Encoding.UTF8.GetString(buf, 0, n));
            }
            Assert.Contains("hello world", sb.ToString(), StringComparison.Ordinal);
        }

        // 2. Multipart form-data upload
        using (var client = new HttpClient())
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new StringContent("esp-cam-1"), "device");
            var imageBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x11, 0x22 };
            var fileContent = new ByteArrayContent(imageBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(fileContent, "snapshot", "frame.jpg");

            var resp = await client.PostAsync($"http://127.0.0.1:{port}/upload", form);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            var latest = server.SnapshotRequests().First();
            Assert.Equal(2, latest.MultipartParts.Count);
            Assert.Equal("device", latest.MultipartParts[0].Name);
            Assert.Equal("frame.jpg", latest.MultipartParts[1].FileName);
            Assert.Equal(imageBytes, latest.MultipartParts[1].Data);
        }
    }

    [Fact]
    public async Task FileAndDirectoryRuleSupportsRangeOtaAndBlocksTraversal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "EmbedDesk-HttpMock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var firmwareBytes = Encoding.ASCII.GetBytes("0123456789ABCDEFGH");
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "fw.bin"), firmwareBytes);

            await using var server = new HttpMockServer();
            await server.StartAsync(new HttpMockServerOptions
            {
                ListenAddress = "127.0.0.1",
                Port = 0,
                Rules =
                [
                    new HttpMockRouteRule
                    {
                        Name = "OTA Dir",
                        Method = "GET",
                        PathPattern = "/ota/*",
                        Mode = HttpMockResponseMode.FileOrDirectory,
                        FileOrDirectoryPath = tempDir
                    }
                ]
            });

            var port = server.SnapshotStatus().BoundPort;
            using var client = new HttpClient();

            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/ota/fw.bin");
            rangeReq.Headers.Range = new RangeHeaderValue(4, 9);
            var rangeResp = await client.SendAsync(rangeReq);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            Assert.Equal("bytes 4-9/18", rangeResp.Content.Headers.ContentRange?.ToString());
            Assert.Equal("456789", await rangeResp.Content.ReadAsStringAsync());

            using var headReq = new HttpRequestMessage(HttpMethod.Head, $"http://127.0.0.1:{port}/ota/fw.bin");
            var headResp = await client.SendAsync(headReq);
            Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
            Assert.Equal(18, headResp.Content.Headers.ContentLength);
            Assert.Empty(await headResp.Content.ReadAsByteArrayAsync());

            // Traversal blocked safely with 404
            using var tcp = new TcpClient("127.0.0.1", port);
            await using var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /ota/../../win.ini HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n"));
            var respBuf = new byte[2048];
            var n = await stream.ReadAsync(respBuf);
            var respText = Encoding.ASCII.GetString(respBuf, 0, n);
            Assert.StartsWith("HTTP/1.1 404", respText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task FaultInjectionManualInterceptAndMalformedWireAreCaptured()
    {
        await using var server = new HttpMockServer();
        await server.StartAsync(new HttpMockServerOptions
        {
            ListenAddress = "127.0.0.1",
            Port = 0,
            ManualInterceptTimeoutMs = 5000,
            Rules =
            [
                new HttpMockRouteRule
                {
                    Name = "Drop TCP",
                    Method = "GET",
                    PathPattern = "/fault/drop",
                    Mode = HttpMockResponseMode.Fault,
                    FaultAction = HttpMockFaultAction.CloseConnectionImmediately
                },
                new HttpMockRouteRule
                {
                    Name = "Manual Gate",
                    Method = "POST",
                    PathPattern = "/manual",
                    Mode = HttpMockResponseMode.ManualIntercept,
                    StatusCode = 200,
                    ResponseBody = "{\"timeout\":true}"
                }
            ]
        });
        var port = server.SnapshotStatus().BoundPort;

        // 1. Immediate TCP drop
        using var client = new HttpClient();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.GetStringAsync($"http://127.0.0.1:{port}/fault/drop"));

        // 2. Malformed raw wire still captured & returns 400
        using (var tcp = new TcpClient("127.0.0.1", port))
        await using (var stream = tcp.GetStream())
        {
            await stream.WriteAsync("GARBAGE_LINE_WITHOUT_HTTP\r\nBrokenHeader\r\n\r\n"u8.ToArray());
            var buf = new byte[2048];
            var read = await stream.ReadAsync(buf);
            Assert.StartsWith("HTTP/1.1 400", Encoding.ASCII.GetString(buf, 0, read), StringComparison.Ordinal);
        }
        var malformed = server.SnapshotRequests().First();
        Assert.True(malformed.IsMalformed);
        Assert.Contains("GARBAGE_LINE_WITHOUT_HTTP", Encoding.ASCII.GetString(malformed.RawWireBytes), StringComparison.Ordinal);

        // 3. Manual intercept + explicit reply
        var interceptedTask = client.PostAsync($"http://127.0.0.1:{port}/manual", new StringContent("wait", Encoding.UTF8, "text/plain"));
        HttpMockRequestRecord? pending = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            pending = server.SnapshotRequests().FirstOrDefault(r => r.IsPendingManualReply);
            if (pending is not null) break;
            await Task.Delay(15);
        }
        Assert.NotNull(pending);
        Assert.True(server.SubmitManualReply(pending!.RequestId, new HttpMockManualReply(201, "application/json; charset=utf-8", string.Empty, "{\"approved\":\"yes\"}")));
        var manualResp = await interceptedTask;
        Assert.Equal(HttpStatusCode.Created, manualResp.StatusCode);
        Assert.Equal("{\"approved\":\"yes\"}", await manualResp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task HttpsAutoSelfSignedAndRuleJsonRoundTripWork()
    {
        await using var server = new HttpMockServer();
        var rule = new HttpMockRouteRule
        {
            Name = "Secure Ping",
            Method = "GET",
            PathPattern = "/secure/ping",
            StatusCode = 200,
            ResponseBody = "pong"
        };
        var exported = HttpMockServer.ExportRulesJson([rule]);
        var imported = HttpMockServer.ImportRulesJson(exported);
        Assert.Single(imported);
        Assert.Equal("Secure Ping", imported[0].Name);

        await server.StartAsync(new HttpMockServerOptions
        {
            ListenAddress = "127.0.0.1",
            Port = 0,
            UseHttps = true,
            CertificateMode = HttpMockCertificateMode.AutoSelfSigned,
            Rules = imported
        });

        var status = server.SnapshotStatus();
        Assert.True(status.IsListening);
        Assert.Equal("https", status.Scheme);
        Assert.Contains("RSA2048", status.CertificateSummary, StringComparison.Ordinal);

        using var handler = new SocketsHttpHandler
        {
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }
        };
        using var client = new HttpClient(handler);
        var body = await client.GetStringAsync($"https://127.0.0.1:{status.BoundPort}/secure/ping");
        Assert.Equal("pong", body);
        var record = Assert.Single(server.SnapshotRequests());
        Assert.Contains("curl -k -X GET", HttpMockServer.BuildCurlCommand(record), StringComparison.Ordinal);
    }
}
