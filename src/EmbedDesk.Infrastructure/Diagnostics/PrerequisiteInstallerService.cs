using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EmbedDesk.Infrastructure.SerialRouting;
using Microsoft.Win32;

namespace EmbedDesk.Infrastructure.Diagnostics;

/// <summary>External system prerequisites managed or checked by EmbedDesk.</summary>
public enum PrerequisiteKind
{
    DotNetDesktop8,
    WebView2Runtime,
    UsbIpWin2Driver
}

/// <summary>Execution phases reported during prerequisite download and installation.</summary>
public enum PrerequisiteInstallStage
{
    Checking,
    Resolving,
    Downloading,
    Verifying,
    Installing,
    Finalizing
}

/// <summary>Current installation status of a prerequisite component.</summary>
public sealed record PrerequisiteStatus(
    PrerequisiteKind Kind,
    bool IsInstalled,
    string? InstalledVersion,
    string Summary,
    string? Detail = null);

/// <summary>Structured progress payload emitted during download and installation.</summary>
public sealed record PrerequisiteProgress(
    PrerequisiteInstallStage Stage,
    string Message,
    long BytesReceived = 0,
    long? TotalBytes = null,
    double? Percent = null,
    double? BytesPerSecond = null);

/// <summary>Resolved official asset metadata for usbip-win2.</summary>
public sealed record UsbIpReleaseAsset(
    string TagName,
    string Version,
    string FileName,
    Uri DownloadUrl,
    long ExpectedSize,
    string? ExpectedSha256);

/// <summary>Result of Authenticode verification on a downloaded installer binary.</summary>
public sealed record AuthenticodeVerifyResult(
    bool IsValid,
    string? SignerSubject,
    string? ErrorMessage,
    int Win32Error = 0);

/// <summary>Resolved package entry from a self-hosted CDN manifest.</summary>
public sealed record CdnManifestPackage(
    PrerequisiteKind Kind,
    string? Version,
    string FileName,
    Uri DownloadUrl,
    long ExpectedSize,
    string? ExpectedSha256);

/// <summary>Outcome of an automated prerequisite download and installation attempt.</summary>
public sealed record PrerequisiteInstallResult(
    bool Succeeded,
    bool NeedsRestart,
    string? InstalledVersion,
    string Message,
    string? ErrorDetail = null,
    Uri? ManualDownloadUrl = null);

/// <summary>Abstraction for running downloaded installer executables (mockable in tests).</summary>
public interface IPrerequisiteProcessRunner
{
    Task<int> RunAsync(string filePath, string arguments, CancellationToken cancellationToken);
}

/// <summary>Abstraction for Windows Authenticode verification (mockable in tests).</summary>
public interface IPrerequisiteVerifier
{
    AuthenticodeVerifyResult VerifyAuthenticode(string filePath);
}

/// <summary>Detects, downloads, verifies, and installs external runtimes and drivers required by optional features.</summary>
public sealed partial class PrerequisiteInstallerService
{
    public const string DotNet8DownloadUrl = "https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe";
    public const string WebView2BootstrapperUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
    public const string WebView2ManualPageUrl = "https://developer.microsoft.com/microsoft-edge/webview2/";
    public const string UsbIpLatestApiUrl = "https://api.github.com/repos/vadimgrn/usbip-win2/releases/latest";
    public const string UsbIpLatestWebUrl = "https://github.com/vadimgrn/usbip-win2/releases/latest";
    public const string UsbIpReleasesPageUrl = "https://github.com/vadimgrn/usbip-win2/releases";

    private const string WebView2ClientGuid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
    private const long MaxInstallerBytes = 350L * 1024 * 1024;
    private const int DownloadBufferSize = 81920;
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(6);

