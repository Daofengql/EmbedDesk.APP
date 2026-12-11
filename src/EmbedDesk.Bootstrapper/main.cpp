#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <winhttp.h>
#include <wintrust.h>
#include <softpub.h>
#include <wincrypt.h>
#include <bcrypt.h>
#include <commctrl.h>
#include <commdlg.h>
#include <shellapi.h>
#include <dwmapi.h>
#include <shlobj.h>

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#include "resource.h"

#ifdef HAVE_GENERATED_CONFIG
#include "GeneratedConfig.h"
#endif

#ifndef DWMWA_USE_IMMUTABLE_DARK_MODE
#define DWMWA_USE_IMMUTABLE_DARK_MODE 20
#endif

#ifndef WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_3
#define WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_3 0x00002000
#endif

#ifndef APP_DISPLAY_NAME_W
#define APP_DISPLAY_NAME_W L"EmbedDesk"
#endif

#ifndef APP_EXE_NAME_W
#define APP_EXE_NAME_W L"EmbedDesk.App.exe"
#endif

#ifndef PREREQ_MANIFEST_URL_W
#define PREREQ_MANIFEST_URL_W L""
#endif

namespace {

constexpr wchar_t kDotNet8Url[] = L"https://aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe";
constexpr wchar_t kDotNet8ManualUrl[] = L"https://dotnet.microsoft.com/download/dotnet/8.0";
constexpr wchar_t kWebView2Url[] = L"https://go.microsoft.com/fwlink/p/?LinkId=2124703";
constexpr wchar_t kEdgeUpdateClientGuid[] = L"{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

constexpr UINT WM_APP_PROGRESS = WM_APP + 1;
constexpr UINT WM_APP_FINISHED = WM_APP + 2;

struct ResourceSpan {
    const uint8_t* data = nullptr;
    DWORD size = 0;
};

struct UiState {
    HWND hwnd = nullptr;
    HWND titleLabel = nullptr;
    HWND subtitleLabel = nullptr;
    HWND progressBar = nullptr;
    HWND detailLabel = nullptr;
    HWND retryButton = nullptr;
    HWND manualButton = nullptr;
    HWND localButton = nullptr;
    HWND cancelButton = nullptr;
    HFONT titleFont = nullptr;
    HFONT bodyFont = nullptr;
    HBRUSH bgBrush = nullptr;
    HBRUSH surfaceBrush = nullptr;
    std::atomic<bool> cancelRequested{false};
    std::atomic<bool> completed{false};
    bool launchOnClose = false;
    bool installSucceeded = false;
    std::wstring selectedLocalInstaller;
    std::wstring pendingTitle;
    std::wstring pendingSubtitle;
    std::wstring pendingDetail;
    int pendingPercent = -1; // -1 = marquee
    std::thread worker;
    CRITICAL_SECTION lock{};
};

std::wstring FormatWin32Error(DWORD err) {
    wchar_t* msg = nullptr;
    DWORD len = FormatMessageW(
        FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
        nullptr,
        err,
        0,
        reinterpret_cast<LPWSTR>(&msg),
        0,
        nullptr);
    std::wstring out;
    if (len > 0 && msg != nullptr) {
        out.assign(msg, len);
        while (!out.empty() && (out.back() == L'\r' || out.back() == L'\n' || out.back() == L' ')) {
            out.pop_back();
        }
        LocalFree(msg);
    }
    if (out.empty()) {
        wchar_t buf[32]{};
        swprintf_s(buf, L"0x%08lX", static_cast<unsigned long>(err));
        out = buf;
    }
    return out;
}

std::string WideToUtf8(const std::wstring& w) {
    if (w.empty()) return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(needed, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), out.data(), needed, nullptr, nullptr);
    return out;
}

std::wstring ToLower(std::wstring s) {
    for (auto& ch : s) {
        if (ch >= L'A' && ch <= L'Z') ch = static_cast<wchar_t>(ch - L'A' + L'a');
    }
    return s;
}

std::string BytesToHexLower(const uint8_t* data, size_t len) {
    static constexpr char kHex[] = "0123456789abcdef";
    std::string out;
    out.reserve(len * 2);
    for (size_t i = 0; i < len; ++i) {
        out.push_back(kHex[(data[i] >> 4) & 0xF]);
        out.push_back(kHex[data[i] & 0xF]);
    }
    return out;
}

bool LoadResourceSpan(UINT id, ResourceSpan& out) {
    HRSRC hrsrc = FindResourceW(nullptr, MAKEINTRESOURCEW(id), RT_RCDATA);
    if (!hrsrc) return false;
    DWORD sz = SizeofResource(nullptr, hrsrc);
    HGLOBAL hglob = LoadResource(nullptr, hrsrc);
    if (!hglob) return false;
    const void* ptr = LockResource(hglob);
    if (!ptr && sz > 0) return false;
    out.data = static_cast<const uint8_t*>(ptr);
    out.size = sz;
    return true;
}

std::string ReadExpectedPayloadShaHex() {
    ResourceSpan span{};
    if (!LoadResourceSpan(IDR_PAYLOAD_SHA, span) || span.size == 0) return {};
    std::string raw(reinterpret_cast<const char*>(span.data), span.size);
    std::string hex;
    for (char c : raw) {
        if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')) hex.push_back(c);
        else if (c >= 'A' && c <= 'F') hex.push_back(static_cast<char>(c - 'A' + 'a'));
    }
    return hex.size() >= 64 ? hex.substr(0, 64) : std::string{};
}

bool ComputeBufferSha256(const uint8_t* data, size_t len, std::string& outHex) {
    BCRYPT_ALG_HANDLE hAlg = nullptr;
    BCRYPT_HASH_HANDLE hHash = nullptr;
    DWORD hashLen = 0;
    DWORD unused = 0;
    bool ok = false;

    if (BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) goto cleanup;
    if (BCryptGetProperty(hAlg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hashLen), sizeof(hashLen), &unused, 0) != 0) goto cleanup;
    if (BCryptCreateHash(hAlg, &hHash, nullptr, 0, nullptr, 0, 0) != 0) goto cleanup;

    for (size_t offset = 0; offset < len;) {
        size_t chunk = (len - offset > (64u * 1024u * 1024u)) ? (64u * 1024u * 1024u) : (len - offset);
        if (BCryptHashData(hHash, const_cast<PUCHAR>(data + offset), static_cast<ULONG>(chunk), 0) != 0) goto cleanup;
        offset += chunk;
    }

    {
        std::vector<uint8_t> digest(hashLen);
        if (BCryptFinishHash(hHash, digest.data(), hashLen, 0) != 0) goto cleanup;
        outHex = BytesToHexLower(digest.data(), digest.size());
        ok = true;
    }

cleanup:
    if (hHash) BCryptDestroyHash(hHash);
    if (hAlg) BCryptCloseAlgorithmProvider(hAlg, 0);
    return ok;
}

bool ComputeFileSha256(const std::wstring& path, uint64_t expectedSize, std::string& outHex) {
    HANDLE hFile = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (hFile == INVALID_HANDLE_VALUE) return false;

    LARGE_INTEGER fileSize{};
    bool sizeMatch = GetFileSizeEx(hFile, &fileSize) && static_cast<uint64_t>(fileSize.QuadPart) == expectedSize;
    if (!sizeMatch) {
        CloseHandle(hFile);
        return false;
    }

    BCRYPT_ALG_HANDLE hAlg = nullptr;
    BCRYPT_HASH_HANDLE hHash = nullptr;
    DWORD hashLen = 0;
    DWORD unused = 0;
    bool ok = false;
    std::vector<uint8_t> buf(256 * 1024);

    if (BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) goto cleanup;
    if (BCryptGetProperty(hAlg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hashLen), sizeof(hashLen), &unused, 0) != 0) goto cleanup;
    if (BCryptCreateHash(hAlg, &hHash, nullptr, 0, nullptr, 0, 0) != 0) goto cleanup;

    while (true) {
        DWORD readBytes = 0;
        if (!ReadFile(hFile, buf.data(), static_cast<DWORD>(buf.size()), &readBytes, nullptr)) goto cleanup;
        if (readBytes == 0) break;
        if (BCryptHashData(hHash, buf.data(), readBytes, 0) != 0) goto cleanup;
    }

    {
        std::vector<uint8_t> digest(hashLen);
        if (BCryptFinishHash(hHash, digest.data(), hashLen, 0) != 0) goto cleanup;
        outHex = BytesToHexLower(digest.data(), digest.size());
        ok = true;
    }

cleanup:
    if (hHash) BCryptDestroyHash(hHash);
    if (hAlg) BCryptCloseAlgorithmProvider(hAlg, 0);
    CloseHandle(hFile);
    return ok;
}

bool EnsureDirectoryRecursive(const std::wstring& dir) {
    if (dir.empty()) return false;
    int res = SHCreateDirectoryExW(nullptr, dir.c_str(), nullptr);
    return res == ERROR_SUCCESS || res == ERROR_ALREADY_EXISTS || res == ERROR_FILE_EXISTS;
}

std::wstring GetLocalAppDataRoot() {
    PWSTR known = nullptr;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &known)) && known != nullptr) {
        std::wstring result(known);
        CoTaskMemFree(known);
        return result;
    }
    wchar_t buf[MAX_PATH]{};
    DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", buf, MAX_PATH);
    if (n > 0 && n < MAX_PATH) return buf;
    return L"C:\\ProgramData";
}

