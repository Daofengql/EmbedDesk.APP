using System.Net;
using System.Security.Cryptography;
using System.Text;
using EmbedDesk.Infrastructure.Diagnostics;
using Xunit;

namespace EmbedDesk.Core.Tests;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores")]
public sealed class PrerequisiteInstallerTests
{
    [Fact]
    public void ParseUsbIpLatestReleaseJson_SelectsSignedX64AssetAndSha256Digest()
    {
        const string json = """
        {
          "tag_name": "v.0.9.8.1",
          "assets": [
            {
              "name": "usbip-win2-arm64.exe",
              "size": 1234,
              "browser_download_url": "https://github.com/vadimgrn/usbip-win2/releases/download/v.0.9.8.1/usbip-win2-arm64.exe"
            },
            {
              "name": "USBip-0.9.8.1-x64.exe",
              "size": 26083632,
              "digest": "sha256:0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
              "browser_download_url": "https://github.com/vadimgrn/usbip-win2/releases/download/v.0.9.8.1/USBip-0.9.8.1-x64.exe"
            }
          ]
        }
        """;

        var asset = PrerequisiteInstallerService.ParseUsbIpLatestReleaseJson(json);

        Assert.Equal("v.0.9.8.1", asset.TagName);
        Assert.Equal("0.9.8.1", asset.Version);
        Assert.Equal("USBip-0.9.8.1-x64.exe", asset.FileName);
        Assert.Equal(26083632L, asset.ExpectedSize);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", asset.ExpectedSha256);
        Assert.Equal("https://github.com/vadimgrn/usbip-win2/releases/download/v.0.9.8.1/USBip-0.9.8.1-x64.exe", asset.DownloadUrl.ToString());
    }

    [Fact]
    public void ParseUsbIpLatestReleaseJson_RejectsUntrustedDownloadHost()
    {
        const string json = """
        {
          "tag_name": "v.0.9.8.1",
          "assets": [
            {
              "name": "USBip-0.9.8.1-x64.exe",
              "size": 26083632,
              "browser_download_url": "https://evil.example.com/USBip-0.9.8.1-x64.exe"
            }
          ]
        }
        """;

        Assert.Throws<InvalidDataException>(() => PrerequisiteInstallerService.ParseUsbIpLatestReleaseJson(json));
    }

    [Fact]
    public void BuildUsbIpAssetFromReleaseRedirect_ExtractsTagAndInstallerUrl()
    {
        var asset = PrerequisiteInstallerService.BuildUsbIpAssetFromReleaseRedirect(
            new Uri("https://github.com/vadimgrn/usbip-win2/releases/tag/v.0.9.8.1"));

        Assert.Equal("v.0.9.8.1", asset.TagName);
        Assert.Equal("0.9.8.1", asset.Version);
        Assert.Equal("USBip-0.9.8.1-x64.exe", asset.FileName);
        Assert.Equal("https://github.com/vadimgrn/usbip-win2/releases/download/v.0.9.8.1/USBip-0.9.8.1-x64.exe", asset.DownloadUrl.ToString());
    }

