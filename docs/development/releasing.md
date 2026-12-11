# 发布 Windows EXE

用户默认交付使用 `Compact`：不携带完整 .NET 运行时的 Windows x64 精简单 EXE（约 17.4 MB）。Release 发布时默认通过 [NativeBootstrapper.targets](../../build/NativeBootstrapper.targets) 与 `src/EmbedDesk.Bootstrapper/` 编译约 150 KB 的纯 Win32 C++ 原生引导层并包裹单文件产物；在未安装 `.NET 8 Desktop Runtime (x64)` 的系统上会自动下载并校验微软官方安装包后运行主程序。本地缺少 MSVC 编译工具链时会回退为未包裹版本并输出警告；CI 中传入 `-p:RequireNativeBootstrapper=true` 强制启用，也可传 `-p:WrapWithNativeBootstrapper=false` 关闭。WebView2 与 `usbip-win2` 驱动亦支持在应用内自动下载并校验证书安装。

主分支默认直连微软与 GitHub 官方源，不硬编码个人 CDN 地址；定制分支或内网分发若需优先走自有镜像，可通过 `-p:PrereqManifestUrl=https://.../manifest.json` 构建参数或运行时环境变量 `EMBEDDESK_PREREQ_MANIFEST_URL` 传入清单地址（清单内使用相对路径 `url`，镜像不可用或校验不通过时自动回退官方源；离线场景支持在弹窗点击「选择本地安装包…」或将官方安装包放到程序同级 / `prereqs\` 目录）。可使用 [Prepare-CdnBundle.ps1](../../build/Prepare-CdnBundle.ps1) 生成并校验待上传目录。

## 发布配置

从仓库根目录执行：

```powershell
dotnet publish src/EmbedDesk.App/EmbedDesk.App.csproj -c Release
```

成品位于 `artifacts/release/win-x64/EmbedDesk.App.exe`。终端、图标及许可已嵌入，无需旁置 `Assets`。成品被占用时发布到新的输出目录，不结束用户程序。

明确需要自带 .NET 运行时才追加 `-p:PublishProfile=SingleFile`，输出到 `artifacts/release-self-contained/win-x64/`；该版本仍依赖 WebView2。

两种配置均不裁剪。MCP 使用 `ModelContextProtocol.Core` 与 `HttpListener`，随单文件携带所需托管依赖，不额外要求 ASP.NET Core Runtime。SDK 单文件压缩仅用于自包含版本。Release 另通过 [PackedDependencies.targets](../../build/PackedDependencies.targets) 压缩嵌入完整 BouncyCastle，首次使用 SSH / VNC 时按需加载，增量构建复用版本缓存。排查依赖加载时可以使用 `-p:PackManagedDependencies=false`。

## 验证单文件

先单独发布烟雾程序：

```powershell
dotnet publish tests/EmbedDesk.App.SmokeTests/EmbedDesk.App.SmokeTests.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false -o artifacts/smoke-publish
```

将烟雾 EXE 单独复制到新建的隔离目录，在只有这个 EXE 的目录执行：

```powershell
./EmbedDesk.App.SmokeTests.exe --packaging-check
```

这会检查 WebView2、本地 Shell 和终端嵌入资源。还需要启动实际产品 EXE，确认终端初始化；普通 build 不能代表单文件通过。校验和使用 `Get-FileHash` 生成。

## GitHub Release

[Release 工作流](../../.github/workflows/release.yml) 在推送 `vMAJOR.MINOR.PATCH` 标签时运行，可带预发布后缀；也可手动指定已经存在的标签。它在 Windows x64 执行核心测试并发布精简单 EXE、SHA-256 与许可证说明。

工作流不创建或推送标签，不包含桌面、Go 或硬件验收。版本标签属于发布操作，准备时应核实版本、提交与验证记录。文档站由独立的 [Pages 工作流](../../.github/workflows/docs.yml)发布，不触发 EXE Release。