bool CheckDotNet8InRegKey(HKEY hive, const wchar_t* subKey, REGSAM samFlags, std::wstring& outVersion) {
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(hive, subKey, 0, KEY_READ | samFlags, &hKey) != ERROR_SUCCESS) return false;

    DWORD valueCount = 0;
    DWORD maxValueNameLen = 0;
    if (RegQueryInfoKeyW(hKey, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, &valueCount, &maxValueNameLen, nullptr, nullptr, nullptr) == ERROR_SUCCESS) {
        std::vector<wchar_t> nameBuf(maxValueNameLen + 2);
        for (DWORD i = 0; i < valueCount; ++i) {
            DWORD len = maxValueNameLen + 1;
            if (RegEnumValueW(hKey, i, nameBuf.data(), &len, nullptr, nullptr, nullptr, nullptr) == ERROR_SUCCESS) {
                std::wstring valName(nameBuf.data(), len);
                if (valName.rfind(L"8.", 0) == 0) {
                    if (outVersion.empty() || valName > outVersion) outVersion = valName;
                }
            }
        }
    }
    RegCloseKey(hKey);
    return !outVersion.empty();
}

bool CheckDotNet8InFolder(const std::wstring& rootDir, std::wstring& outVersion) {
    std::wstring search = rootDir + L"\\shared\\Microsoft.WindowsDesktop.App\\8.*";
    WIN32_FIND_DATAW fd{};
    HANDLE hFind = FindFirstFileW(search.c_str(), &fd);
    if (hFind == INVALID_HANDLE_VALUE) return false;
    do {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
            std::wstring candidate = fd.cFileName;
            std::wstring probeDll = rootDir + L"\\shared\\Microsoft.WindowsDesktop.App\\" + candidate + L"\\WindowsBase.dll";
            DWORD attr = GetFileAttributesW(probeDll.c_str());
            if (attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) == 0) {
                if (outVersion.empty() || candidate > outVersion) outVersion = candidate;
            }
        }
    } while (FindNextFileW(hFind, &fd));
    FindClose(hFind);
    return !outVersion.empty();
}

bool FindDotNetDesktop8(std::wstring& outVersion) {
    outVersion.clear();
    CheckDotNet8InRegKey(HKEY_LOCAL_MACHINE, L"SOFTWARE\\WOW6432Node\\dotnet\\Setup\\InstalledVersions\\x64\\sharedfx\\Microsoft.WindowsDesktop.App", 0, outVersion);
    if (outVersion.empty())
        CheckDotNet8InRegKey(HKEY_LOCAL_MACHINE, L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64\\sharedfx\\Microsoft.WindowsDesktop.App", KEY_WOW64_64KEY, outVersion);
    if (!outVersion.empty()) return true;

    wchar_t pf[MAX_PATH]{};
    DWORD n = GetEnvironmentVariableW(L"ProgramFiles", pf, MAX_PATH);
    if (n > 0 && n < MAX_PATH && CheckDotNet8InFolder(std::wstring(pf) + L"\\dotnet", outVersion)) return true;

    wchar_t root[MAX_PATH]{};
    n = GetEnvironmentVariableW(L"DOTNET_ROOT", root, MAX_PATH);
    if (n > 0 && n < MAX_PATH && CheckDotNet8InFolder(root, outVersion)) return true;
    return false;
}

bool ReadRegStringValue(HKEY hive, const wchar_t* subKey, REGSAM samFlags, const wchar_t* valueName, std::wstring& out) {
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(hive, subKey, 0, KEY_READ | samFlags, &hKey) != ERROR_SUCCESS) return false;
    wchar_t buf[256]{};
    DWORD cb = sizeof(buf);
    DWORD type = 0;
    bool ok = RegQueryValueExW(hKey, valueName, nullptr, &type, reinterpret_cast<LPBYTE>(buf), &cb) == ERROR_SUCCESS
        && (type == REG_SZ || type == REG_EXPAND_SZ) && cb >= sizeof(wchar_t);
    RegCloseKey(hKey);
    if (!ok) return false;
    out.assign(buf);
    return !out.empty() && out != L"0.0.0.0";
}

bool FindWebView2Runtime(std::wstring& outVersion) {
    outVersion.clear();
    std::wstring path1 = std::wstring(L"SOFTWARE\\WOW6432Node\\Microsoft\\EdgeUpdate\\Clients\\") + kEdgeUpdateClientGuid;
    std::wstring path2 = std::wstring(L"SOFTWARE\\Microsoft\\EdgeUpdate\\Clients\\") + kEdgeUpdateClientGuid;
    std::wstring path3 = std::wstring(L"Software\\Microsoft\\EdgeUpdate\\Clients\\") + kEdgeUpdateClientGuid;

    if (ReadRegStringValue(HKEY_LOCAL_MACHINE, path1.c_str(), 0, L"pv", outVersion)) return true;
    if (ReadRegStringValue(HKEY_LOCAL_MACHINE, path2.c_str(), KEY_WOW64_64KEY, L"pv", outVersion)) return true;
    if (ReadRegStringValue(HKEY_CURRENT_USER, path3.c_str(), 0, L"pv", outVersion)) return true;
    return false;
}

bool VerifyMicrosoftAuthenticode(const std::wstring& filePath, std::wstring& outError) {
    WINTRUST_FILE_INFO fileInfo{};
    fileInfo.cbStruct = sizeof(fileInfo);
    fileInfo.pcwszFilePath = filePath.c_str();

    GUID actionGuid = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    WINTRUST_DATA winTrust{};
    winTrust.cbStruct = sizeof(winTrust);
    winTrust.dwUIChoice = WTD_UI_NONE;
    winTrust.fdwRevocationChecks = WTD_REVOKE_NONE;
    winTrust.dwUnionChoice = WTD_CHOICE_FILE;
    winTrust.pFile = &fileInfo;
    winTrust.dwStateAction = WTD_STATEACTION_VERIFY;
    winTrust.dwProvFlags = WTD_REVOCATION_CHECK_CHAIN;

    LONG trustStatus = WinVerifyTrust(reinterpret_cast<HWND>(INVALID_HANDLE_VALUE), &actionGuid, &winTrust);
    winTrust.dwStateAction = WTD_STATEACTION_CLOSE;
    WinVerifyTrust(reinterpret_cast<HWND>(INVALID_HANDLE_VALUE), &actionGuid, &winTrust);

    if (trustStatus != ERROR_SUCCESS) {
        outError = L"数字签名校验失败（WinVerifyTrust=" + FormatWin32Error(static_cast<DWORD>(trustStatus)) + L"）。";
        return false;
    }

    DWORD encoding = 0, contentType = 0, formatType = 0;
    HCERTSTORE hStore = nullptr;
    HCRYPTMSG hMsg = nullptr;
    bool publisherValid = false;
    if (CryptQueryObject(
            CERT_QUERY_OBJECT_FILE,
            filePath.c_str(),
            CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED_EMBED,
            CERT_QUERY_FORMAT_FLAG_BINARY,
            0,
            &encoding,
            &contentType,
            &formatType,
            &hStore,
            &hMsg,
            nullptr)) {
        DWORD signerInfoSize = 0;
        if (CryptMsgGetParam(hMsg, CMSG_SIGNER_INFO_PARAM, 0, nullptr, &signerInfoSize) && signerInfoSize > 0) {
            std::vector<uint8_t> signerBuf(signerInfoSize);
            auto* pSignerInfo = reinterpret_cast<CMSG_SIGNER_INFO*>(signerBuf.data());
            if (CryptMsgGetParam(hMsg, CMSG_SIGNER_INFO_PARAM, 0, pSignerInfo, &signerInfoSize)) {
                CERT_INFO certInfo{};
                certInfo.Issuer = pSignerInfo->Issuer;
                certInfo.SerialNumber = pSignerInfo->SerialNumber;
                PCCERT_CONTEXT pCert = CertFindCertificateInStore(
                    hStore,
                    X509_ASN_ENCODING | PKCS_7_ASN_ENCODING,
                    0,
                    CERT_FIND_SUBJECT_CERT,
                    &certInfo,
                    nullptr);
                if (pCert) {
                    wchar_t subjectName[512]{};
                    if (CertGetNameStringW(pCert, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, nullptr, subjectName, 512) > 1) {
                        std::wstring lower = ToLower(subjectName);
                        if (lower.find(L"microsoft corporation") != std::wstring::npos || lower.find(L"microsoft windows") != std::wstring::npos) {
                            publisherValid = true;
                        } else {
                            outError = std::wstring(L"签名颁发者不是 Microsoft Corporation：") + subjectName;
                        }
                    }
                    CertFreeCertificateContext(pCert);
                }
            }
        }
        if (hMsg) CryptMsgClose(hMsg);
        if (hStore) CertCloseStore(hStore, 0);
    }

    if (!publisherValid && outError.empty()) {
        outError = L"无法确认微软发布者证书信息。";
    }
    return publisherValid;
}

void PostProgressUpdate(UiState* ui, const std::wstring& title, const std::wstring& subtitle, const std::wstring& detail, int percent, bool canCancel = true) {
    if (!ui || !ui->hwnd) return;
    EnterCriticalSection(&ui->lock);
    ui->pendingTitle = title;
    ui->pendingSubtitle = subtitle;
    ui->pendingDetail = detail;
    ui->pendingPercent = percent;
    LeaveCriticalSection(&ui->lock);
    PostMessageW(ui->hwnd, WM_APP_PROGRESS, canCancel ? 1 : 0, 0);
}