    [Theory]
    [InlineData(PrerequisiteKind.DotNetDesktop8, 0, true, false)]
    [InlineData(PrerequisiteKind.DotNetDesktop8, 3010, true, true)]
    [InlineData(PrerequisiteKind.DotNetDesktop8, 1638, true, false)]
    [InlineData(PrerequisiteKind.DotNetDesktop8, 1602, false, false)]
    [InlineData(PrerequisiteKind.WebView2Runtime, 0, true, false)]
    [InlineData(PrerequisiteKind.WebView2Runtime, -2147219416, true, false)]
    [InlineData(PrerequisiteKind.WebView2Runtime, -2147219187, true, false)]
    [InlineData(PrerequisiteKind.WebView2Runtime, -2147219440, false, false)]
    [InlineData(PrerequisiteKind.UsbIpWin2Driver, 0, true, false)]
    [InlineData(PrerequisiteKind.UsbIpWin2Driver, 3010, true, true)]
    [InlineData(PrerequisiteKind.UsbIpWin2Driver, 2, false, false)]
    public void EvaluateExitCode_MapsStandardInstallerReturnCodes(
        PrerequisiteKind kind,
        int exitCode,
        bool expectedOk,
        bool expectedRestart)
    {
        var (ok, restart, _) = PrerequisiteInstallerService.EvaluateExitCode(kind, exitCode);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedRestart, restart);
    }

    [Fact]
    public async Task InstallAsync_DownloadsVerifiesAndRunsInstallerWithProgress()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"ed-prereq-test-{Guid.NewGuid():N}");
        var payload = Encoding.UTF8.GetBytes("fake-signed-installer-payload-binary-content");
        using var server = new LoopbackPayloadServer(payload);

        var installedAfterRun = false;
        var runner = new FakeRunner(_ =>
        {
            installedAfterRun = true;
            return Task.FromResult(0);
        });
        var verifier = new FakeVerifier(new AuthenticodeVerifyResult(true, "CN=Cloudyne Systems (Scheibling Consulting AB)", null, 0));

        var service = new PrerequisiteInstallerService(
            () => new HttpClient(),
            runner,
            verifier,
            cacheDir,
            kind => new PrerequisiteStatus(kind, installedAfterRun, installedAfterRun ? "已就绪" : null, installedAfterRun ? "已就绪" : "未安装"));

        var progressReports = new List<PrerequisiteProgress>();
        var progress = new SyncProgress<PrerequisiteProgress>(p => progressReports.Add(p));

        try
        {
            var result = await service.InstallAsync(
                PrerequisiteKind.UsbIpWin2Driver,
                progress,
                server.PayloadUri,
                CancellationToken.None);

            Assert.True(result.Succeeded, result.Message + " | " + result.ErrorDetail);
            Assert.False(result.NeedsRestart);
            Assert.NotNull(runner.LastFilePath);
            Assert.Contains("/VERYSILENT", runner.LastArguments, StringComparison.Ordinal);
            Assert.Contains(progressReports, p => p.Stage == PrerequisiteInstallStage.Downloading && p.BytesPerSecond is > 0);
            Assert.Contains(progressReports, p => p.Stage == PrerequisiteInstallStage.Verifying);
            Assert.Contains(progressReports, p => p.Stage == PrerequisiteInstallStage.Installing);
        }
        finally
        {
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task InstallAsync_RejectsMicrosoftInstallerSignedByWrongPublisher()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"ed-prereq-sig-{Guid.NewGuid():N}");
        var payload = Encoding.UTF8.GetBytes("fake-webview2-payload");
        using var server = new LoopbackPayloadServer(payload);

        var runnerCalled = false;
        var runner = new FakeRunner(_ =>
        {
            runnerCalled = true;
            return Task.FromResult(0);
        });
        var verifier = new FakeVerifier(new AuthenticodeVerifyResult(true, "CN=Not Microsoft", null, 0));

        var service = new PrerequisiteInstallerService(
            () => new HttpClient(),
            runner,
            verifier,
            cacheDir,
            kind => new PrerequisiteStatus(kind, false, null, "未安装"));

        try
        {
            var result = await service.InstallAsync(
                PrerequisiteKind.WebView2Runtime,
                null,
                server.PayloadUri,
                CancellationToken.None);

            Assert.False(result.Succeeded);
            Assert.False(runnerCalled);
            Assert.Contains("数字签名", result.Message, StringComparison.Ordinal);
        }
        finally
        {
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task InstallAsync_SurfacesInstallerLogTailWhenSetupFails()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"ed-prereq-fail-{Guid.NewGuid():N}");
        var payload = Encoding.UTF8.GetBytes("fake-inno-installer");
        using var server = new LoopbackPayloadServer(payload);

        var runner = new FakeRunner(args =>
        {
            // Write mock Inno Setup log into the /LOG="..." target
            var marker = "/LOG=\"";
            var start = args.IndexOf(marker, StringComparison.Ordinal);
            if (start >= 0)
            {
                var logStart = start + marker.Length;
                var end = args.IndexOf('"', logStart);
                if (end > logStart)
                {
                    var logPath = args[logStart..end];
                    Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                    File.WriteAllText(logPath, "Line 1\nLine 2\nDriver install error code 5");
                }
            }
            return Task.FromResult(5);
        });
        var verifier = new FakeVerifier(new AuthenticodeVerifyResult(true, "CN=Cloudyne Systems", null, 0));

        var service = new PrerequisiteInstallerService(
            () => new HttpClient(),
            runner,
            verifier,
            cacheDir,
            kind => new PrerequisiteStatus(kind, false, null, "未安装"));

        try
        {
            var result = await service.InstallAsync(
                PrerequisiteKind.UsbIpWin2Driver,
                null,
                server.PayloadUri,
                CancellationToken.None);

            Assert.False(result.Succeeded);
            Assert.NotNull(result.ErrorDetail);
            Assert.Contains("Driver install error code 5", result.ErrorDetail, StringComparison.Ordinal);
        }
        finally
        {
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task InstallAsync_ResolvesUsbIpRedirectFallbackWhenApiRateLimited()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"ed-prereq-api-{Guid.NewGuid():N}");
        using var server = new LoopbackApiFallbackServer();

        var service = new PrerequisiteInstallerService(
            () => new HttpClient(),
            new FakeRunner(_ => Task.FromResult(0)),
            new FakeVerifier(new AuthenticodeVerifyResult(true, "CN=SignPath", null, 0)),
            cacheDir,
            kind => new PrerequisiteStatus(kind, false, null, "未安装"));

        try
        {
            var asset = await service.ResolveUsbIpLatestReleaseAsync(
                CancellationToken.None,
                apiUrlOverride: server.ApiUrl,
                webLatestUrlOverride: server.WebLatestUrl);

            Assert.Equal("v.0.9.9.0", asset.TagName);
            Assert.Equal("USBip-0.9.9.0-x64.exe", asset.FileName);
            Assert.Equal("https://github.com/vadimgrn/usbip-win2/releases/download/v.0.9.9.0/USBip-0.9.9.0-x64.exe", asset.DownloadUrl.ToString());
        }
        finally
        {
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TryParseCdnManifestEntry_ResolvesRelativePathsAndRejectsUnsafeUrls()
    {
        var manifestUri = new Uri("https://oss-fz.silverdragon.cn/public/EmbedDesk/manifest.json");
        const string json = """
        {
          "schemaVersion": 1,
          "dotnet8": {
            "version": "8.0.34",
            "fileName": "windowsdesktop-runtime-8.0.34-win-x64.exe",
            "size": 58431296,
            "sha256": "37aa8a02acc1973ddd7e3de993a02007ccef26b48fa35b09d087fa8ab4602795",
            "url": "windowsdesktop-runtime-8.0.34-win-x64.exe"
          },
          "usbipWin2": {
            "version": "0.9.8.1",
            "url": "./USBip-0.9.8.1-x64.exe",
            "size": 26083632
          },
          "webview2": {
            "fileName": "MicrosoftEdgeWebView2RuntimeInstallerX64.exe",
            "status": "pending-upload"
          }
        }
        """;

        var dotnet = PrerequisiteInstallerService.TryParseCdnManifestEntry(json, manifestUri, PrerequisiteKind.DotNetDesktop8);
        Assert.NotNull(dotnet);
        Assert.Equal("https://oss-fz.silverdragon.cn/public/EmbedDesk/windowsdesktop-runtime-8.0.34-win-x64.exe", dotnet.DownloadUrl.ToString());
        Assert.Equal("37aa8a02acc1973ddd7e3de993a02007ccef26b48fa35b09d087fa8ab4602795", dotnet.ExpectedSha256);

        var usbip = PrerequisiteInstallerService.TryParseCdnManifestEntry(json, manifestUri, PrerequisiteKind.UsbIpWin2Driver);
        Assert.NotNull(usbip);
        Assert.Equal("https://oss-fz.silverdragon.cn/public/EmbedDesk/USBip-0.9.8.1-x64.exe", usbip.DownloadUrl.ToString());

        var wv2 = PrerequisiteInstallerService.TryParseCdnManifestEntry(json, manifestUri, PrerequisiteKind.WebView2Runtime);
        Assert.Null(wv2);

        const string badHostJson = """{ "usbipWin2": { "url": "//evil.example.com/USBip.exe" } }""";
        Assert.Throws<InvalidDataException>(() =>
            PrerequisiteInstallerService.TryParseCdnManifestEntry(badHostJson, manifestUri, PrerequisiteKind.UsbIpWin2Driver));
    }

    [Fact]
    public async Task InstallAsync_UsesCdnRelativeManifestBeforeOfficialOrigin()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"ed-prereq-cdn-{Guid.NewGuid():N}");
        var payload = Encoding.UTF8.GetBytes("signed-cdn-usbip-payload");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var server = new LoopbackCdnManifestServer("USBip-0.9.8.1-x64.exe", payload, sha);

        var installed = false;
        var runner = new FakeRunner(_ =>
        {
            installed = true;
            return Task.FromResult(0);
        });
        var verifier = new FakeVerifier(new AuthenticodeVerifyResult(true, "CN=Cloudyne Systems", null, 0));

        var service = new PrerequisiteInstallerService(
            () => new HttpClient(),
            runner,
            verifier,
            cacheDir,
            kind => new PrerequisiteStatus(kind, installed, installed ? "已就绪" : null, installed ? "已就绪" : "未安装"),
            mirrorManifestUrl: server.ManifestUrl);

        try
        {
            var result = await service.InstallAsync(PrerequisiteKind.UsbIpWin2Driver, null, CancellationToken.None);
            Assert.True(result.Succeeded, result.Message);
            Assert.True(server.ServedAsset);
            Assert.EndsWith("USBip-0.9.8.1-x64.exe", runner.LastFilePath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task InstallAsync_RejectsCorruptCdnHashAndFailsOverToOfficialSource()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"ed-prereq-failover-{Guid.NewGuid():N}");
        const string badCdnSha = "0000000000000000000000000000000000000000000000000000000000000000";
        var corruptBytes = Encoding.UTF8.GetBytes("corrupt-cdn-binary");
        var officialBytes = Encoding.UTF8.GetBytes("valid-official-dotnet8-binary");

        var requestedUris = new List<string>();
        var handler = new DelegateHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            requestedUris.Add(url);
            if (url == "https://cdn.example.invalid/EmbedDesk/manifest.json")
            {
                var json = $$"""
                {
                  "schemaVersion": 1,
                  "dotnet8": {
                    "version": "8.0.34",
                    "fileName": "windowsdesktop-runtime-8.0.34-win-x64.exe",
                    "size": {{corruptBytes.Length}},
                    "sha256": "{{badCdnSha}}",
                    "url": "windowsdesktop-runtime-8.0.34-win-x64.exe"
                  }
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            if (url == "https://cdn.example.invalid/EmbedDesk/windowsdesktop-runtime-8.0.34-win-x64.exe")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(corruptBytes)
                };
            }
            if (url == PrerequisiteInstallerService.DotNet8DownloadUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(officialBytes)
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var installed = false;
        var runner = new FakeRunner(_ =>
        {
            installed = true;
            return Task.FromResult(0);
        });
        var verifier = new FakeVerifier(new AuthenticodeVerifyResult(true, "CN=Microsoft Corporation", null, 0));

        var service = new PrerequisiteInstallerService(
            () => new HttpClient(handler, disposeHandler: false),
            runner,
            verifier,
            cacheDir,
            kind => new PrerequisiteStatus(kind, installed, installed ? "8.0.34" : null, installed ? ".NET 8.0.34" : "未安装"),
            mirrorManifestUrl: "https://cdn.example.invalid/EmbedDesk/manifest.json");

        try
        {
            var result = await service.InstallAsync(PrerequisiteKind.DotNetDesktop8, null, CancellationToken.None);
            Assert.True(result.Succeeded, result.Message);
            Assert.Contains("https://cdn.example.invalid/EmbedDesk/manifest.json", requestedUris);
            Assert.Contains("https://cdn.example.invalid/EmbedDesk/windowsdesktop-runtime-8.0.34-win-x64.exe", requestedUris);
            Assert.Contains(PrerequisiteInstallerService.DotNet8DownloadUrl, requestedUris);
            Assert.Equal(officialBytes, await File.ReadAllBytesAsync(runner.LastFilePath!));
        }
        finally
        {
            handler.Dispose();
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DefaultService_HasNoHardcodedPersonalMirrorUnlessConfigured()
    {
        var prev = Environment.GetEnvironmentVariable("EMBEDDESK_PREREQ_MANIFEST_URL");
        try
        {
            Environment.SetEnvironmentVariable("EMBEDDESK_PREREQ_MANIFEST_URL", null);
            var service = new PrerequisiteInstallerService();
            Assert.False(service.HasConfiguredMirror);
        }
        finally
        {
            Environment.SetEnvironmentVariable("EMBEDDESK_PREREQ_MANIFEST_URL", prev);
        }
    }

    [Fact]
    public async Task InstallFromLocalFileAsync_ValidatesSignatureAndDoesNotDeleteUserFileOnFailure()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"ed-prereq-local-{Guid.NewGuid():N}");
        var userDir = Path.Combine(Path.GetTempPath(), $"ed-prereq-user-{Guid.NewGuid():N}");
        Directory.CreateDirectory(userDir);
        var validLocal = Path.Combine(userDir, "USBip-0.9.8.1-x64.exe");
        var badLocal = Path.Combine(userDir, "tampered.exe");
        await File.WriteAllTextAsync(validLocal, "signed-usbip");
        await File.WriteAllTextAsync(badLocal, "bad-usbip");

        var installed = false;
        var runner = new FakeRunner(_ => { installed = true; return Task.FromResult(0); });
        var verifier = new SelectiveVerifier(path => path.EndsWith("USBip-0.9.8.1-x64.exe", StringComparison.OrdinalIgnoreCase)
            ? new AuthenticodeVerifyResult(true, "CN=Cloudyne Systems", null, 0)
            : new AuthenticodeVerifyResult(false, null, "无效签名", -1));

        var service = new PrerequisiteInstallerService(
            () => new HttpClient(),
            runner,
            verifier,
            cacheDir,
            kind => new PrerequisiteStatus(kind, installed, installed ? "已就绪" : null, installed ? "已就绪" : "未安装"));

        try
        {
            var found = service.FindLocalOfflineInstaller(PrerequisiteKind.UsbIpWin2Driver, [userDir]);
            Assert.Equal(validLocal, found);

            var fail = await service.InstallFromLocalFileAsync(PrerequisiteKind.UsbIpWin2Driver, badLocal, null, CancellationToken.None);
            Assert.False(fail.Succeeded);
            Assert.True(File.Exists(badLocal));

            var ok = await service.InstallFromLocalFileAsync(PrerequisiteKind.UsbIpWin2Driver, validLocal, null, CancellationToken.None);
            Assert.True(ok.Succeeded, ok.Message);
            Assert.Equal(validLocal, runner.LastFilePath);
        }
        finally
        {
            try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
            try { if (Directory.Exists(userDir)) Directory.Delete(userDir, recursive: true); } catch { }
        }
    }

    private sealed class SelectiveVerifier(Func<string, AuthenticodeVerifyResult> check) : IPrerequisiteVerifier
    {
        public AuthenticodeVerifyResult VerifyAuthenticode(string filePath) => check(filePath);
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = responder(request);
            resp.RequestMessage = request;
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public void ProbeSystemStatus_FindsDotNet8OnCurrentHost()
    {
        if (!OperatingSystem.IsWindows()) return;
        var status = PrerequisiteInstallerService.ProbeDotNetDesktop8();
        Assert.True(status.IsInstalled, status.Summary);
        Assert.NotNull(status.InstalledVersion);
        Assert.StartsWith("8.", status.InstalledVersion, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsAuthenticodeVerifier_VerifiesSignedSystemBinary()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dotnetPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        if (!File.Exists(dotnetPath)) return;

        var verifier = new WindowsAuthenticodeVerifier();
        var result = verifier.VerifyAuthenticode(dotnetPath);
        Assert.True(result.IsValid, result.ErrorMessage);
        Assert.Contains("Microsoft", result.SignerSubject ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var tempUnsigned = Path.Combine(Path.GetTempPath(), $"ed-unsigned-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(tempUnsigned, Encoding.ASCII.GetBytes("MZ-not-signed"));
        try
        {
            var unsignedResult = verifier.VerifyAuthenticode(tempUnsigned);
            Assert.False(unsignedResult.IsValid);
        }
        finally
        {
            try { File.Delete(tempUnsigned); } catch { }
        }
    }

    private sealed class FakeRunner(Func<string, Task<int>> handler) : IPrerequisiteProcessRunner
    {
        public string? LastFilePath { get; private set; }
        public string? LastArguments { get; private set; }

        public Task<int> RunAsync(string filePath, string arguments, CancellationToken cancellationToken)
        {
            LastFilePath = filePath;
            LastArguments = arguments;
            return handler(arguments);
        }
    }

    private sealed class FakeVerifier(AuthenticodeVerifyResult result) : IPrerequisiteVerifier
    {
        public AuthenticodeVerifyResult VerifyAuthenticode(string filePath) => result;
    }

    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    private sealed class LoopbackCdnManifestServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public string ManifestUrl { get; }
        public bool ServedAsset { get; private set; }

        public LoopbackCdnManifestServer(string fileName, byte[] payload, string sha256)
        {
            _listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var baseUrl = $"http://127.0.0.1:{port}/public/EmbedDesk/";
            ManifestUrl = $"{baseUrl}manifest.json";
            var manifestBytes = Encoding.UTF8.GetBytes($$"""
            {
              "schemaVersion": 1,
              "usbipWin2": {
                "version": "0.9.8.1",
                "fileName": "{{fileName}}",
                "size": {{payload.Length}},
                "sha256": "{{sha256}}",
                "url": "{{fileName}}"
              }
            }
            """);
            _ = Task.Run(() => ServeAsync(fileName, manifestBytes, payload, _cts.Token));
        }

        private async Task ServeAsync(string fileName, byte[] manifestBytes, byte[] payload, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleClientAsync(client, fileName, manifestBytes, payload, ct), ct);
                }
                catch when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch { }
            }
        }

        private async Task HandleClientAsync(System.Net.Sockets.TcpClient client, string fileName, byte[] manifestBytes, byte[] payload, CancellationToken ct)
        {
            try
            {
                using (client)
                await using (var stream = client.GetStream())
                {
                    var headers = await ReadHttpHeadersAsync(stream, ct);
                    byte[] body;
                    string contentType;
                    if (headers.Contains(" /public/EmbedDesk/manifest.json ", StringComparison.Ordinal))
                    {
                        body = manifestBytes;
                        contentType = "application/json";
                    }
                    else if (headers.Contains($" /public/EmbedDesk/{fileName} ", StringComparison.Ordinal))
                    {
                        ServedAsset = true;
                        body = payload;
                        contentType = "application/octet-stream";
                    }
                    else
                    {
                        await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                        return;
                    }
                    var resp = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nContent-Type: {contentType}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(resp, ct);
                    await stream.WriteAsync(body, ct);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }
    }

    private sealed class LoopbackPayloadServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public Uri PayloadUri { get; }

        public LoopbackPayloadServer(byte[] payload)
        {
            _listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            PayloadUri = new Uri($"http://127.0.0.1:{port}/USBip-0.9.8.1-x64.exe");
            _ = Task.Run(() => ServeAsync(payload, _cts.Token));
        }

        private async Task ServeAsync(byte[] payload, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (client)
                            await using (var stream = client.GetStream())
                            {
                                await ReadHttpHeadersAsync(stream, ct);
                                var header = Encoding.ASCII.GetBytes(
                                    $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n");
                                await stream.WriteAsync(header, ct);
                                await stream.WriteAsync(payload, ct);
                            }
                        }
                        catch { }
                    }, ct);
                }
                catch when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }
    }

    private sealed class LoopbackApiFallbackServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public string ApiUrl { get; }
        public string WebLatestUrl { get; }

        public LoopbackApiFallbackServer()
        {
            _listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            var prefix = $"http://127.0.0.1:{port}/";
            ApiUrl = $"{prefix}api/latest";
            WebLatestUrl = $"{prefix}releases/latest";
            _ = Task.Run(() => ServeAsync(prefix, _cts.Token));
        }

        private async Task ServeAsync(string prefix, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(ct);
                    await using var stream = client.GetStream();
                    var requestLine = await ReadHttpHeadersAsync(stream, ct);
                    var responseText = requestLine.Contains(" /api/latest ", StringComparison.Ordinal)
                        ? "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        : requestLine.Contains(" /releases/latest ", StringComparison.Ordinal)
                            ? $"HTTP/1.1 302 Found\r\nLocation: {prefix}releases/tag/v.0.9.9.0\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                            : "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(responseText), ct);
                }
                catch when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }
    }

    private static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var sb = new StringBuilder();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }
        return sb.ToString();
    }
}