    private static readonly string[] AllowedUsbIpHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    ];

    private static readonly string[] AllowedMicrosoftHosts =
    [
        "aka.ms",
        "go.microsoft.com",
        "builds.dotnet.microsoft.com",
        "dotnetcli.azureedge.net",
        "dotnetbuilds.azureedge.net",
        "download.visualstudio.microsoft.com",
        "msedge.sf.dl.delivery.mp.microsoft.com",
        "msedge.b.tlu.dl.delivery.mp.microsoft.com",
        "msedge.f.tlu.dl.delivery.mp.microsoft.com"
    ];

    private readonly Func<HttpClient> _httpClientFactory;
    private readonly IPrerequisiteProcessRunner _processRunner;
    private readonly IPrerequisiteVerifier _verifier;
    private readonly Func<PrerequisiteKind, PrerequisiteStatus>? _customProbe;
    private readonly string _cacheDirectory;
    private readonly string? _mirrorManifestUrl;

    public bool HasConfiguredMirror => !string.IsNullOrWhiteSpace(_mirrorManifestUrl);

    public PrerequisiteInstallerService()
        : this(
            CreateDefaultHttpClient,
            new WindowsPrerequisiteProcessRunner(),
            new WindowsAuthenticodeVerifier(),
            DefaultCacheDirectory(),
            customProbe: null,
            mirrorManifestUrl: ResolveDefaultManifestUrl())
    {
    }

    internal PrerequisiteInstallerService(
        Func<HttpClient> httpClientFactory,
        IPrerequisiteProcessRunner processRunner,
        IPrerequisiteVerifier verifier,
        string cacheDirectory,
        Func<PrerequisiteKind, PrerequisiteStatus>? customProbe = null,
        string? mirrorManifestUrl = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? throw new ArgumentException("Cache directory must be non-empty.", nameof(cacheDirectory))
            : cacheDirectory;
        _customProbe = customProbe;
        _mirrorManifestUrl = mirrorManifestUrl;
    }

    private static string? ResolveDefaultManifestUrl()
    {
        var env = Environment.GetEnvironmentVariable("EMBEDDESK_PREREQ_MANIFEST_URL");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Equals("none", StringComparison.OrdinalIgnoreCase) || env.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                ? null
                : env.Trim();
        }

        var entryMeta = System.Reflection.Assembly.GetEntryAssembly()?
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), inherit: false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, "EmbedDesk.PrereqManifestUrl", StringComparison.Ordinal))?
            .Value;
        if (!string.IsNullOrWhiteSpace(entryMeta))
        {
            return entryMeta.Equals("none", StringComparison.OrdinalIgnoreCase) || entryMeta.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                ? null
                : entryMeta.Trim();
        }

        return null;
    }

    public static string DefaultCacheDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EmbedDesk",
            "Cache",
            "Installers");

    public PrerequisiteStatus ProbeStatus(PrerequisiteKind kind) =>
        _customProbe is not null ? _customProbe(kind) : ProbeSystemStatus(kind);

    public IReadOnlyList<PrerequisiteStatus> ProbeAll() =>
    [
        ProbeStatus(PrerequisiteKind.DotNetDesktop8),
        ProbeStatus(PrerequisiteKind.WebView2Runtime),
        ProbeStatus(PrerequisiteKind.UsbIpWin2Driver)
    ];

    public static PrerequisiteStatus ProbeSystemStatus(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.DotNetDesktop8 => ProbeDotNetDesktop8(),
        PrerequisiteKind.WebView2Runtime => ProbeWebView2Runtime(),
        PrerequisiteKind.UsbIpWin2Driver => ProbeUsbIpDriver(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    public static PrerequisiteStatus ProbeDotNetDesktop8()
    {
        if (!OperatingSystem.IsWindows())
            return new PrerequisiteStatus(PrerequisiteKind.DotNetDesktop8, false, null, "仅支持 Windows x64。");

        var best = FindHighestVersion(
            ReadDotNet8RegistryVersions(@"SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App")
                .Concat(ReadDotNet8RegistryVersions(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App"))
                .Concat(ReadDotNet8DirectoryVersions()));

        return best is null
            ? new PrerequisiteStatus(PrerequisiteKind.DotNetDesktop8, false, null, "未检测到 .NET 8 Desktop Runtime (x64)。")
            : new PrerequisiteStatus(PrerequisiteKind.DotNetDesktop8, true, best.ToString(), $".NET 8 Desktop Runtime {best}");
    }

    public static PrerequisiteStatus ProbeWebView2Runtime()
    {
        if (!OperatingSystem.IsWindows())
            return new PrerequisiteStatus(PrerequisiteKind.WebView2Runtime, false, null, "仅支持 Windows WebView2。");

        var versions = new List<Version>();
        TryReadEdgeUpdateVersion(Registry.LocalMachine, $@"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{WebView2ClientGuid}", versions);
        TryReadEdgeUpdateVersion(Registry.LocalMachine, $@"SOFTWARE\Microsoft\EdgeUpdate\Clients\{WebView2ClientGuid}", versions);
        TryReadEdgeUpdateVersion(Registry.CurrentUser, $@"Software\Microsoft\EdgeUpdate\Clients\{WebView2ClientGuid}", versions);

        var best = FindHighestVersion(versions);
        return best is null
            ? new PrerequisiteStatus(PrerequisiteKind.WebView2Runtime, false, null, "未检测到 Microsoft Edge WebView2 运行环境。")
            : new PrerequisiteStatus(PrerequisiteKind.WebView2Runtime, true, best.ToString(), $"WebView2 Runtime {best}");
    }

    public static PrerequisiteStatus ProbeUsbIpDriver()
    {
        var diag = new WindowsUsbIpVhciTransport().ProbeDiagnostics();
        var ready = diag.UsbIpServiceInstalled && diag.UsbIpVhciAvailable;
        var detail = diag.ErrorDetail;
        if (!diag.UsbIpServiceInstalled)
            detail ??= "未安装 usbip2_ude 内核驱动。";
        else if (!diag.UsbIpVhciAvailable)
            detail ??= "usbip2_ude 已注册，但未检测到活动 VHCI 控制器接口，可能需要重启系统或检查设备管理器。";

        return new PrerequisiteStatus(
            PrerequisiteKind.UsbIpWin2Driver,
            ready,
            ready ? "已就绪" : diag.UsbIpServiceInstalled ? "待激活" : null,
            diag.Summary,
            detail);
    }

    /// <summary>Resolves the latest x64 installer release of vadimgrn/usbip-win2.</summary>
    public async Task<UsbIpReleaseAsset> ResolveUsbIpLatestReleaseAsync(
        CancellationToken cancellationToken,
        string? apiUrlOverride = null,
        string? webLatestUrlOverride = null)
    {
        using var http = _httpClientFactory();
        var apiUri = new Uri(apiUrlOverride ?? UsbIpLatestApiUrl);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUri);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return ParseUsbIpLatestReleaseJson(json);
            }

            if (resp.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
            {
                throw new HttpRequestException($"GitHub Release API 返回 HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})。", null, resp.StatusCode);
            }
        }
        catch (HttpRequestException) when (webLatestUrlOverride is not null || apiUrlOverride is null)
        {
            // Fall through to HTML redirect tag resolution when API rate-limited or blocked.
        }

        // Fallback: GitHub web redirect avoids REST API rate limits.
        var webUri = new Uri(webLatestUrlOverride ?? UsbIpLatestWebUrl);
        using var webResp = await http.GetAsync(webUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var finalUri = webResp.RequestMessage?.RequestUri ?? webUri;
        return BuildUsbIpAssetFromReleaseRedirect(finalUri);
    }

    public static UsbIpReleaseAsset ParseUsbIpLatestReleaseJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(tagName))
            throw new InvalidDataException("GitHub Release 元数据缺少 tag_name。");

        if (!root.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub Release 元数据缺少 assets 列表。");

        foreach (var asset in assetsProp.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || !UsbIpAssetRegex().IsMatch(name))
                continue;

            var urlText = asset.TryGetProperty("browser_download_url", out var urlProp) ? urlProp.GetString() : null;
            if (!Uri.TryCreate(urlText, UriKind.Absolute, out var downloadUri)
                || !IsTrustedHttpsUri(downloadUri, AllowedUsbIpHosts))
            {
                throw new InvalidDataException($"安装包下载地址不受信任：{urlText}");
            }

            var size = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var parsedSize)
                ? parsedSize
                : 0L;

            string? sha256 = null;
            if (asset.TryGetProperty("digest", out var digestProp)
                && digestProp.GetString() is { } digestText
                && digestText.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                var hex = digestText["sha256:".Length..].Trim().ToLowerInvariant();
                if (hex.Length == 64 && hex.All(IsHexDigit))
                    sha256 = hex;
            }

            var version = NormalizeTagVersion(tagName);
            return new UsbIpReleaseAsset(tagName, version, name, downloadUri, size, sha256);
        }

        throw new InvalidDataException($"Release {tagName} 中未找到 x64 安装包（USBip-*-x64.exe）。");
    }

    public static UsbIpReleaseAsset BuildUsbIpAssetFromReleaseRedirect(Uri finalUri)
    {
        ArgumentNullException.ThrowIfNull(finalUri);
        var match = GitHubTagUrlRegex().Match(finalUri.AbsolutePath);
        if (!match.Success)
            throw new InvalidDataException($"无法从 GitHub 发布页地址解析版本号：{finalUri}");

        var tag = Uri.UnescapeDataString(match.Groups["tag"].Value);
        var version = NormalizeTagVersion(tag);
        if (string.IsNullOrWhiteSpace(version))
            throw new InvalidDataException($"无法解析 usbip-win2 版本号：{tag}");

        var fileName = $"USBip-{version}-x64.exe";
        var downloadUrl = new Uri($"https://github.com/vadimgrn/usbip-win2/releases/download/{Uri.EscapeDataString(tag)}/{fileName}");
        return new UsbIpReleaseAsset(tag, version, fileName, downloadUrl, 0L, null);
    }

    /// <summary>Maps installer process exit codes into clear success / restart / failure semantics.</summary>
    public static (bool Succeeded, bool NeedsRestart, string? ErrorMessage) EvaluateExitCode(PrerequisiteKind kind, int exitCode)
    {
        if (exitCode == 0)
            return (true, false, null);

        if (exitCode == 3010)
            return (true, true, null);

        return kind switch
        {
            PrerequisiteKind.DotNetDesktop8 when exitCode == 1638 => (true, false, null),
            PrerequisiteKind.DotNetDesktop8 when exitCode == 1602 => (false, false, "用户取消了 .NET 8 运行环境安装。"),
            PrerequisiteKind.WebView2Runtime when exitCode is -2147219416 or -2147219187 => (true, false, null),
            PrerequisiteKind.WebView2Runtime when exitCode == -2147219440 => (false, false, "用户取消了 WebView2 安装。"),
            PrerequisiteKind.UsbIpWin2Driver when exitCode == 2 => (false, false, "用户取消了 usbip-win2 驱动安装。"),
            _ => (false, false, $"安装程序返回非零退出码 {exitCode}（0x{exitCode:X8}）。")
        };
    }

    /// <summary>Parses a single component entry from a CDN manifest JSON and safely resolves relative URLs against <paramref name="manifestUri"/>.</summary>
    public static CdnManifestPackage? TryParseCdnManifestEntry(string json, Uri manifestUri, PrerequisiteKind kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        ArgumentNullException.ThrowIfNull(manifestUri);

        using var doc = JsonDocument.Parse(json);
        var key = kind switch
        {
            PrerequisiteKind.DotNetDesktop8 => "dotnet8",
            PrerequisiteKind.WebView2Runtime => "webview2",
            PrerequisiteKind.UsbIpWin2Driver => "usbipWin2",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        if (!doc.RootElement.TryGetProperty(key, out var section) || section.ValueKind != JsonValueKind.Object)
            return null;

        if (section.TryGetProperty("status", out var statusProp)
            && statusProp.GetString() is { } statusText
            && statusText.StartsWith("pending", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rawUrl = section.TryGetProperty("url", out var urlProp) ? urlProp.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        if (rawUrl.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException($"清单条目 {key} 使用了不安全的协议相对路径：{rawUrl}");

        Uri resolvedUri;
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var absUri))
        {
            var allowed = AllowedOfficialHosts(kind).Append(manifestUri.Host).ToArray();
            if (!IsTrustedHttpsUri(absUri, allowed))
                throw new InvalidDataException($"清单条目 {key} 下载地址不受信任：{absUri}");
            resolvedUri = absUri;
        }
        else
        {
            if (!Uri.TryCreate(manifestUri, rawUrl, out var relResolved))
                throw new InvalidDataException($"清单条目 {key} 相对路径无效：{rawUrl}");

            if (!string.Equals(relResolved.Scheme, manifestUri.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(relResolved.Host, manifestUri.Host, StringComparison.OrdinalIgnoreCase)
                || relResolved.Port != manifestUri.Port)
            {
                throw new InvalidDataException($"清单条目 {key} 解析结果越出了清单源站范围：{relResolved}");
            }

            resolvedUri = relResolved;
        }

        var fileName = section.TryGetProperty("fileName", out var fileProp) ? fileProp.GetString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = Path.GetFileName(resolvedUri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = DefaultInstallerFileName(kind);

        var version = section.TryGetProperty("version", out var verProp) ? verProp.GetString()?.Trim() : null;
        var expectedSize = section.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var parsedSize) && parsedSize > 0
            ? parsedSize
            : 0L;

        string? sha256 = null;
        if (section.TryGetProperty("sha256", out var shaProp)
            && shaProp.GetString() is { } shaText
            && !string.IsNullOrWhiteSpace(shaText))
        {
            var hex = shaText.Trim().ToLowerInvariant();
            if (hex.StartsWith("sha256:", StringComparison.Ordinal))
                hex = hex["sha256:".Length..].Trim();
            if (hex.Length == 64 && hex.All(IsHexDigit))
                sha256 = hex;
            else
                throw new InvalidDataException($"清单条目 {key} 的 sha256 格式无效。");
        }

        return new CdnManifestPackage(kind, version, SanitizeFileName(fileName), resolvedUri, expectedSize, sha256);
    }

    /// <summary>Downloads, verifies, and installs the requested prerequisite cleanly.</summary>
    public Task<PrerequisiteInstallResult> InstallAsync(
        PrerequisiteKind kind,
        IProgress<PrerequisiteProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        InstallAsync(kind, progress, overrideDownloadUrl: null, cancellationToken);

    /// <summary>Verifies a user-supplied or sidecar local installer package and executes installation cleanly.</summary>
    public async Task<PrerequisiteInstallResult> InstallFromLocalFileAsync(
        PrerequisiteKind kind,
        string localInstallerPath,
        IProgress<PrerequisiteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var manualUrl = GetManualUrl(kind);
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            if (string.IsNullOrWhiteSpace(localInstallerPath) || !File.Exists(localInstallerPath))
                return new PrerequisiteInstallResult(false, false, null, "找不到所选本地安装包文件。", localInstallerPath, manualUrl);

            progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Checking, "正在检查当前安装状态…"));
            var initial = ProbeStatus(kind);
            if (initial.IsInstalled)
                return new PrerequisiteInstallResult(true, false, initial.InstalledVersion, initial.Summary, null, manualUrl);

            progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Verifying, "正在校验本地安装包数字签名…", 0, null, 100));
            ValidateSignedInstaller(localInstallerPath, 0, null, RequiredPublisherFragment(kind), deleteOnFailure: false);
            return await ExecuteInstallerAndProbeAsync(kind, localInstallerPath, targetVersion: null, progress, manualUrl, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new PrerequisiteInstallResult(false, false, null, $"已取消安装 {DisplayName(kind)}。", null, manualUrl);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or Win32Exception or InvalidDataException or CryptographicException or AuthenticationException)
        {
            return new PrerequisiteInstallResult(false, false, null, BuildFriendlyNetworkOrVerifyError(kind, ex), ex.Message, manualUrl);
        }
    }

    internal async Task<PrerequisiteInstallResult> InstallAsync(
        PrerequisiteKind kind,
        IProgress<PrerequisiteProgress>? progress,
        Uri? overrideDownloadUrl,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_cacheDirectory);
        var manualUrl = GetManualUrl(kind);

        try
        {
            progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Checking, "正在检查当前安装状态…"));
            var initial = ProbeStatus(kind);
            if (initial.IsInstalled)
                return new PrerequisiteInstallResult(true, false, initial.InstalledVersion, initial.Summary, null, manualUrl);

            var requiredSignerFragment = RequiredPublisherFragment(kind);
            if (overrideDownloadUrl is null && FindLocalOfflineInstaller(kind) is { } offlineFile)
            {
                progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Verifying, $"检测到旁置离线安装包 {Path.GetFileName(offlineFile)}，正在校验签名…", 0, null, 100));
                return await ExecuteInstallerAndProbeAsync(kind, offlineFile, targetVersion: null, progress, manualUrl, cancellationToken).ConfigureAwait(false);
            }

            var (targetPath, targetVersion) = await AcquireVerifiedInstallerAsync(
                kind,
                requiredSignerFragment,
                overrideDownloadUrl,
                progress,
                cancellationToken).ConfigureAwait(false);

            return await ExecuteInstallerAndProbeAsync(kind, targetPath, targetVersion, progress, manualUrl, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new PrerequisiteInstallResult(false, false, null, $"已取消安装 {DisplayName(kind)}。", null, manualUrl);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or Win32Exception or InvalidDataException or CryptographicException or AuthenticationException)
        {
            var friendly = BuildFriendlyNetworkOrVerifyError(kind, ex);
            return new PrerequisiteInstallResult(false, false, null, friendly, ex.Message, manualUrl);
        }
    }

    private async Task<PrerequisiteInstallResult> ExecuteInstallerAndProbeAsync(
        PrerequisiteKind kind,
        string installerPath,
        string? targetVersion,
        IProgress<PrerequisiteProgress>? progress,
        Uri manualUrl,
        CancellationToken cancellationToken)
    {
        progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Installing, BuildInstallingMessage(kind)));
        var logPath = Path.Combine(_cacheDirectory, $"{Path.GetFileNameWithoutExtension(installerPath)}-install.log");
        var args = BuildInstallerArguments(kind, logPath);
        var exitCode = await _processRunner.RunAsync(installerPath, args, cancellationToken).ConfigureAwait(false);
        var (ok, needsRestart, evalError) = EvaluateExitCode(kind, exitCode);
        if (!ok)
        {
            var logTail = ReadLogTailIfPresent(logPath);
            var detail = string.IsNullOrWhiteSpace(logTail) ? evalError : $"{evalError}\n{logTail}";
            return new PrerequisiteInstallResult(false, false, null, evalError ?? "安装失败。", detail, manualUrl);
        }

        progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Finalizing, "正在刷新并检测驱动/运行环境状态…"));
        var finalStatus = await WaitForStatusReadyAsync(kind, cancellationToken).ConfigureAwait(false);
        if (needsRestart)
        {
            return new PrerequisiteInstallResult(
                true,
                true,
                finalStatus.InstalledVersion ?? targetVersion,
                $"{DisplayName(kind)} 已安装，需要重启 Windows 后生效。",
                finalStatus.Detail,
                manualUrl);
        }

        if (finalStatus.IsInstalled)
        {
            return new PrerequisiteInstallResult(
                true,
                false,
                finalStatus.InstalledVersion ?? targetVersion,
                $"{DisplayName(kind)} 安装完成（{finalStatus.Summary}）。",
                null,
                manualUrl);
        }

        var partialMsg = kind == PrerequisiteKind.UsbIpWin2Driver && ProbeUsbIpServiceOnly()
            ? "usbip-win2 服务已安装，但 VHCI 控制器接口尚未激活，请等待几秒后点“刷新”，或在设备管理器检查 / 重启系统。"
            : $"{DisplayName(kind)} 安装程序已退出，但系统暂未检测到就绪状态，请尝试重启程序或系统。";

        return new PrerequisiteInstallResult(
            kind == PrerequisiteKind.UsbIpWin2Driver && ProbeUsbIpServiceOnly(),
            !finalStatus.IsInstalled && kind == PrerequisiteKind.UsbIpWin2Driver,
            targetVersion,
            partialMsg,
            finalStatus.Detail,
            manualUrl);
    }

    internal string? FindLocalOfflineInstaller(PrerequisiteKind kind, IEnumerable<string>? customSearchDirectories = null)
    {
        var dirs = customSearchDirectories is not null
            ? customSearchDirectories.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : GetDefaultOfflineSearchDirectories();

        var patterns = LocalSearchPatterns(kind);
        var requiredPublisher = RequiredPublisherFragment(kind);

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var pattern in patterns)
            {
                IEnumerable<string> matches;
                try
                {
                    matches = Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly)
                        .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
                }
                catch
                {
                    continue;
                }

                foreach (var file in matches)
                {
                    var auth = _verifier.VerifyAuthenticode(file);
                    if (!auth.IsValid) continue;
                    if (!string.IsNullOrEmpty(requiredPublisher)
                        && auth.SignerSubject?.Contains(requiredPublisher, StringComparison.OrdinalIgnoreCase) != true)
                    {
                        continue;
                    }
                    return file;
                }
            }
        }
        return null;
    }

    private static List<string> GetDefaultOfflineSearchDirectories()
    {
        var list = new List<string>();
        void AddBase(string? baseDir)
        {
            if (string.IsNullOrWhiteSpace(baseDir)) return;
            var trimmed = Path.TrimEndingDirectorySeparator(baseDir);
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) list.Add(trimmed);
            var sub = Path.Combine(trimmed, "prereqs");
            if (!list.Contains(sub, StringComparer.OrdinalIgnoreCase)) list.Add(sub);
        }

        var launcherExe = Environment.GetEnvironmentVariable("EMBEDDESK_LAUNCHER_PATH");
        if (!string.IsNullOrWhiteSpace(launcherExe))
            AddBase(Path.GetDirectoryName(launcherExe));
        AddBase(AppContext.BaseDirectory);
        AddBase(Environment.CurrentDirectory);
        return list;
    }

    private static string[] LocalSearchPatterns(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.DotNetDesktop8 => ["windowsdesktop-runtime-8.*-win-x64.exe"],
        PrerequisiteKind.WebView2Runtime => ["MicrosoftEdgeWebView2RuntimeInstallerX64.exe", "MicrosoftEdgeWebview2Setup.exe"],
        PrerequisiteKind.UsbIpWin2Driver => ["USBip-*-x64.exe"],
        _ => []
    };

    public static string ExpectedInstallerFileHint(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.DotNetDesktop8 => "windowsdesktop-runtime-8.x-win-x64.exe",
        PrerequisiteKind.WebView2Runtime => "MicrosoftEdgeWebView2RuntimeInstallerX64.exe 或 MicrosoftEdgeWebview2Setup.exe",
        PrerequisiteKind.UsbIpWin2Driver => "USBip-*-x64.exe",
        _ => "*.exe"
    };

    private sealed record ResolvedInstallerSource(
        Uri DownloadUrl,
        string FileName,
        long ExpectedSize,
        string? ExpectedSha256,
        string[] AllowedHosts,
        string? TargetVersion);

    private async Task<(string Path, string? Version)> AcquireVerifiedInstallerAsync(
        PrerequisiteKind kind,
        string? requiredSignerFragment,
        Uri? overrideDownloadUrl,
        IProgress<PrerequisiteProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (overrideDownloadUrl is null && !string.IsNullOrWhiteSpace(_mirrorManifestUrl))
        {
            progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Resolving, "正在检查国内 CDN 镜像清单…"));
            var cdnPkg = await TryResolveFromCdnAsync(kind, cancellationToken).ConfigureAwait(false);
            if (cdnPkg is not null)
            {
                try
                {
                    var cdnAllowed = AllowedOfficialHosts(kind).Append(cdnPkg.DownloadUrl.Host).ToArray();
                    var cdnPath = await DownloadOrReuseCandidateAsync(
                        new ResolvedInstallerSource(cdnPkg.DownloadUrl, cdnPkg.FileName, cdnPkg.ExpectedSize, cdnPkg.ExpectedSha256, cdnAllowed, cdnPkg.Version),
                        requiredSignerFragment,
                        progress,
                        cancellationToken).ConfigureAwait(false);
                    return (cdnPath, cdnPkg.Version);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or CryptographicException or AuthenticationException)
                {
                    progress?.Report(new PrerequisiteProgress(
                        PrerequisiteInstallStage.Resolving,
                        $"镜像下载或校验未通过（{ex.Message}），正在自动切换官方源…"));
                }
            }
        }

        var official = await ResolveOfficialSourceAsync(kind, overrideDownloadUrl, progress, cancellationToken).ConfigureAwait(false);
        var officialPath = await DownloadOrReuseCandidateAsync(official, requiredSignerFragment, progress, cancellationToken).ConfigureAwait(false);
        return (officialPath, official.TargetVersion);
    }

    private async Task<CdnManifestPackage?> TryResolveFromCdnAsync(PrerequisiteKind kind, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(_mirrorManifestUrl, UriKind.Absolute, out var manifestUri))
            return null;

        if (!string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && !manifestUri.IsLoopback)
            return null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ManifestTimeout);

        try
        {
            using var http = _httpClientFactory();
            using var req = new HttpRequestMessage(HttpMethod.Get, manifestUri);
            req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            return TryParseCdnManifestEntry(json, resp.RequestMessage?.RequestUri ?? manifestUri, kind);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException or AuthenticationException)
        {
            return null;
        }
    }

    private async Task<ResolvedInstallerSource> ResolveOfficialSourceAsync(
        PrerequisiteKind kind,
        Uri? overrideDownloadUrl,
        IProgress<PrerequisiteProgress>? progress,
        CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case PrerequisiteKind.UsbIpWin2Driver:
                progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Resolving, "正在查询 vadimgrn/usbip-win2 官方最新版本…"));
                if (overrideDownloadUrl is not null)
                {
                    var name = Path.GetFileName(overrideDownloadUrl.AbsolutePath);
                    return new ResolvedInstallerSource(overrideDownloadUrl, string.IsNullOrWhiteSpace(name) ? "USBip-x64.exe" : name, 0, null, [overrideDownloadUrl.Host], null);
                }
                var asset = await ResolveUsbIpLatestReleaseAsync(cancellationToken).ConfigureAwait(false);
                return new ResolvedInstallerSource(asset.DownloadUrl, asset.FileName, asset.ExpectedSize, asset.ExpectedSha256, AllowedUsbIpHosts, asset.Version);

            case PrerequisiteKind.WebView2Runtime:
            {
                var url = overrideDownloadUrl ?? new Uri(WebView2BootstrapperUrl);
                var allowed = overrideDownloadUrl is null ? AllowedMicrosoftHosts : [url.Host];
                return new ResolvedInstallerSource(url, "MicrosoftEdgeWebview2Setup.exe", 0, null, allowed, null);
            }

            case PrerequisiteKind.DotNetDesktop8:
            {
                var url = overrideDownloadUrl ?? new Uri(DotNet8DownloadUrl);
                var allowed = overrideDownloadUrl is null ? AllowedMicrosoftHosts : [url.Host];
                return new ResolvedInstallerSource(url, "windowsdesktop-runtime-8-win-x64.exe", 0, null, allowed, null);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private async Task<string> DownloadOrReuseCandidateAsync(
        ResolvedInstallerSource source,
        string? requiredSignerFragment,
        IProgress<PrerequisiteProgress>? progress,
        CancellationToken cancellationToken)
    {
        var targetPath = Path.Combine(_cacheDirectory, SanitizeFileName(source.FileName));
        if (await TryReuseCachedInstallerAsync(targetPath, source.ExpectedSize, source.ExpectedSha256, requiredSignerFragment, cancellationToken).ConfigureAwait(false))
            return targetPath;

        await DownloadVerifiedPayloadAsync(
            source.DownloadUrl,
            targetPath,
            source.ExpectedSize,
            source.ExpectedSha256,
            source.AllowedHosts,
            progress,
            cancellationToken).ConfigureAwait(false);

        progress?.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Verifying, "正在校验证书签名与文件完整性…", 0, null, 100));
        ValidateSignedInstaller(targetPath, source.ExpectedSize, source.ExpectedSha256, requiredSignerFragment);
        return targetPath;
    }

    private static string[] AllowedOfficialHosts(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.UsbIpWin2Driver => AllowedUsbIpHosts,
        _ => AllowedMicrosoftHosts
    };

    private static string? RequiredPublisherFragment(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.UsbIpWin2Driver => null,
        _ => "Microsoft Corporation"
    };

    private static string DefaultInstallerFileName(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.UsbIpWin2Driver => "USBip-x64.exe",
        PrerequisiteKind.WebView2Runtime => "MicrosoftEdgeWebView2RuntimeInstallerX64.exe",
        PrerequisiteKind.DotNetDesktop8 => "windowsdesktop-runtime-8-win-x64.exe",
        _ => "installer.exe"
    };

    private async Task<bool> TryReuseCachedInstallerAsync(
        string targetPath,
        long expectedSize,
        string? expectedSha256,
        string? requiredSignerFragment,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(targetPath) || string.IsNullOrEmpty(expectedSha256))
            return false;

        try
        {
            var info = new FileInfo(targetPath);
            if (expectedSize > 0 && info.Length != expectedSize)
                return false;

            var sha = await ComputeFileSha256Async(targetPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(sha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return false;

            var auth = _verifier.VerifyAuthenticode(targetPath);
            if (!auth.IsValid)
                return false;

            if (!string.IsNullOrEmpty(requiredSignerFragment)
                && (auth.SignerSubject?.Contains(requiredSignerFragment, StringComparison.OrdinalIgnoreCase) != true))
            {
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task DownloadVerifiedPayloadAsync(
        Uri url,
        string targetPath,
        long expectedSize,
        string? expectedSha256,
        string[] allowedHosts,
        IProgress<PrerequisiteProgress>? progress,
        CancellationToken cancellationToken)
    {
        var partPath = $"{targetPath}.{Guid.NewGuid():N}.part";
        try
        {
            using var http = _httpClientFactory();
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var finalUri = resp.RequestMessage?.RequestUri ?? url;
            if (!IsTrustedHttpsUri(finalUri, allowedHosts))
                throw new InvalidDataException($"重定向地址不在官方白名单内：{finalUri}");

            var totalBytes = resp.Content.Headers.ContentLength ?? (expectedSize > 0 ? expectedSize : null);
            if (totalBytes is > MaxInstallerBytes)
                throw new InvalidDataException($"安装包大小超出安全限制：{totalBytes.Value} bytes");

            await using var remoteStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (var localStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, DownloadBufferSize, useAsync: true))
            {
                var buffer = new byte[DownloadBufferSize];
                long received = 0;
                var startTick = Environment.TickCount64;
                var lastReportTick = startTick;

                while (true)
                {
                    var read = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;

                    received += read;
                    if (received > MaxInstallerBytes)
                        throw new InvalidDataException("下载体积超出安全上限，已中止。");

                    await localStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                    var now = Environment.TickCount64;
                    if (now - lastReportTick >= 100)
                    {
                        lastReportTick = now;
                        var elapsedSec = Math.Max(0.1, (now - startTick) / 1000.0);
                        ReportDownloadProgress(progress, received, totalBytes, received / elapsedSec);
                    }
                }

                await localStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                var totalElapsedSec = Math.Max(0.1, (Environment.TickCount64 - startTick) / 1000.0);
                ReportDownloadProgress(progress, received, totalBytes, received / totalElapsedSec);
            }

            if (expectedSize > 0 && new FileInfo(partPath).Length != expectedSize)
                throw new InvalidDataException($"下载文件大小校验失败（期望 {expectedSize}，实际 {new FileInfo(partPath).Length}）。");

            if (!string.IsNullOrEmpty(expectedSha256))
            {
                var actualSha = await ComputeFileSha256Async(partPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 校验失败（期望 {expectedSha256}，实际 {actualSha}）。");
            }

            File.Move(partPath, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(partPath)) File.Delete(partPath);
            }
            catch { }
        }
    }

    private void ValidateSignedInstaller(
        string filePath,
        long expectedSize,
        string? expectedSha256,
        string? requiredSignerFragment,
        bool deleteOnFailure = true)
    {
        var auth = _verifier.VerifyAuthenticode(filePath);
        if (!auth.IsValid)
        {
            if (deleteOnFailure) TryDeleteFile(filePath);
            throw new CryptographicException(auth.ErrorMessage ?? $"安装包数字签名验证失败（错误码 0x{auth.Win32Error:X8}）。");
        }

        if (!string.IsNullOrEmpty(requiredSignerFragment)
            && (auth.SignerSubject?.Contains(requiredSignerFragment, StringComparison.OrdinalIgnoreCase) != true))
        {
            if (deleteOnFailure) TryDeleteFile(filePath);
            throw new CryptographicException($"数字签名颁发对象不符合预期（实际：{auth.SignerSubject ?? "未知"}）。");
        }

        if (expectedSize > 0 && new FileInfo(filePath).Length != expectedSize)
        {
            if (deleteOnFailure) TryDeleteFile(filePath);
            throw new InvalidDataException("安装包长度校验失败。");
        }

        if (!string.IsNullOrEmpty(expectedSha256))
        {
            var actual = ComputeFileSha256Async(filePath, CancellationToken.None).GetAwaiter().GetResult();
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                if (deleteOnFailure) TryDeleteFile(filePath);
                throw new InvalidDataException("安装包 SHA-256 校验失败。");
            }
        }
    }

    private async Task<PrerequisiteStatus> WaitForStatusReadyAsync(PrerequisiteKind kind, CancellationToken cancellationToken)
    {
        PrerequisiteStatus latest = ProbeStatus(kind);
        if (latest.IsInstalled) return latest;

        var attempts = kind == PrerequisiteKind.UsbIpWin2Driver ? 16 : 6;
        for (var i = 0; i < attempts; i++)
        {
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            latest = ProbeStatus(kind);
            if (latest.IsInstalled) return latest;
        }
        return latest;
    }

    private static bool ProbeUsbIpServiceOnly()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\usbip2_ude");
        return key is not null;
    }

    private static void ReportDownloadProgress(IProgress<PrerequisiteProgress>? progress, long received, long? totalBytes, double? bytesPerSecond = null)
    {
        if (progress is null) return;
        double? percent = totalBytes is > 0
            ? Math.Clamp(received * 100.0 / totalBytes.Value, 0, 100)
            : null;
        var speedSuffix = bytesPerSecond is > 1024
            ? $" · {FormatBytes((long)bytesPerSecond.Value)}/s"
            : string.Empty;
        var text = totalBytes is > 0
            ? $"正在下载 {FormatBytes(received)} / {FormatBytes(totalBytes.Value)} ({percent:F0}%){speedSuffix}…"
            : $"正在下载 {FormatBytes(received)}{speedSuffix}…";
        progress.Report(new PrerequisiteProgress(PrerequisiteInstallStage.Downloading, text, received, totalBytes, percent, bytesPerSecond));
    }

    public static string BuildInstallerArguments(PrerequisiteKind kind, string logPath) => kind switch
    {
        PrerequisiteKind.DotNetDesktop8 => "/install /passive /norestart",
        PrerequisiteKind.WebView2Runtime => "/silent /install",
        PrerequisiteKind.UsbIpWin2Driver => $"/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=\"{logPath}\"",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    public static string DisplayName(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.DotNetDesktop8 => ".NET 8 Desktop Runtime (x64)",
        PrerequisiteKind.WebView2Runtime => "Microsoft Edge WebView2 Runtime",
        PrerequisiteKind.UsbIpWin2Driver => "usbip-win2 虚拟串口驱动",
        _ => kind.ToString()
    };

    public static Uri GetManualUrl(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.DotNetDesktop8 => new Uri(DotNet8DownloadUrl),
        PrerequisiteKind.WebView2Runtime => new Uri(WebView2ManualPageUrl),
        PrerequisiteKind.UsbIpWin2Driver => new Uri(UsbIpReleasesPageUrl),
        _ => new Uri(UsbIpReleasesPageUrl)
    };

    private static string BuildInstallingMessage(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.UsbIpWin2Driver => "正在安装 usbip-win2 虚拟 USB 控制器驱动（USB 集线器可能会短暂重连 1–2 秒）…",
        PrerequisiteKind.WebView2Runtime => "正在安装 Microsoft Edge WebView2 运行环境…",
        PrerequisiteKind.DotNetDesktop8 => "正在安装 .NET 8 Desktop Runtime (x64)…",
        _ => "正在安装组件…"
    };

    private static string BuildFriendlyNetworkOrVerifyError(PrerequisiteKind kind, Exception ex)
    {
        if (ex.InnerException is AuthenticationException || ex is AuthenticationException)
        {
            return kind == PrerequisiteKind.WebView2Runtime
                ? "无法与微软 WebView2 下载 CDN 建立 TLS 安全连接（当前网络或网关可能拦截了 msedge.sf.dl.delivery.mp.microsoft.com）。"
                : $"TLS 安全连接失败：{ex.Message}";
        }

        if (ex is CryptographicException)
            return $"安装包数字签名验证未通过：{ex.Message}";

        if (ex is Win32Exception w32 && w32.NativeErrorCode == 1223)
            return "已取消安装程序提权或运行。";

        return $"自动安装 {DisplayName(kind)} 失败：{ex.Message}";
    }

    private static bool IsTrustedHttpsUri(Uri uri, string[] allowedHosts)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            // Allow loopback HTTP strictly when tests explicitly inject a local mock server URL.
            if (uri.IsLoopback && allowedHosts.Length == 1 && allowedHosts[0].Equals(uri.Host, StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        foreach (var host in allowedHosts)
        {
            if (string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, DownloadBufferSize, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string ReadLogTailIfPresent(string logPath)
    {
        try
        {
            if (!File.Exists(logPath)) return string.Empty;
            var lines = File.ReadLines(logPath).TakeLast(12);
            return string.Join(Environment.NewLine, lines);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string NormalizeTagVersion(string tag)
    {
        var trimmed = tag.Trim();
        if (trimmed.StartsWith("v.", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..];
        else if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];
        return trimmed;
    }

    private static string SanitizeFileName(string name)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(name) ? "installer.exe" : name;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EmbedDesk-Prerequisites/1.0");
        return client;
    }

    private static IEnumerable<Version> ReadDotNet8RegistryVersions(string subKey)
    {
        var results = new List<Version>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey);
            if (key is null) return results;
            foreach (var valueName in key.GetValueNames())
            {
                if (Version.TryParse(valueName, out var ver) && ver.Major == 8)
                    results.Add(ver);
            }
        }
        catch { }
        return results;
    }

    private static IEnumerable<Version> ReadDotNet8DirectoryVersions()
    {
        var results = new List<Version>();
        try
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var dir = Path.Combine(programFiles, "dotnet", "shared", "Microsoft.WindowsDesktop.App");
            if (!Directory.Exists(dir)) return results;
            foreach (var sub in Directory.EnumerateDirectories(dir, "8.*"))
            {
                var name = Path.GetFileName(sub);
                if (Version.TryParse(name, out var ver) && ver.Major == 8)
                    results.Add(ver);
            }
        }
        catch { }
        return results;
    }

    private static void TryReadEdgeUpdateVersion(RegistryKey hive, string subKey, List<Version> target)
    {
        try
        {
            using var key = hive.OpenSubKey(subKey);
            var raw = key?.GetValue("pv") as string;
            if (!string.IsNullOrWhiteSpace(raw) && !string.Equals(raw, "0.0.0.0", StringComparison.Ordinal)
                && Version.TryParse(raw, out var ver) && ver.Major > 0)
            {
                target.Add(ver);
            }
        }
        catch { }
    }

    private static Version? FindHighestVersion(IEnumerable<Version> versions)
    {
        Version? best = null;
        foreach (var ver in versions)
        {
            if (best is null || ver > best)
                best = ver;
        }
        return best;
    }

    [GeneratedRegex(@"^USBip-.*-x64\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsbIpAssetRegex();

    [GeneratedRegex(@"/releases/tag/(?<tag>[^/?#]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTagUrlRegex();
}

internal sealed class WindowsPrerequisiteProcessRunner : IPrerequisiteProcessRunner
{
    public async Task<int> RunAsync(string filePath, string arguments, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(filePath, arguments)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(filePath) ?? Environment.CurrentDirectory
        };

        using var process = Process.Start(psi)
            ?? throw new IOException($"无法启动安装程序：{filePath}");

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }
            throw;
        }
    }
}

internal sealed class WindowsAuthenticodeVerifier : IPrerequisiteVerifier
{
    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public AuthenticodeVerifyResult VerifyAuthenticode(string filePath)
    {
        if (!OperatingSystem.IsWindows())
            return new AuthenticodeVerifyResult(false, null, "Authenticode verification requires Windows.");

        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath
        };

        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        var actionGuid = WinTrustActionGenericVerifyV2;
        var winTrustDataPtr = IntPtr.Zero;
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE (use policy default under WTD_REVOCATION_CHECK_CHAIN)
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 1, // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000040 // WTD_REVOCATION_CHECK_CHAIN
            };

            winTrustDataPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_DATA>());
            Marshal.StructureToPtr(data, winTrustDataPtr, fDeleteOld: false);

            var status = WinVerifyTrust(new IntPtr(-1), ref actionGuid, winTrustDataPtr);

            // Clean up trust state handle.
            data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            Marshal.StructureToPtr(data, winTrustDataPtr, fDeleteOld: true);
            WinVerifyTrust(new IntPtr(-1), ref actionGuid, winTrustDataPtr);

            if (status != 0)
            {
                return new AuthenticodeVerifyResult(
                    false,
                    null,
                    $"数字签名校验失败（WinVerifyTrust=0x{status:X8}）。",
                    status);
            }

            string? subject = null;
            try
            {
#pragma warning disable SYSLIB0057 // Net8 compatible signed file certificate inspection
                using var cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
                subject = cert.Subject;
            }
            catch
            {
                // Valid WinVerifyTrust status is authoritative even if signer summary text cannot be read.
            }

            return new AuthenticodeVerifyResult(true, subject, null, 0);
        }
        finally
        {
            if (winTrustDataPtr != IntPtr.Zero)
            {
                Marshal.DestroyStructure<WINTRUST_DATA>(winTrustDataPtr);
                Marshal.FreeHGlobal(winTrustDataPtr);
            }
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPtr);
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [In] ref Guid pgActionID, IntPtr pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