bool IsTrustedDownloadHost(const std::wstring& host, const std::wstring& extraAllowedHost = L"") {
    auto h = ToLower(host);
    if (!extraAllowedHost.empty() && h == ToLower(extraAllowedHost)) return true;
    static const wchar_t* const kAllowed[] = {
        L"aka.ms",
        L"go.microsoft.com",
        L"builds.dotnet.microsoft.com",
        L"dotnetcli.azureedge.net",
        L"dotnetbuilds.azureedge.net",
        L"download.visualstudio.microsoft.com",
        L"msedge.sf.dl.delivery.mp.microsoft.com",
        L"msedge.b.tlu.dl.delivery.mp.microsoft.com",
        L"msedge.f.tlu.dl.delivery.mp.microsoft.com"
    };
    for (const auto* item : kAllowed) {
        if (h == item) return true;
    }
    return false;
}

std::wstring Utf8ToWide(const std::string& utf8) {
    if (utf8.empty()) return {};
    int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring out(needed, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), out.data(), needed);
    return out;
}

bool IsLoopbackHost(const std::wstring& host) {
    auto h = ToLower(host);
    return h == L"127.0.0.1" || h == L"localhost" || h == L"::1" || h == L"[::1]";
}

std::wstring ResolveBootstrapManifestUrl() {
    wchar_t buf[2048]{};
    DWORD n = GetEnvironmentVariableW(L"EMBEDDESK_PREREQ_MANIFEST_URL", buf, 2048);
    if (n > 0 && n < 2048) {
        std::wstring env(buf);
        auto lower = ToLower(env);
        if (lower == L"none" || lower == L"disabled") return {};
        return env;
    }
    return PREREQ_MANIFEST_URL_W;
}

struct CdnManifestAsset {
    std::wstring url;
    std::wstring allowedHost;
    std::wstring fileName;
    std::string sha256;
    uint64_t expectedSize = 0;
};

bool ExtractJsonSectionObject(const std::string& json, const char* key, std::string& outObj) {
    std::string pat = std::string("\"") + key + "\"";
    size_t pos = json.find(pat);
    if (pos == std::string::npos) return false;
    pos = json.find(':', pos + pat.size());
    if (pos == std::string::npos) return false;
    pos = json.find_first_not_of(" \t\r\n", pos + 1);
    if (pos == std::string::npos || json[pos] != '{') return false;

    int depth = 0;
    bool inStr = false;
    bool escaped = false;
    for (size_t i = pos; i < json.size(); ++i) {
        char c = json[i];
        if (inStr) {
            if (escaped) {
                escaped = false;
            } else if (c == '\\') {
                escaped = true;
            } else if (c == '"') {
                inStr = false;
            }
            continue;
        }
        if (c == '"') {
            inStr = true;
        } else if (c == '{') {
            ++depth;
        } else if (c == '}') {
            --depth;
            if (depth == 0) {
                outObj = json.substr(pos, i - pos + 1);
                return true;
            }
        }
    }
    return false;
}

bool ExtractJsonStringField(const std::string& obj, const char* key, std::string& outVal) {
    std::string pat = std::string("\"") + key + "\"";
    size_t pos = 0;
    while (true) {
        pos = obj.find(pat, pos);
        if (pos == std::string::npos) return false;
        size_t after = obj.find_first_not_of(" \t\r\n", pos + pat.size());
        if (after != std::string::npos && obj[after] == ':') {
            pos = after + 1;
            break;
        }
        pos += pat.size();
    }
    pos = obj.find_first_not_of(" \t\r\n", pos);
    if (pos == std::string::npos || obj[pos] != '"') return false;
    ++pos;
    std::string res;
    while (pos < obj.size()) {
        char c = obj[pos++];
        if (c == '\\' && pos < obj.size()) {
            char next = obj[pos++];
            if (next == '"' || next == '\\' || next == '/') res.push_back(next);
            else if (next == 'n') res.push_back('\n');
            else if (next == 'r') res.push_back('\r');
            else if (next == 't') res.push_back('\t');
            else res.push_back(next);
        } else if (c == '"') {
            outVal = res;
            return true;
        } else {
            res.push_back(c);
        }
    }
    return false;
}

bool ExtractJsonUInt64Field(const std::string& obj, const char* key, uint64_t& outVal) {
    std::string pat = std::string("\"") + key + "\"";
    size_t pos = obj.find(pat);
    if (pos == std::string::npos) return false;
    pos = obj.find(':', pos + pat.size());
    if (pos == std::string::npos) return false;
    pos = obj.find_first_not_of(" \t\r\n", pos + 1);
    if (pos == std::string::npos || obj[pos] < '0' || obj[pos] > '9') return false;
    outVal = _strtoui64(obj.c_str() + pos, nullptr, 10);
    return true;
}

std::wstring TrimWide(std::wstring s) {
    while (!s.empty() && (s.front() == L' ' || s.front() == L'\t' || s.front() == L'\r' || s.front() == L'\n')) s.erase(s.begin());
    while (!s.empty() && (s.back() == L' ' || s.back() == L'\t' || s.back() == L'\r' || s.back() == L'\n')) s.pop_back();
    return s;
}

bool ResolveManifestAssetUrl(const std::wstring& manifestUrl, const std::wstring& rawInput, std::wstring& outResolved, std::wstring& outHost) {
    std::wstring raw = TrimWide(rawInput);
    if (raw.empty() || raw.rfind(L"//", 0) == 0) return false;

    URL_COMPONENTS manUc{};
    wchar_t manHost[256]{};
    wchar_t manPath[2048]{};
    manUc.dwStructSize = sizeof(manUc);
    manUc.lpszHostName = manHost;
    manUc.dwHostNameLength = 256;
    manUc.lpszUrlPath = manPath;
    manUc.dwUrlPathLength = 2048;
    if (!WinHttpCrackUrl(manifestUrl.c_str(), 0, 0, &manUc)) return false;

    if (raw.find(L"://") != std::wstring::npos) {
        URL_COMPONENTS absUc{};
        wchar_t absHost[256]{};
        absUc.dwStructSize = sizeof(absUc);
        absUc.lpszHostName = absHost;
        absUc.dwHostNameLength = 256;
        if (!WinHttpCrackUrl(raw.c_str(), 0, 0, &absUc)) return false;
        if (absUc.nScheme != INTERNET_SCHEME_HTTPS && !(absUc.nScheme == INTERNET_SCHEME_HTTP && IsLoopbackHost(absHost))) return false;
        if (!IsTrustedDownloadHost(absHost, manHost)) return false;
        outResolved = raw;
        outHost = absHost;
        return true;
    }

    // Relative path against manifestUrl's directory
    if (raw.find(L"..") != std::wstring::npos) return false;
    while (raw.rfind(L"./", 0) == 0) raw.erase(0, 2);
    if (raw.empty()) return false;

    size_t qpos = manifestUrl.find_first_of(L"?#");
    std::wstring cleanManifest = (qpos == std::wstring::npos) ? manifestUrl : manifestUrl.substr(0, qpos);
    size_t slashPos = cleanManifest.rfind(L'/');
    if (slashPos == std::wstring::npos) return false;
    std::wstring baseDir = cleanManifest.substr(0, slashPos + 1);
    if (raw.front() == L'/') {
        size_t schemeEnd = cleanManifest.find(L"://");
        size_t hostEnd = (schemeEnd != std::wstring::npos) ? cleanManifest.find(L'/', schemeEnd + 3) : std::wstring::npos;
        if (hostEnd == std::wstring::npos) return false;
        outResolved = cleanManifest.substr(0, hostEnd) + raw;
    } else {
        outResolved = baseDir + raw;
    }
    outHost = manHost;
    return true;
}

bool TryParseManifestAsset(const std::string& json, const std::wstring& manifestUrl, const char* sectionKey, const wchar_t* fallbackFileName, CdnManifestAsset& out) {
    std::string obj;
    if (!ExtractJsonSectionObject(json, sectionKey, obj)) return false;

    std::string status;
    if (ExtractJsonStringField(obj, "status", status) && ToLower(Utf8ToWide(status)).rfind(L"pending", 0) == 0) {
        return false;
    }

    std::string rawUrl;
    if (!ExtractJsonStringField(obj, "url", rawUrl) || rawUrl.empty()) return false;
    if (!ResolveManifestAssetUrl(manifestUrl, Utf8ToWide(rawUrl), out.url, out.allowedHost)) return false;

    std::string fileUtf8;
    if (ExtractJsonStringField(obj, "fileName", fileUtf8) && !fileUtf8.empty()) {
        out.fileName = Utf8ToWide(fileUtf8);
    } else {
        size_t slash = out.url.rfind(L'/');
        out.fileName = (slash != std::wstring::npos && slash + 1 < out.url.size()) ? out.url.substr(slash + 1) : fallbackFileName;
    }

    std::string shaRaw;
    if (ExtractJsonStringField(obj, "sha256", shaRaw) && !shaRaw.empty()) {
        std::string hex;
        for (char c : shaRaw) {
            if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')) hex.push_back(c);
            else if (c >= 'A' && c <= 'F') hex.push_back(static_cast<char>(c - 'A' + 'a'));
        }
        if (hex.rfind("sha256", 0) == 0 && hex.size() == 70) hex = hex.substr(6);
        if (hex.size() != 64) return false;
        out.sha256 = hex;
    }

    ExtractJsonUInt64Field(obj, "size", out.expectedSize);
    return true;
}

