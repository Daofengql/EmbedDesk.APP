# 可选的系统虚拟串口

远程串口有两种使用方式，在连接中心的串口映射列点击添加，先选择对端已发布串口，再选择：

- **在本软件内使用**：默认方式，进入串口调试标签，设置参数后连接；不需要虚拟串口驱动。
- **映射为系统虚拟 COM（`usbip-win2`）**：复用全局统一的 `VirtualSerialHub` 一键按需创建或复用 **`usbip-win2`（`usbip2_ude` + Windows 内置 `usbser.sys`）单虚拟 COM**（Windows 10/11 安全启动下可用、免测试签名）。其他 Windows 软件打开映射后的本机 COM，EmbedDesk 通过现有加密设备会话转发远端串口，不会额外建立公网连接。

「连接中心」、「嵌入式工具 → 串口拓扑与虚拟串口」与 MCP 工具共用同一套 `VirtualSerialHub` 与 `IVirtualSerialEndpoint` 抽象，统一登记虚拟 COM 占用关系，避免重复占用；详见 [串口拓扑与虚拟串口](SerialRouter.md)。

同一远端硬件同时只能由一个使用方打开。应用内使用不创建系统设备；选择虚拟 COM 也不会自动安装驱动、修改签名策略或删除现有系统设备。

## 准备驱动

运行「嵌入式工具 → 串口拓扑与虚拟串口」或「连接中心 → 远端串口映射」时，若系统尚未安装 `usbip-win2`，界面会直接提供「自动下载安装驱动」入口：程序从官方 [vadimgrn/usbip-win2 Releases](https://github.com/vadimgrn/usbip-win2/releases) 通过 HTTPS 拉取最新 x64 安装包、校验微软 Authenticode 数字签名并在确认 USB 集线器短暂重连提示后完成静默安装，也可在异常或受限网络下点击浏览器发布页手动安装。系统仍不随单 EXE 内置第三方内核驱动或 `usbip.exe`。

安装后无需手工预建串口对：EmbedDesk 在本机回环随机端口运行纯 C# USB/IP v1.1.1 CDC-ACM 服务端，并由 Windows 内置 `usbser.sys` 按需生成单个或成对虚拟 COM；未检测到驱动时仍可选择应用内使用。

## 使用与生命周期

1. 在连接中心连接对方设备，在串口映射列点击添加。
2. 选择对端已发布的串口，再选择系统虚拟 COM 模式（可选择“自动新建虚拟串口”，或复用「串口拓扑与虚拟串口」中已创建的空闲虚拟 COM）。
3. 保存并启用映射。此时只在本机挂载并打开虚拟 USB CDC-ACM 端点，不打开远端硬件。
4. 用其他软件打开分配到的本机 COM。映射通过 USB CDC-ACM 控制请求实时获取其波特率、数据位、校验、停止位和 DTR / RTS，远端成功打开后开始转发。
5. 外部软件关闭 COM 后释放远端硬件，映射继续等待下一次打开。停用、删除、设备断线或真正退出应用会关闭并释放本机端点（自动新建的临时虚拟 COM 同步卸载）；托盘隐藏继续维持连接。

规则保存公共 COM、虚拟串口标识（`USBIP<序列号>`）和目标服务标识，重启后保持未启用，需要重新连接设备并手动启用。原有 TCP / UDP 规则保持原格式语义。

## 当前实现边界

- 使用纯 .NET USB/IP v1.1.1 服务端与 `usbip2_ude` IOCTL 通信，无需运行外部 `usbip.exe` 或命令行工具。创建系统虚拟 COM 仍依赖独立安装的微软签名 `usbip-win2` 驱动（支持界面内按需一键下载安装，但不在启动应用时静默安装，以免在未确认时触发约 1–2 秒 USB 集线器重置）。
- 波特率、格式和 DTR / RTS 变化通过原有加密设备通道确认后应用，不为参数变化关闭并重开远端硬件；两端需要使用支持 `serial-configure` 的新版 EmbedDesk。
- 首版远端流控为关闭，尚不转发硬件/软件流控、Break、远端 CTS / DSR / DCD / RI、串口错误计数、清空缓冲和全部 Windows 串口 IOCTL。不能据此承诺烧录器或所有串口软件完全兼容。
- 映射侧控制状态与参数变化由桥接泵周期同步（约 20 ms 轮询）并受驱动与网络等待影响；快速开关或瞬时控制线脉冲可能无法重现，也不保证 Windows IOCTL 与数据的精确时序及 Flush / drain 语义，不适合依赖严格复位时序的操作。
- 外部软件的 `CreateFile` 由本机 `usbser.sys` 处理，不能把远端占用错误同步变成本机打开调用失败。远端打开或配置失败会在连接方的映射状态中显示，拉低虚拟 DCD / DSR，释放映射；需处理原因后手动重新启用并重新打开外部 COM。
- 每次外部 COM 打开独立建立有界收发泵，接收队列最多 8 × 8 KiB；队列满时等待接收泵消费，不因短时突发停止映射。关闭或断线先取消生产者与发送额度等待，再等待在途驱动写入完成；重新打开使用新队列，旧回调不能混入。真实驱动写入错误仍会停止映射并显示原因。最多同时启用 16 条虚拟串口映射。现有远端共享资源管理器继续保证实际 COM 的独占。

## 验证

`--device-connections-check` 需先构建 `artifacts/relay-test.exe`，命令见[构建与验证](development/index.md)。以下参数每次单独调用，结果应按实际执行记录；模拟驱动和界面检查不需要安装 `usbip-win2`，`--serial-router-real-usbip-check` 需本机已安装 `usbip-win2`。

```powershell
dotnet build tests/EmbedDesk.App.SmokeTests/EmbedDesk.App.SmokeTests.csproj
dotnet run --no-build --project tests/EmbedDesk.App.SmokeTests -- --virtual-serial-check
dotnet run --no-build --project tests/EmbedDesk.App.SmokeTests -- --serial-router-check
dotnet run --no-build --project tests/EmbedDesk.App.SmokeTests -- --device-connections-check
dotnet run --no-build --project tests/EmbedDesk.App.SmokeTests -- --connection-center-window-check
```

`--virtual-serial-check` 验证统一 `usbip-win2` 端点与 `VirtualSerialBridge` 的按需打开、全部 256 字节值收发、在线配置、超过八帧的突发、慢端背压、双向收发、关闭取消与重开隔离。`--serial-flow-check` 使用环境变量 `EMBEDDESK_TEST_RELAY_URL` 指定独立的测试中继，可选 `EMBEDDESK_TEST_RELAY_ADMISSION_KEY`，验证真实设备协议上的持续小包、大突发、双向碎片回显及断线取消；中继可运行于 Linux 虚拟机，无需启动 Windows 中继进程。界面检查覆盖应用内、缺少驱动及已检测到虚拟串口目标的截图。模拟驱动检查不替代真实 `usbip-win2` 驱动与第三方软件互通，更不替代物理串口或开发板测试。