bool DownloadBytesHttp(const std::wstring& url, DWORD timeoutMs, std::string& outBody, std::wstring& outError) {
    URL_COMPONENTS uc{};
    wchar_t host[256]{};
    wchar_t path[2048]{};
    uc.dwStructSize = sizeof(uc);
    uc.lpszHostName = host;
    uc.dwHostNameLength = 256;
    uc.lpszUrlPath = path;
    uc.dwUrlPathLength = 2048;
    if (!WinHttpCrackUrl(url.c_str(), 0, 0, &uc)) return false;
    bool isHttps = (uc.nScheme == INTERNET_SCHEME_HTTPS);
    if (!isHttps && !(uc.nScheme == INTERNET_SCHEME_HTTP && IsLoopbackHost(host))) {
        outError = L"仅允许 HTTPS 清单地址。";
        return false;
    }

    HINTERNET hSession = WinHttpOpen(L"EmbedDesk-Bootstrapper/1.0", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSession) hSession = WinHttpOpen(L"EmbedDesk-Bootstrapper/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSession) return false;

    if (isHttps) {
        DWORD secProt = WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_2 | WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_3;
        if (!WinHttpSetOption(hSession, WINHTTP_OPTION_SECURE_PROTOCOLS, &secProt, sizeof(secProt))) {
            secProt = WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_2;
            WinHttpSetOption(hSession, WINHTTP_OPTION_SECURE_PROTOCOLS, &secProt, sizeof(secProt));
        }
    }
    WinHttpSetTimeouts(hSession, timeoutMs, timeoutMs, timeoutMs, timeoutMs);

    HINTERNET hConnect = WinHttpConnect(hSession, host, uc.nPort, 0);
    HINTERNET hRequest = nullptr;
    bool ok = false;
    if (!hConnect) goto cleanup;

    hRequest = WinHttpOpenRequest(hConnect, L"GET", path, nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, isHttps ? WINHTTP_FLAG_SECURE : 0);
    if (!hRequest) goto cleanup;
    if (isHttps) {
        DWORD rp = WINHTTP_OPTION_REDIRECT_POLICY_DISALLOW_HTTPS_TO_HTTP;
        WinHttpSetOption(hRequest, WINHTTP_OPTION_REDIRECT_POLICY, &rp, sizeof(rp));
    }
    WinHttpAddRequestHeaders(hRequest, L"Cache-Control: no-cache\r\nPragma: no-cache\r\n", static_cast<DWORD>(-1L), WINHTTP_ADDREQ_FLAG_ADD);

    if (!WinHttpSendRequest(hRequest, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) ||
        !WinHttpReceiveResponse(hRequest, nullptr)) {
        outError = FormatWin32Error(GetLastError());
        goto cleanup;
    }

    {
        DWORD statusCode = 0, cbStatus = sizeof(statusCode);
        WinHttpQueryHeaders(hRequest, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &cbStatus, WINHTTP_NO_HEADER_INDEX);
        if (statusCode < 200 || statusCode >= 300) goto cleanup;

        std::vector<char> chunk(8192);
        while (outBody.size() < 262144) {
            DWORD avail = 0;
            if (!WinHttpQueryDataAvailable(hRequest, &avail) || avail == 0) break;
            DWORD toRead = avail > static_cast<DWORD>(chunk.size()) ? static_cast<DWORD>(chunk.size()) : avail;
            DWORD read = 0;
            if (!WinHttpReadData(hRequest, chunk.data(), toRead, &read) || read == 0) break;
            outBody.append(chunk.data(), read);
        }
        ok = !outBody.empty();
    }

cleanup:
    if (hRequest) WinHttpCloseHandle(hRequest);
    if (hConnect) WinHttpCloseHandle(hConnect);
    if (hSession) WinHttpCloseHandle(hSession);
    return ok;
}

bool DownloadFileHttps(
    UiState* ui,
    const std::wstring& label,
    const wchar_t* url,
    const std::wstring& targetPath,
    const std::wstring& extraAllowedHost,
    DWORD connectTimeoutMs,
    std::wstring& outError) {
    URL_COMPONENTS uc{};
    wchar_t host[256]{};
    wchar_t path[2048]{};
    uc.dwStructSize = sizeof(uc);
    uc.lpszHostName = host;
    uc.dwHostNameLength = 256;
    uc.lpszUrlPath = path;
    uc.dwUrlPathLength = 2048;

    if (!WinHttpCrackUrl(url, 0, 0, &uc)) {
        outError = L"无效的下载地址。";
        return false;
    }
    bool isHttps = (uc.nScheme == INTERNET_SCHEME_HTTPS);
    if (!isHttps && !(uc.nScheme == INTERNET_SCHEME_HTTP && IsLoopbackHost(host))) {
        outError = L"仅支持 HTTPS 安全下载。";
        return false;
    }

    HINTERNET hSession = WinHttpOpen(L"EmbedDesk-Bootstrapper/1.0", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!hSession) {
        hSession = WinHttpOpen(L"EmbedDesk-Bootstrapper/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    }
    if (!hSession) {
        outError = L"无法初始化 WinHTTP：" + FormatWin32Error(GetLastError());
        return false;
    }

    if (isHttps) {
        DWORD secProt = WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_2 | WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_3;
        if (!WinHttpSetOption(hSession, WINHTTP_OPTION_SECURE_PROTOCOLS, &secProt, sizeof(secProt))) {
            secProt = WINHTTP_FLAG_SECURE_PROTOCOL_TLS1_2;
            WinHttpSetOption(hSession, WINHTTP_OPTION_SECURE_PROTOCOLS, &secProt, sizeof(secProt));
        }
    }

    WinHttpSetTimeouts(hSession, connectTimeoutMs, connectTimeoutMs, connectTimeoutMs, 120000);

    HINTERNET hConnect = WinHttpConnect(hSession, host, uc.nPort, 0);
    HINTERNET hRequest = nullptr;
    HANDLE hFile = INVALID_HANDLE_VALUE;
    std::wstring partPath = targetPath + L".part";
    bool ok = false;

    if (!hConnect) {
        outError = L"无法连接下载服务器：" + FormatWin32Error(GetLastError());
        goto cleanup;
    }

    hRequest = WinHttpOpenRequest(hConnect, L"GET", path, nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, isHttps ? WINHTTP_FLAG_SECURE : 0);
    if (!hRequest) {
        outError = L"创建下载请求失败：" + FormatWin32Error(GetLastError());
        goto cleanup;
    }

    if (isHttps) {
        DWORD redirectPolicy = WINHTTP_OPTION_REDIRECT_POLICY_DISALLOW_HTTPS_TO_HTTP;
        WinHttpSetOption(hRequest, WINHTTP_OPTION_REDIRECT_POLICY, &redirectPolicy, sizeof(redirectPolicy));
    }

    if (!WinHttpSendRequest(hRequest, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) ||
        !WinHttpReceiveResponse(hRequest, nullptr)) {
        outError = L"请求安装包失败：" + FormatWin32Error(GetLastError());
        goto cleanup;
    }

    {
        DWORD statusCode = 0;
        DWORD cbStatus = sizeof(statusCode);
        WinHttpQueryHeaders(hRequest, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX, &statusCode, &cbStatus, WINHTTP_NO_HEADER_INDEX);
        if (statusCode < 200 || statusCode >= 300) {
            wchar_t msg[64]{};
            swprintf_s(msg, L"服务器返回 HTTP 状态 %lu。", static_cast<unsigned long>(statusCode));
            outError = msg;
            goto cleanup;
        }

        wchar_t finalUrl[2048]{};
        DWORD finalLen = sizeof(finalUrl);
        if (WinHttpQueryOption(hRequest, WINHTTP_OPTION_URL, finalUrl, &finalLen)) {
            URL_COMPONENTS finalUc{};
            wchar_t finalHost[256]{};
            finalUc.dwStructSize = sizeof(finalUc);
            finalUc.lpszHostName = finalHost;
            finalUc.dwHostNameLength = 256;
            if (!WinHttpCrackUrl(finalUrl, 0, 0, &finalUc)
                || (finalUc.nScheme != INTERNET_SCHEME_HTTPS && !(finalUc.nScheme == INTERNET_SCHEME_HTTP && IsLoopbackHost(finalHost)))
                || !IsTrustedDownloadHost(finalHost, extraAllowedHost)) {
                outError = std::wstring(L"下载重定向域名不在受信任列表内：") + finalHost;
                goto cleanup;
            }
        }
    }

    {
        uint64_t contentLength = 0;
        wchar_t lenBuf[64]{};
        DWORD cbLen = sizeof(lenBuf);
        if (WinHttpQueryHeaders(hRequest, WINHTTP_QUERY_CONTENT_LENGTH, WINHTTP_HEADER_NAME_BY_INDEX, lenBuf, &cbLen, WINHTTP_NO_HEADER_INDEX)) {
            contentLength = _wcstoui64(lenBuf, nullptr, 10);
        }

        hFile = CreateFileW(partPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hFile == INVALID_HANDLE_VALUE) {
            outError = L"无法创建临时安装包文件：" + FormatWin32Error(GetLastError());
            goto cleanup;
        }

        std::vector<uint8_t> buf(65536);
        uint64_t received = 0;
        ULONGLONG startTick = GetTickCount64();
        ULONGLONG lastTick = startTick;

        while (true) {
            if (ui->cancelRequested.load()) {
                outError = L"用户已取消下载。";
                goto cleanup;
            }

            DWORD avail = 0;
            if (!WinHttpQueryDataAvailable(hRequest, &avail)) {
                outError = L"读取网络数据失败：" + FormatWin32Error(GetLastError());
                goto cleanup;
            }
            if (avail == 0) break;

            DWORD toRead = avail > static_cast<DWORD>(buf.size()) ? static_cast<DWORD>(buf.size()) : avail;
            DWORD bytesRead = 0;
            if (!WinHttpReadData(hRequest, buf.data(), toRead, &bytesRead)) {
                outError = L"下载数据中断：" + FormatWin32Error(GetLastError());
                goto cleanup;
            }
            if (bytesRead == 0) break;

            DWORD written = 0;
            if (!WriteFile(hFile, buf.data(), bytesRead, &written, nullptr) || written != bytesRead) {
                outError = L"写入安装包缓存失败：" + FormatWin32Error(GetLastError());
                goto cleanup;
            }
            received += bytesRead;

            ULONGLONG now = GetTickCount64();
            if (now - lastTick >= 100) {
                lastTick = now;
                int pct = (contentLength > 0) ? static_cast<int>((received * 100ULL) / contentLength) : -1;
                if (pct > 100) pct = 100;
                double elapsedSec = (now > startTick) ? ((now - startTick) / 1000.0) : 0.1;
                if (elapsedSec < 0.1) elapsedSec = 0.1;
                double bps = received / elapsedSec;
                wchar_t speedStr[48]{};
                if (bps >= 1024.0 * 1024.0) {
                    swprintf_s(speedStr, L" · %.1f MB/s", bps / (1024.0 * 1024.0));
                } else if (bps >= 1024.0) {
                    swprintf_s(speedStr, L" · %.0f KB/s", bps / 1024.0);
                }

                wchar_t detail[192]{};
                if (contentLength > 0) {
                    swprintf_s(detail, L"正在下载 %.1f MB / %.1f MB (%d%%)%ls…",
                               received / (1024.0 * 1024.0), contentLength / (1024.0 * 1024.0), pct, speedStr);
                } else {
                    swprintf_s(detail, L"正在下载 %.1f MB%ls…", received / (1024.0 * 1024.0), speedStr);
                }
                PostProgressUpdate(ui, label, L"正在下载微软官方签名安装包…", detail, pct);
            }
        }

        if (contentLength > 0 && received != contentLength) {
            outError = L"下载体积不完整，请重试。";
            goto cleanup;
        }
    }

    CloseHandle(hFile);
    hFile = INVALID_HANDLE_VALUE;

    if (!MoveFileExW(partPath.c_str(), targetPath.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        outError = L"保存安装包失败：" + FormatWin32Error(GetLastError());
        goto cleanup;
    }

    ok = true;

cleanup:
    if (hFile != INVALID_HANDLE_VALUE) CloseHandle(hFile);
    if (!ok) DeleteFileW(partPath.c_str());
    if (hRequest) WinHttpCloseHandle(hRequest);
    if (hConnect) WinHttpCloseHandle(hConnect);
    if (hSession) WinHttpCloseHandle(hSession);
    return ok;
}

bool RunInstallerElevatedAndWait(const std::wstring& exePath, const std::wstring& args, DWORD& outExitCode, std::wstring& outError) {
    std::wstring cmd = L"\"" + exePath + L"\" " + args;
    std::vector<wchar_t> cmdMutable(cmd.begin(), cmd.end());
    cmdMutable.push_back(L'\0');

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(exePath.c_str(), cmdMutable.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
        outError = L"无法启动安装程序：" + FormatWin32Error(GetLastError());
        return false;
    }

    WaitForSingleObject(pi.hProcess, INFINITE);
    GetExitCodeProcess(pi.hProcess, &outExitCode);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return true;
}

bool FindLocalOfflineInstaller(const std::vector<std::wstring>& patterns, std::wstring& outPath) {
    wchar_t selfPath[MAX_PATH]{};
    if (GetModuleFileNameW(nullptr, selfPath, MAX_PATH) == 0) return false;
    std::wstring selfStr(selfPath);
    size_t slash = selfStr.rfind(L'\\');
    if (slash == std::wstring::npos) return false;
    std::wstring exeDir = selfStr.substr(0, slash);

    std::vector<std::wstring> dirs = { exeDir, exeDir + L"\\prereqs" };
    for (const auto& dir : dirs) {
        for (const auto& pat : patterns) {
            std::wstring search = dir + L"\\" + pat;
            WIN32_FIND_DATAW fd{};
            HANDLE hFind = FindFirstFileW(search.c_str(), &fd);
            if (hFind == INVALID_HANDLE_VALUE) continue;
            do {
                if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) continue;
                std::wstring candidate = dir + L"\\" + fd.cFileName;
                std::wstring authErr;
                if (VerifyMicrosoftAuthenticode(candidate, authErr)) {
                    FindClose(hFind);
                    outPath = candidate;
                    return true;
                }
            } while (FindNextFileW(hFind, &fd));
            FindClose(hFind);
        }
    }
    return false;
}

bool AcquireVerifiedInstaller(
    UiState* ui,
    const std::wstring& label,
    const std::wstring& cacheDir,
    const char* manifestSectionKey,
    const std::vector<std::wstring>& offlinePatterns,
    const wchar_t* defaultFileName,
    const wchar_t* officialUrl,
    std::wstring& outPath,
    std::wstring& outError) {
    if (FindLocalOfflineInstaller(offlinePatterns, outPath)) {
        PostProgressUpdate(ui, label, L"检测到旁置离线安装包，已完成微软签名校验…", outPath, 100);
        return true;
    }

    std::wstring manifestUrl = ResolveBootstrapManifestUrl();
    if (!manifestUrl.empty() && !ui->cancelRequested.load()) {
        std::string jsonBody, manErr;
        std::wstring manWideErr;
        CdnManifestAsset cdnAsset{};
        if (DownloadBytesHttp(manifestUrl, 6000, jsonBody, manWideErr)
            && TryParseManifestAsset(jsonBody, manifestUrl, manifestSectionKey, defaultFileName, cdnAsset)) {
            std::wstring cdnPath = cacheDir + L"\\" + cdnAsset.fileName;
            PostProgressUpdate(ui, label, L"正在从镜像 CDN 下载官方安装包…", cdnAsset.url, -1);

            std::wstring dlErr;
            if (DownloadFileHttps(ui, label, cdnAsset.url.c_str(), cdnPath, cdnAsset.allowedHost, 12000, dlErr)) {
                bool hashOk = true;
                if (!cdnAsset.sha256.empty()) {
                    LARGE_INTEGER fsz{};
                    HANDLE hf = CreateFileW(cdnPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
                    uint64_t actualSize = 0;
                    if (hf != INVALID_HANDLE_VALUE && GetFileSizeEx(hf, &fsz)) {
                        actualSize = static_cast<uint64_t>(fsz.QuadPart);
                    }
                    if (hf != INVALID_HANDLE_VALUE) CloseHandle(hf);

                    std::string actualSha;
                    if ((cdnAsset.expectedSize > 0 && actualSize != cdnAsset.expectedSize)
                        || !ComputeFileSha256(cdnPath, actualSize, actualSha)
                        || actualSha != cdnAsset.sha256) {
                        hashOk = false;
                        DeleteFileW(cdnPath.c_str());
                    }
                }
                std::wstring sigErr;
                if (hashOk && VerifyMicrosoftAuthenticode(cdnPath, sigErr)) {
                    outPath = cdnPath;
                    return true;
                }
                DeleteFileW(cdnPath.c_str());
            }
            if (!ui->cancelRequested.load()) {
                PostProgressUpdate(ui, label, L"镜像源暂不可用或校验未通过，正在自动切换官方源…", officialUrl, -1);
            }
        }
    }

    if (ui->cancelRequested.load()) {
        outError = L"用户已取消下载。";
        return false;
    }

    outPath = cacheDir + L"\\" + defaultFileName;
    if (!DownloadFileHttps(ui, label, officialUrl, outPath, L"", 30000, outError)) {
        return false;
    }
    if (ui->cancelRequested.load()) {
        outError = L"用户已取消下载。";
        return false;
    }
    PostProgressUpdate(ui, L"正在校验数字签名", L"正在核验微软 Authenticode 数字签名…", L"", 100);
    if (!VerifyMicrosoftAuthenticode(outPath, outError)) {
        DeleteFileW(outPath.c_str());
        return false;
    }
    return true;
}

void BootstrapWorkerThread(UiState* ui) {
    std::wstring cacheDir = GetLocalAppDataRoot() + L"\\EmbedDesk\\Cache\\Installers";
    EnsureDirectoryRecursive(cacheDir);

    std::wstring err;
    std::wstring ver;
    if (!FindDotNetDesktop8(ver)) {
        std::wstring installerPath;
        bool usePickedLocal = false;
        EnterCriticalSection(&ui->lock);
        if (!ui->selectedLocalInstaller.empty()) {
            installerPath = ui->selectedLocalInstaller;
            ui->selectedLocalInstaller.clear();
            usePickedLocal = true;
        }
        LeaveCriticalSection(&ui->lock);

        if (usePickedLocal) {
            PostProgressUpdate(ui,
                L"正在校验本地 .NET 8 安装包",
                L"正在核验微软 Authenticode 数字签名…",
                installerPath,
                100);
            if (!VerifyMicrosoftAuthenticode(installerPath, err)) {
                ui->installSucceeded = false;
                PostProgressUpdate(ui, L"本地安装包签名校验失败", L"请选择未经修改的微软官方 windowsdesktop-runtime-8*-win-x64.exe。", err, 0);
                PostMessageW(ui->hwnd, WM_APP_FINISHED, 0, 0);
                return;
            }
        } else {
            bool hasMirror = !ResolveBootstrapManifestUrl().empty();
            PostProgressUpdate(ui,
                L"正在配置 .NET 8 Desktop Runtime (x64)",
                L"检测到系统缺少 .NET 8 运行环境，正在自动获取官方安装包…",
                hasMirror ? L"优先尝试预设加速镜像，失败自动切换微软官方源" : L"来源：微软官方源（windowsdesktop-runtime-win-x64.exe）",
                -1);

            if (!AcquireVerifiedInstaller(
                    ui,
                    L"正在配置 .NET 8 Desktop Runtime (x64)",
                    cacheDir,
                    "dotnet8",
                    {L"windowsdesktop-runtime-8.*-win-x64.exe", L"windowsdesktop-runtime-8*-win-x64.exe"},
                    L"windowsdesktop-runtime-8-win-x64.exe",
                    kDotNet8Url,
                    installerPath,
                    err)) {
                ui->installSucceeded = false;
                PostProgressUpdate(
                    ui,
                    L".NET 8 运行环境自动下载失败",
                    L"可重试、打开官方下载页，或点击「选择本地安装包…」导入已准备好的运行库。",
                    err,
                    0);
                PostMessageW(ui->hwnd, WM_APP_FINISHED, 0, 0);
                return;
            }
        }

        PostProgressUpdate(ui, L"正在安装 .NET 8 Desktop Runtime (x64)", L"正在执行微软官方安装程序（无需手动点击）…", L"", -1, false);
        DWORD exitCode = 0;
        if (!RunInstallerElevatedAndWait(installerPath, L"/install /passive /norestart", exitCode, err)) {
            ui->installSucceeded = false;
            PostProgressUpdate(ui, L".NET 8 安装失败", L"无法启动安装程序。", err, 0);
            PostMessageW(ui->hwnd, WM_APP_FINISHED, 0, 0);
            return;
        }

        if (exitCode != 0 && exitCode != 3010 && exitCode != 1638) {
            wchar_t codeMsg[96]{};
            swprintf_s(codeMsg, L"安装程序退出码：%ld (0x%08lX)", static_cast<long>(exitCode), static_cast<unsigned long>(exitCode));
            ui->installSucceeded = false;
            PostProgressUpdate(ui, L".NET 8 安装未完成", L"可重试自动安装或打开官网手动安装。", codeMsg, 0);
            PostMessageW(ui->hwnd, WM_APP_FINISHED, 0, 0);
            return;
        }

        if (!FindDotNetDesktop8(ver)) {
            ui->installSucceeded = false;
            PostProgressUpdate(ui, L"需要重启或检查 .NET 8 状态", L"安装已执行，但暂未检测到 .NET 8 注册表项，请重启后重试。", L"", 100);
            PostMessageW(ui->hwnd, WM_APP_FINISHED, 0, 0);
            return;
        }
    }

    // Best-effort install WebView2 Runtime if also missing right now
    std::wstring wv2Ver;
    if (!FindWebView2Runtime(wv2Ver) && !ui->cancelRequested.load()) {
        std::wstring wv2Path;
        bool hasMirror = !ResolveBootstrapManifestUrl().empty();
        PostProgressUpdate(ui,
            L"正在配置 Microsoft Edge WebView2 运行环境",
            L"检测到系统缺少 WebView2（用于终端与拓扑画布），正在自动获取安装包…",
            hasMirror ? L"优先尝试预设加速镜像，失败自动切换微软官方源" : L"来源：Microsoft Edge WebView2 官方源",
            -1);
        std::wstring wv2Err;
        if (AcquireVerifiedInstaller(
                ui,
                L"正在配置 Microsoft Edge WebView2 运行环境",
                cacheDir,
                "webview2",
                {L"MicrosoftEdgeWebView2RuntimeInstallerX64.exe", L"MicrosoftEdgeWebview2Setup.exe"},
                L"MicrosoftEdgeWebview2Setup.exe",
                kWebView2Url,
                wv2Path,
                wv2Err)) {
            PostProgressUpdate(ui, L"正在安装 WebView2 运行环境", L"请稍候…", L"", -1, false);
            DWORD wv2Code = 0;
            RunInstallerElevatedAndWait(wv2Path, L"/silent /install", wv2Code, wv2Err);
        }
    }

    ui->installSucceeded = true;
    PostProgressUpdate(ui, L"运行环境就绪", L"正在启动 " APP_DISPLAY_NAME_W L"…", L"", 100);
    PostMessageW(ui->hwnd, WM_APP_FINISHED, 1, 0);
}

void ApplyModernControlFontAndTheme(HWND ctrl, HFONT font) {
    SendMessageW(ctrl, WM_SETFONT, reinterpret_cast<WPARAM>(font), TRUE);
    HMODULE ux = LoadLibraryW(L"uxtheme.dll");
    if (ux) {
        using Fn = HRESULT(WINAPI*)(HWND, LPCWSTR, LPCWSTR);
        auto fn = reinterpret_cast<Fn>(GetProcAddress(ux, "SetWindowTheme"));
        if (fn) fn(ctrl, L"DarkMode_Explorer", nullptr);
        FreeLibrary(ux);
    }
}

LRESULT CALLBACK BootstrapWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    auto* ui = reinterpret_cast<UiState*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    switch (msg) {
        case WM_CREATE: {
            auto* cs = reinterpret_cast<CREATESTRUCTW*>(lp);
            ui = reinterpret_cast<UiState*>(cs->lpCreateParams);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(ui));
            ui->hwnd = hwnd;

            BOOL dark = TRUE;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMUTABLE_DARK_MODE, &dark, sizeof(dark));

            UINT dpi = GetDpiForWindow(hwnd);
            auto scale = [dpi](int px) { return MulDiv(px, static_cast<int>(dpi), 96); };

            ui->bgBrush = CreateSolidBrush(RGB(0x1D, 0x22, 0x27));
            ui->surfaceBrush = CreateSolidBrush(RGB(0x25, 0x2B, 0x31));
            ui->titleFont = CreateFontW(-scale(16), 0, 0, 0, FW_SEMIBOLD, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Microsoft YaHei UI");
            ui->bodyFont = CreateFontW(-scale(13), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE, DEFAULT_CHARSET, 0, 0, CLEARTYPE_QUALITY, 0, L"Microsoft YaHei UI");

            int pad = scale(22);
            int width = scale(520) - pad * 2;
            ui->titleLabel = CreateWindowW(L"STATIC", L"正在检查运行环境…", WS_CHILD | WS_VISIBLE, pad, scale(20), width, scale(24), hwnd, reinterpret_cast<HMENU>(IDC_TITLE_LABEL), nullptr, nullptr);
            SendMessageW(ui->titleLabel, WM_SETFONT, reinterpret_cast<WPARAM>(ui->titleFont), TRUE);

            ui->subtitleLabel = CreateWindowW(L"STATIC", L"", WS_CHILD | WS_VISIBLE, pad, scale(50), width, scale(38), hwnd, reinterpret_cast<HMENU>(IDC_SUBTITLE_LABEL), nullptr, nullptr);
            SendMessageW(ui->subtitleLabel, WM_SETFONT, reinterpret_cast<WPARAM>(ui->bodyFont), TRUE);

            ui->progressBar = CreateWindowExW(0, PROGRESS_CLASSW, nullptr, WS_CHILD | WS_VISIBLE | PBS_MARQUEE, pad, scale(98), width, scale(12), hwnd, reinterpret_cast<HMENU>(IDC_PROGRESS_BAR), nullptr, nullptr);
            SendMessageW(ui->progressBar, PBM_SETMARQUEE, TRUE, 30);

            ui->detailLabel = CreateWindowW(L"STATIC", L"", WS_CHILD | WS_VISIBLE, pad, scale(120), width, scale(42), hwnd, reinterpret_cast<HMENU>(IDC_DETAIL_LABEL), nullptr, nullptr);
            SendMessageW(ui->detailLabel, WM_SETFONT, reinterpret_cast<WPARAM>(ui->bodyFont), TRUE);

            ui->localButton = CreateWindowW(L"BUTTON", L"选择本地安装包…", WS_CHILD | BS_PUSHBUTTON, pad, scale(174), scale(130), scale(32), hwnd, reinterpret_cast<HMENU>(IDC_LOCAL_BUTTON), nullptr, nullptr);
            ApplyModernControlFontAndTheme(ui->localButton, ui->bodyFont);

            ui->manualButton = CreateWindowW(L"BUTTON", L"官方下载页", WS_CHILD | BS_PUSHBUTTON, pad + scale(138), scale(174), scale(96), scale(32), hwnd, reinterpret_cast<HMENU>(IDC_MANUAL_BUTTON), nullptr, nullptr);
            ApplyModernControlFontAndTheme(ui->manualButton, ui->bodyFont);

            ui->retryButton = CreateWindowW(L"BUTTON", L"重试下载", WS_CHILD | BS_DEFPUSHBUTTON, scale(324), scale(174), scale(84), scale(32), hwnd, reinterpret_cast<HMENU>(IDC_RETRY_BUTTON), nullptr, nullptr);
            ApplyModernControlFontAndTheme(ui->retryButton, ui->bodyFont);

            ui->cancelButton = CreateWindowW(L"BUTTON", L"取消", WS_CHILD | WS_VISIBLE | BS_PUSHBUTTON, scale(416), scale(174), scale(82), scale(32), hwnd, reinterpret_cast<HMENU>(IDC_CANCEL_BUTTON), nullptr, nullptr);
            ApplyModernControlFontAndTheme(ui->cancelButton, ui->bodyFont);

            ui->worker = std::thread(BootstrapWorkerThread, ui);
            return 0;
        }
        case WM_CTLCOLORDLG:
            return reinterpret_cast<LRESULT>(ui->bgBrush);
        case WM_CTLCOLORSTATIC: {
            HDC hdc = reinterpret_cast<HDC>(wp);
            HWND hCtrl = reinterpret_cast<HWND>(lp);
            SetBkColor(hdc, RGB(0x1D, 0x22, 0x27));
            SetTextColor(hdc, hCtrl == ui->titleLabel ? RGB(0xE8, 0xED, 0xF0) : RGB(0xB8, 0xC2, 0xCC));
            return reinterpret_cast<LRESULT>(ui->bgBrush);
        }
        case WM_APP_PROGRESS: {
            std::wstring t, s, d;
            int pct = -1;
            EnterCriticalSection(&ui->lock);
            t = ui->pendingTitle;
            s = ui->pendingSubtitle;
            d = ui->pendingDetail;
            pct = ui->pendingPercent;
            LeaveCriticalSection(&ui->lock);

            SetWindowTextW(ui->titleLabel, t.c_str());
            SetWindowTextW(ui->subtitleLabel, s.c_str());
            SetWindowTextW(ui->detailLabel, d.c_str());
            if (!ui->completed.load() && !ui->cancelRequested.load()) {
                EnableWindow(ui->cancelButton, wp != 0 ? TRUE : FALSE);
            }

            LONG style = GetWindowLongW(ui->progressBar, GWL_STYLE);
            if (pct < 0) {
                if ((style & PBS_MARQUEE) == 0) {
                    SetWindowLongW(ui->progressBar, GWL_STYLE, style | PBS_MARQUEE);
                    SendMessageW(ui->progressBar, PBM_SETMARQUEE, TRUE, 30);
                }
            } else {
                if ((style & PBS_MARQUEE) != 0) {
                    SendMessageW(ui->progressBar, PBM_SETMARQUEE, FALSE, 0);
                    SetWindowLongW(ui->progressBar, GWL_STYLE, style & ~PBS_MARQUEE);
                }
                SendMessageW(ui->progressBar, PBM_SETPOS, static_cast<WPARAM>(pct), 0);
            }
            return 0;
        }
        case WM_APP_FINISHED: {
            ui->completed.store(true);
            if (ui->worker.joinable()) ui->worker.join();

            if (wp == 1 && ui->installSucceeded) {
                ui->launchOnClose = true;
                DestroyWindow(hwnd);
                return 0;
            }

            ShowWindow(ui->localButton, SW_SHOW);
            ShowWindow(ui->retryButton, SW_SHOW);
            ShowWindow(ui->manualButton, SW_SHOW);
            SetWindowTextW(ui->cancelButton, L"退出");
            EnableWindow(ui->cancelButton, TRUE);
            return 0;
        }
        case WM_COMMAND: {
            int id = LOWORD(wp);
            if (id == IDC_CANCEL_BUTTON) {
                if (!ui->completed.load()) {
                    ui->cancelRequested.store(true);
                    EnableWindow(ui->cancelButton, FALSE);
                    SetWindowTextW(ui->cancelButton, L"正在取消…");
                } else {
                    DestroyWindow(hwnd);
                }
                return 0;
            }
            if (id == IDC_RETRY_BUTTON && ui->completed.load()) {
                ui->cancelRequested.store(false);
                ui->completed.store(false);
                ShowWindow(ui->localButton, SW_HIDE);
                ShowWindow(ui->retryButton, SW_HIDE);
                ShowWindow(ui->manualButton, SW_HIDE);
                SetWindowTextW(ui->cancelButton, L"取消");
                EnableWindow(ui->cancelButton, TRUE);
                ui->worker = std::thread(BootstrapWorkerThread, ui);
                return 0;
            }
            if (id == IDC_LOCAL_BUTTON && ui->completed.load()) {
                wchar_t fileBuf[MAX_PATH]{};
                OPENFILENAMEW ofn{};
                ofn.lStructSize = sizeof(ofn);
                ofn.hwndOwner = hwnd;
                ofn.lpstrFilter = L"微软官方安装包 (*.exe)\0*.exe\0所有文件 (*.*)\0*.*\0";
                ofn.lpstrFile = fileBuf;
                ofn.nMaxFile = MAX_PATH;
                ofn.lpstrTitle = L"选择已下载的 windowsdesktop-runtime-8-win-x64.exe";
                ofn.Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR;
                if (GetOpenFileNameW(&ofn)) {
                    EnterCriticalSection(&ui->lock);
                    ui->selectedLocalInstaller = fileBuf;
                    LeaveCriticalSection(&ui->lock);
                    ui->cancelRequested.store(false);
                    ui->completed.store(false);
                    ShowWindow(ui->localButton, SW_HIDE);
                    ShowWindow(ui->retryButton, SW_HIDE);
                    ShowWindow(ui->manualButton, SW_HIDE);
                    SetWindowTextW(ui->cancelButton, L"取消");
                    EnableWindow(ui->cancelButton, FALSE);
                    ui->worker = std::thread(BootstrapWorkerThread, ui);
                }
                return 0;
            }
            if (id == IDC_MANUAL_BUTTON) {
                ShellExecuteW(hwnd, L"open", kDotNet8ManualUrl, nullptr, nullptr, SW_SHOWNORMAL);
                return 0;
            }
            break;
        }
        case WM_CLOSE:
            if (!ui->completed.load()) {
                ui->cancelRequested.store(true);
                return 0;
            }
            DestroyWindow(hwnd);
            return 0;
        case WM_DESTROY:
            if (ui) {
                ui->cancelRequested.store(true);
                if (ui->worker.joinable()) ui->worker.join();
                if (ui->titleFont) DeleteObject(ui->titleFont);
                if (ui->bodyFont) DeleteObject(ui->bodyFont);
                if (ui->bgBrush) DeleteObject(ui->bgBrush);
                if (ui->surfaceBrush) DeleteObject(ui->surfaceBrush);
            }
            PostQuitMessage(0);
            return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

bool EnsureDotNet8Ui(HINSTANCE hInst) {
    INITCOMMONCONTROLSEX icc{sizeof(icc), ICC_PROGRESS_CLASS};
    InitCommonControlsEx(&icc);

    UiState ui{};
    InitializeCriticalSection(&ui.lock);

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = BootstrapWndProc;
    wc.hInstance = hInst;
    wc.hIcon = LoadIconW(hInst, MAKEINTRESOURCEW(IDR_MAINICON));
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.lpszClassName = L"EmbedDeskBootstrapWindow";
    RegisterClassExW(&wc);

    int w = 520;
    int h = 258;
    int sx = GetSystemMetrics(SM_CXSCREEN);
    int sy = GetSystemMetrics(SM_CYSCREEN);
    HWND hwnd = CreateWindowExW(
        WS_EX_APPWINDOW,
        wc.lpszClassName,
        APP_DISPLAY_NAME_W L" 运行环境初始化",
        WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU,
        (sx - w) / 2,
        (sy - h) / 2,
        w,
        h,
        nullptr,
        nullptr,
        hInst,
        &ui);

    if (!hwnd) {
        DeleteCriticalSection(&ui.lock);
        return false;
    }

    UINT dpi = GetDpiForWindow(hwnd);
    SetWindowPos(hwnd, nullptr, (sx - MulDiv(520, static_cast<int>(dpi), 96)) / 2,
                 (sy - MulDiv(258, static_cast<int>(dpi), 96)) / 2,
                 MulDiv(520, static_cast<int>(dpi), 96),
                 MulDiv(258, static_cast<int>(dpi), 96),
                 SWP_NOZORDER);
    ShowWindow(hwnd, SW_SHOW);
    UpdateWindow(hwnd);

    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }

    bool ok = ui.launchOnClose && ui.installSucceeded;
    DeleteCriticalSection(&ui.lock);
    return ok;
}

void CleanupStaleRuntimeHosts(const std::wstring& runtimeRoot, const std::wstring& keepFolderName) {
    std::wstring search = runtimeRoot + L"\\*";
    WIN32_FIND_DATAW fd{};
    HANDLE hFind = FindFirstFileW(search.c_str(), &fd);
    if (hFind == INVALID_HANDLE_VALUE) return;
    do {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0) continue;
        std::wstring name = fd.cFileName;
        if (name == L"." || name == L".." || ToLower(name) == ToLower(keepFolderName)) continue;
        std::wstring candidateExe = runtimeRoot + L"\\" + name + L"\\" + APP_EXE_NAME_W;
        if (DeleteFileW(candidateExe.c_str()) || GetFileAttributesW(candidateExe.c_str()) == INVALID_FILE_ATTRIBUTES) {
            RemoveDirectoryW((runtimeRoot + L"\\" + name).c_str());
        }
    } while (FindNextFileW(hFind, &fd));
    FindClose(hFind);
}

bool ExtractPayloadToCache(const std::wstring& hostRoot, std::wstring& outTargetExe, std::wstring& outError) {
    ResourceSpan payload{};
    if (!LoadResourceSpan(IDR_PAYLOAD_EXE, payload) || payload.size == 0) {
        outError = L"内置应用程序资源损坏或缺失。";
        return false;
    }

    std::string expectedHex = ReadExpectedPayloadShaHex();
    if (expectedHex.empty() && !ComputeBufferSha256(payload.data, payload.size, expectedHex)) {
        outError = L"无法计算内置应用程序 SHA-256。";
        return false;
    }

    std::wstring folderTag(expectedHex.begin(), expectedHex.begin() + 16);
    std::wstring targetDir = hostRoot + L"\\" + folderTag;
    if (!EnsureDirectoryRecursive(targetDir)) {
        outError = L"无法创建运行缓存目录：" + FormatWin32Error(GetLastError());
        return false;
    }

    outTargetExe = targetDir + L"\\" + APP_EXE_NAME_W;
    std::string existingHex;
    if (ComputeFileSha256(outTargetExe, payload.size, existingHex) && existingHex == expectedHex) {
        CleanupStaleRuntimeHosts(hostRoot, folderTag);
        return true;
    }

    // Verify embedded payload matches resource SHA before writing
    std::string resourceHex;
    if (!ComputeBufferSha256(payload.data, payload.size, resourceHex) || resourceHex != expectedHex) {
        outError = L"内嵌主程序镜像完整性校验失败。";
        return false;
    }

    std::wstring tempExe = outTargetExe + L".tmp";
    HANDLE hOut = CreateFileW(tempExe.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hOut == INVALID_HANDLE_VALUE) {
        outError = L"无法写入运行缓存文件：" + FormatWin32Error(GetLastError());
        return false;
    }

    DWORD offset = 0;
    while (offset < payload.size) {
        DWORD chunk = (payload.size - offset > (4u * 1024u * 1024u)) ? (4u * 1024u * 1024u) : (payload.size - offset);
        DWORD written = 0;
        if (!WriteFile(hOut, payload.data + offset, chunk, &written, nullptr) || written != chunk) {
            DWORD err = GetLastError();
            CloseHandle(hOut);
            DeleteFileW(tempExe.c_str());
            outError = L"写入主程序文件失败：" + FormatWin32Error(err);
            return false;
        }
        offset += chunk;
    }
    CloseHandle(hOut);

    if (!MoveFileExW(tempExe.c_str(), outTargetExe.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        DWORD err = GetLastError();
        DeleteFileW(tempExe.c_str());
        // If another instance already runs and holds the exact file with right size, treat as usable if hash passes.
        if (!(ComputeFileSha256(outTargetExe, payload.size, existingHex) && existingHex == expectedHex)) {
            outError = L"提交主程序文件失败：" + FormatWin32Error(err);
            return false;
        }
    }

    CleanupStaleRuntimeHosts(hostRoot, folderTag);
    return true;
}

std::wstring ExtractRemainingCommandLine(const wchar_t* rawCmd) {
    if (!rawCmd) return {};
    const wchar_t* p = rawCmd;
    while (*p == L' ' || *p == L'\t') ++p;
    if (*p == L'"') {
        ++p;
        while (*p && *p != L'"') ++p;
        if (*p == L'"') ++p;
    } else {
        while (*p && *p != L' ' && *p != L'\t') ++p;
    }
    while (*p == L' ' || *p == L'\t') ++p;
    return p;
}

std::wstring FindArgValue(int argc, LPWSTR* argv, const wchar_t* prefix) {
    size_t plen = wcslen(prefix);
    for (int i = 1; i < argc; ++i) {
        if (_wcsnicmp(argv[i], prefix, plen) == 0) {
            return argv[i] + plen;
        }
    }
    return {};
}

bool HasFlag(int argc, LPWSTR* argv, const wchar_t* flag) {
    for (int i = 1; i < argc; ++i) {
        if (_wcsicmp(argv[i], flag) == 0) return true;
    }
    return false;
}

bool HasPrefixFlag(int argc, LPWSTR* argv, const wchar_t* prefix) {
    size_t plen = wcslen(prefix);
    for (int i = 1; i < argc; ++i) {
        if (_wcsnicmp(argv[i], prefix, plen) == 0) return true;
    }
    return false;
}

int HandleDiagnosticCli(int argc, LPWSTR* argv) {
    if (HasFlag(argc, argv, L"--bootstrap-verify")) {
        ResourceSpan payload{};
        if (!LoadResourceSpan(IDR_PAYLOAD_EXE, payload) || payload.size == 0) return 10;
        std::string expectedHex = ReadExpectedPayloadShaHex();
        std::string actualHex;
        if (expectedHex.empty() || !ComputeBufferSha256(payload.data, payload.size, actualHex) || actualHex != expectedHex) return 11;
        return 0;
    }

    if (HasPrefixFlag(argc, argv, L"--bootstrap-probe")) {
        std::wstring dotNetVer, wv2Ver;
        bool hasDotNet = FindDotNetDesktop8(dotNetVer);
        bool hasWv2 = FindWebView2Runtime(wv2Ver);
        ResourceSpan payload{};
        LoadResourceSpan(IDR_PAYLOAD_EXE, payload);
        std::string expectedHex = ReadExpectedPayloadShaHex();

        std::wstring json = L"{\n"
            L"  \"dotnet8Installed\": " + std::wstring(hasDotNet ? L"true" : L"false") + L",\n"
            L"  \"dotnet8Version\": \"" + dotNetVer + L"\",\n"
            L"  \"webview2Installed\": " + std::wstring(hasWv2 ? L"true" : L"false") + L",\n"
            L"  \"webview2Version\": \"" + wv2Ver + L"\",\n"
            L"  \"cdnManifestUrl\": \"" + ResolveBootstrapManifestUrl() + L"\",\n"
            L"  \"payloadSize\": " + std::to_wstring(payload.size) + L",\n"
            L"  \"payloadSha256\": \"" + std::wstring(expectedHex.begin(), expectedHex.end()) + L"\"\n"
            L"}\n";

        std::wstring outPath = FindArgValue(argc, argv, L"--bootstrap-probe=");
        if (!outPath.empty()) {
            HANDLE hf = CreateFileW(outPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hf != INVALID_HANDLE_VALUE) {
                std::string utf8 = WideToUtf8(json);
                DWORD w = 0;
                WriteFile(hf, utf8.data(), static_cast<DWORD>(utf8.size()), &w, nullptr);
                CloseHandle(hf);
            }
        }
        return hasDotNet ? 0 : 2;
    }

    if (HasPrefixFlag(argc, argv, L"--bootstrap-resolve-manifest=")) {
        std::wstring arg = FindArgValue(argc, argv, L"--bootstrap-resolve-manifest=");
        size_t sep = arg.find(L'|');
        std::wstring manifestUrl = (sep == std::wstring::npos) ? arg : arg.substr(0, sep);
        std::wstring outPath = (sep == std::wstring::npos) ? L"" : arg.substr(sep + 1);
        std::string jsonBody;
        std::wstring dlErr;
        if (!DownloadBytesHttp(manifestUrl, 5000, jsonBody, dlErr)) return 13;

        CdnManifestAsset dn{}, wv{};
        bool hasDn = TryParseManifestAsset(jsonBody, manifestUrl, "dotnet8", L"dotnet8.exe", dn);
        bool hasWv = TryParseManifestAsset(jsonBody, manifestUrl, "webview2", L"webview2.exe", wv);
        if (!outPath.empty()) {
            std::wstring result = L"{\n"
                L"  \"dotnet8Resolved\": \"" + (hasDn ? dn.url : L"") + L"\",\n"
                L"  \"dotnet8Sha256\": \"" + (hasDn ? std::wstring(dn.sha256.begin(), dn.sha256.end()) : L"") + L"\",\n"
                L"  \"webview2Resolved\": \"" + (hasWv ? wv.url : L"") + L"\"\n"
                L"}\n";
            HANDLE hf = CreateFileW(outPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hf != INVALID_HANDLE_VALUE) {
                std::string utf8 = WideToUtf8(result);
                DWORD w = 0;
                WriteFile(hf, utf8.data(), static_cast<DWORD>(utf8.size()), &w, nullptr);
                CloseHandle(hf);
            }
        }
        return hasDn ? 0 : 14;
    }

    if (HasPrefixFlag(argc, argv, L"--bootstrap-extract-only=")) {
        std::wstring targetRoot = FindArgValue(argc, argv, L"--bootstrap-extract-only=");
        std::wstring targetExe, err;
        return ExtractPayloadToCache(targetRoot, targetExe, err) ? 0 : 12;
    }

    return -1;
}

} // namespace

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, PWSTR, int) {
    CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);

    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argv) {
        int diagCode = HandleDiagnosticCli(argc, argv);
        if (diagCode >= 0) {
            LocalFree(argv);
            CoUninitialize();
            return diagCode;
        }
    }

    std::wstring dotNetVer;
    if (!FindDotNetDesktop8(dotNetVer)) {
        if (!EnsureDotNet8Ui(hInst)) {
            if (argv) LocalFree(argv);
            CoUninitialize();
            return 1;
        }
    }

    std::wstring hostRoot = GetLocalAppDataRoot() + L"\\EmbedDesk\\RuntimeHost";
    std::wstring targetExe;
    std::wstring extractErr;
    if (!ExtractPayloadToCache(hostRoot, targetExe, extractErr)) {
        MessageBoxW(nullptr, extractErr.c_str(), APP_DISPLAY_NAME_W L" 启动失败", MB_OK | MB_ICONERROR);
        if (argv) LocalFree(argv);
        CoUninitialize();
        return 1;
    }

    // Preserve outer executable path for child diagnostics if needed
    wchar_t selfPath[MAX_PATH]{};
    if (GetModuleFileNameW(nullptr, selfPath, MAX_PATH) > 0) {
        SetEnvironmentVariableW(L"EMBEDDESK_LAUNCHER_PATH", selfPath);
    }

    bool waitChild = argv && HasFlag(argc, argv, L"--bootstrap-wait");
    std::wstring remArgs = ExtractRemainingCommandLine(GetCommandLineW());
    std::wstring fullCmd = L"\"" + targetExe + L"\"";
    if (!remArgs.empty()) fullCmd += L" " + remArgs;
    std::vector<wchar_t> cmdMutable(fullCmd.begin(), fullCmd.end());
    cmdMutable.push_back(L'\0');

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(targetExe.c_str(), cmdMutable.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
        std::wstring msg = L"启动主程序失败：" + FormatWin32Error(GetLastError());
        MessageBoxW(nullptr, msg.c_str(), APP_DISPLAY_NAME_W L" 启动失败", MB_OK | MB_ICONERROR);
        if (argv) LocalFree(argv);
        CoUninitialize();
        return 1;
    }

    DWORD exitCode = 0;
    if (waitChild) {
        WaitForSingleObject(pi.hProcess, INFINITE);
        GetExitCodeProcess(pi.hProcess, &exitCode);
    } else {
        WaitForInputIdle(pi.hProcess, 500);
    }

    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    if (argv) LocalFree(argv);
    CoUninitialize();
    return static_cast<int>(exitCode);
}
