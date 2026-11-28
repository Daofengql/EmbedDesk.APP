# EmbedDesk MCP 接入可行性分析与 TODO

> 分析日期：2026-11-28  
> 基线提交：`8606bf8 chore: checkpoint current working tree`  
> 当前阶段：除 RDP 自动化、固件烧录和纯计算外，项目既有特殊操作能力已接入 MCP；本轮自动回归、截图检查、单文件打包和 Release 交付验证已完成，真实对端与硬件验收及专项测试仍待完成

## 实施完成情况（2026-11-29）

- [x] 新增 `EmbedDesk.Mcp`，采用 `ModelContextProtocol.Core` 2.4.0 和回环 `HttpListener`。
- [x] 新增仅回环、Bearer 认证、Host / Origin 校验和能力分组的 MCP 服务。
- [x] 新增设置页「AI / MCP」，令牌保存在 Windows 凭据管理器。
- [x] 串口、TCP/UDP/MQTT、SSH/Telnet 终端、SSH `remote_exec`、远程文件读写和网络诊断工具。
- [x] 新增 `terminal_profiles`、受控 `remote_fs_write_text` / `remote_fs_mkdir`、`probe_tcp_ports` 和 `probe_trace`；普通文件写入默认拒绝覆盖，删除/重命名只在高权限模式开放。
- [x] 托盘右键菜单提供 MCP 快捷启用、启动和停止，复用同一协调器并保留现有调试会话。
- [x] 新增 `EmbedDesk.Harness`，支持 Codex CLI、Claude Code、DSH profile、OpenCode 和 OMP（oh-my-pi）用户级 MCP 配置的一键安装、更新与移除；写盘前备份并保留无关设置。
- [x] VNC 桌面已接入 MCP：原生 PNG 截图、远端像素鼠标/点击/滚轮、键盘、组合键、文本输入和可见桌面标签；RDP 暂未开放。
- [x] iperf3 已接入 MCP：托管 TCP/UDP 客户端测试，以及本地 iperf3 服务端的启动、状态、进度、最后结果和停止。
- [x] 串口、网络和终端使用有界序号流缓冲；SSH 写入返回 `next_sequence`，读取从游标继续。
- [x] 写入 `request_id` 去重、`PORT_BUSY`、`SESSION_CLOSED` 和明确的工具错误。
- [x] MCP 创建的串口/网络/终端标签在 UI 中可见。普通能力提供全选/全不选；高权限模式独立开关、二次确认，并开放串口强制释放、TCP/UDP/串口映射、共享服务修改、Hosts、远程删除/重命名和可移动介质写入/格式化。
- [x] 前序回归通过解决方案构建、16 个核心测试、`--mcp-check`、`--mcp-harness-check`、`--tray-menu-check`、`--connection-center-window-check`、`--app-settings-check`、`--relay-catalog-check` 和文档站构建。
- [x] 通过官方 C# MCP 客户端、本机端到端和托盘快捷开关测试。
- [x] 本轮扩展工具合入后，解决方案与 Smoke 项目构建成功，核心测试 16/16 通过；Debug 下通过 `--mcp-check`、`--mcp-harness-check`、`--app-settings-check` 和 `--connection-center-window-check`。
- [x] 在仅含发布后烟雾测试 EXE 的隔离目录通过 `--packaging-check`、`--mcp-check` 和 `--mcp-harness-check`，确认单文件中的终端资源、MCP 托管依赖和回环监听可用。
- [x] 人工检查最小尺寸 MCP 设置页顶部、滚动到底部及单文件终端截图，关键控件完整显示、无重叠。
- [x] 发布精简单文件 `artifacts/release/win-x64/EmbedDesk.App.exe`（15,486,001 字节），同步同目录 `.exe.sha256` 校验文件；目标系统仍需 .NET 8 Desktop Runtime（x64）及 WebView2 Runtime。
- [ ] 真实 SSH 服务、物理串口、真实第三方 MCP 客户端和开发板验收。
- [x] 新增连接中心控制能力：`device_start`、`device_stop`、`device_approve`、`device_disconnect`，复用现有中继凭据、角色互斥和可见状态。
- [x] 新增共享服务与串口映射能力：`device_service_set`、`device_service_delete`、`device_virtual_serial_pairs`，并将 com0com 串口映射接入 `mapping_set`；这些操作同时要求连接中心控制和高权限模式。
- [x] 新增内网发现、NAT、UPnP 发现和本机系统信息：`net_list_local_ranges`、`net_discover_local`、`net_detect_nat`、`net_discover_upnp`、`system_info`。
- [x] 明确纯计算类能力不进入 MCP：CIDR、HEX/Base64、CRC 等由模型直接完成，避免占用工具位。
- [x] PID 与摄像头已接入 MCP：可见调试标签、结构化 PID 采样/参数控制/CSV、摄像头状态/PNG 帧/寄存器读写。
- [x] S3 已接入 MCP：配置/桶/对象列表、任务化上传与下载、状态轮询、取消和受高权限控制的删除；凭据不从 MCP 参数传入。
- [x] 下载管理器已接入 MCP：应用级共享任务、可见下载窗口、添加/列表/暂停/继续/取消/清理及 `request_id` 重放。
- [x] 局域网文件已接入 MCP：共享服务、UDP 发现、目录浏览和可续传任务化上传/下载。
- [x] SSH 大文件传输已任务化：进度、取消、`request_id` 复用，以及下载临时文件原子发布。
- [x] MQTT 完整配置已接入 MCP：多主题、独立发布主题、QoS、retain、clean session、Keep Alive、MQTT 4/5、TLS CA/客户端证书、遗嘱消息和逐消息主题。
- [x] 远程连接配置、SSH 密钥引用、安全凭据弹窗和 STCP 配置已接入 MCP：`remote_profiles`、`remote_profile_save`、`remote_profile_delete`、`remote_profile_credential_prompt`、`ssh_keys`、`ssh_key_add`、`ssh_key_remove`、`stcp_tunnels`、`stcp_tunnel_save`、`stcp_tunnel_delete`。
- [x] 运行日志、配置导入导出、HTTP/TCP/UDP/MQTT/网络串口/调试预设管理已接入 MCP。
- [x] Hosts 草稿方案 CRUD、导入导出、备份列表和高权限备份恢复已接入 MCP。
- [x] `.edbgtrace` 录制、任务状态、检查、会话历史导出、回放和取消已接入 MCP，录制先写临时文件并原子发布。
- [x] 可见二进制编辑器的打开、状态、分页读取、搜索、覆盖、撤销/重做、原子保存和关闭已接入 MCP。
- [x] 文件型 TLS 密钥、CSR、自签名证书、CA 签发、证书解析和 PKCS#12 导入导出已接入 MCP；私钥内容不进入结构化结果。
- [x] 明确不开放 RDP 自动化、ESP/STM32/C51/CH347 固件烧录、固定盘/系统盘写入及 CIDR/编解码/CRC 等纯计算。
- [ ] 响应体上限、超时/取消和 UI 并发交错专项测试。

验证说明：Debug Smoke 全量重建有 114 个分析器警告，Release 重建也存在分析器警告；构建均为 0 错误，不代表零警告。上述本机模拟、回环与单文件检查不代替真实 SSH、物理串口、开发板或真实第三方 MCP 客户端验收。

## 1. 总体结论

**方向合理，技术可行，建议做，但不建议第一版就“全面开放控制”。**

更准确的产品定位不应该是“给 EmbedDesk 加一个 MCP 插件”，而应该是：

> **EmbedDesk 提供一套本地自动化能力层，MCP 只是这套能力对 AI Agent 的协议适配器。**

这样以后无论是 MCP、HTTP API、命令行还是其他自动化客户端，都可以复用同一套会话、权限和资源管理逻辑。

综合判断：

| 能力 | 可行性 | 主要问题 |
| --- | --- | --- |
| MCP 服务宿主与本地通信 | 高 | 需验证 MCP SDK、单文件发布和 Windows 运行环境 |
| 串口查询、打开、收发、关闭 | 高 | 需要把现有 UI 会话与自动化会话统一 |
| TCP / UDP 客户端与服务端 | 高 | 需要统一会话编号、读取游标和发送互斥 |
| DNS、Ping、TLS、端口检查等 | 中高 | 部分逻辑目前直接写在工具窗口里，需要抽服务 |
| SSH / Telnet 终端控制 | 中高 | 密码不持久化，需设计安全凭据交互；需增加非交互命令执行接口 |
| 远程文件操作 | 中 | 已有 SFTP 基础，但涉及路径、删除、覆盖和权限风险 |
| PID / 摄像头 | 中 | 现有协议基础较好，但会话属于 UI 控件 |
| 连接中心与中继映射 | 中 | 与设备身份、授权和网络暴露相关，必须严格分级 |
| 固件烧录、磁盘写入、Hosts 修改、强制释放串口 | 低，仅适合人工监督 | 风险高，不应成为 AI 可自由调用的普通工具 |

建议表述为：

> **分期实现后可以覆盖大部分调试控制场景；第一版应优先解决串口和 TCP/UDP，因为这些场景最适合从 PowerShell 迁移，风险也相对可控。**

## 2. 当前项目为什么适合接入 MCP

### 2.1 底层能力已经比较接口化

当前项目已经具备几个很适合自动化的基础：

- `src/EmbedDesk.Core/Abstractions/ITransportSession.cs`
- `src/EmbedDesk.Core/Abstractions/ISerialPortService.cs`
- `src/EmbedDesk.Core/Abstractions/IRemoteDebugService.cs`

串口、TCP/UDP、SSH 等能力已经具备：

- `StartAsync` / `ConnectAsync`
- `SendAsync`
- 状态事件
- `CancellationToken`
- `IAsyncDisposable`
- 有界队列和生命周期清理

这对 MCP 很重要，因为 MCP 工具调用本质上就是带取消、超时和结构化结果的服务调用。

### 2.2 应用已经是长时间运行的会话型程序

EmbedDesk 本身不是一次性命令行工具，而是持续管理：

- 多个串口标签
- 多个 TCP/UDP 会话
- SSH 终端
- SFTP 文件面板
- PID / 摄像头连接
- 中继设备和共享端口

这与 MCP 控制面非常匹配：AI 不需要每次重新启动一个 PowerShell 进程，而是可以操作已经存在、可观察、可关闭的会话。

### 2.3 共享串口资源管理器已经存在

当前 `SharedSerialPortService` 和 `MainWindowViewModel` 中的串口占用逻辑，已经处理了：

- 同一物理 COM 不被多个标签重复打开
- 共享预留
- 远端串口和本地串口区别
- 烧录工具与调试标签之间的资源释放

MCP 必须复用这套管理机制。否则 AI 通过另一个入口直接打开 COM，会和 UI 现有会话冲突。

### 2.4 已经考虑了有界缓冲和取消

例如：

- `TerminalBufferViewModel` 限制为 1,000 条 / 4 MiB
- 串口与网络接收使用有界队列
- 会话关闭时等待后台任务退出

这些约束可以继续作为 MCP 数据读取的基础，避免 AI 长时间运行后把内存吃光。

## 3. 当前设计里不能直接“套一层 MCP”的地方

这是可行性分析里最重要的部分：**MCP 协议层不是最大工作量，现有 UI 会话状态才是。**

### 3.1 会话所有权目前在 WPF ViewModel 中

例如：

- `src/EmbedDesk.App/ViewModels/MainWindowViewModel.cs`
- `src/EmbedDesk.App/ViewModels/SerialSessionViewModel.cs`
- `src/EmbedDesk.App/ViewModels/NetworkSessionViewModel.cs`

这些类既负责业务会话，又负责：

- `ObservableCollection`
- WPF Dispatcher
- 标签状态
- UI 命令
- 会话历史
- 发送队列

如果 MCP 直接调用这些 ViewModel，会产生几个问题：

- 后台线程可能触碰 WPF UI 对象
- MCP 和用户同时发送时可能交错
- 用户关闭标签后 MCP 仍持有旧会话
- MCP 绕过 `_serialOwners` 等资源检查

**不能把 MCP 工具直接绑定到窗口或控件事件上。**

### 3.2 当前串口和网络接收没有统一的读取游标

现有终端缓冲区适合显示，但不适合 AI 做可靠读取：

- 没有单调递增的接收序号
- 历史会被裁剪
- 文本表示会丢失二进制信息
- 没有 `after_sequence` 这类分页语义

MCP 需要的是：

```text
session_id + sequence + max_bytes + wait_ms
```

而不是简单地“把当前终端内容全部返回”。

### 3.3 部分网络工具没有抽象为服务

例如 DNS、TLS、NAT、UPnP、部分路由追踪逻辑目前直接由工具窗口创建具体客户端。它们可以复用，但需要先抽出稳定的服务接口，否则 MCP 会依赖窗口实现细节。

### 3.4 SSH 当前没有安全的“无人值守连接”模型

远程连接资料文件不保存密码和私钥口令。当前模型适合人工输入，但不适合 AI 直接发起 SSH 连接。

MCP 不应该接受下面这种参数：

```json
{
  "password": "...",
  "private_key": "..."
}
```

更合理的方式是：

- MCP 只引用已保存的连接配置 `profile_id`
- 需要密码或私钥口令时，由 EmbedDesk 弹出安全输入窗口
- 私钥口令、密码不进入工具参数、工具输出和审计日志
- SSH 未知主机密钥不能由 AI 自动接受

### 3.5 当前远程会话没有独立的执行命令接口

`IRemoteDebugSession` 目前主要面向交互式终端和 SFTP，缺少类似：

```text
ExecuteCommandAsync(command, timeout) -> stdout, stderr, exitCode
```

如果要让 AI 可靠执行 SSH 操作，应该增加一个**独立的非交互命令通道**，而不是让 AI 在 xterm 终端里发送命令再解析屏幕文本。屏幕抓取对 TUI、分页器、进度条和颜色转义都很脆弱。

### 3.6 当前没有单实例机制

如果固定 MCP 端口，而用户启动多个 EmbedDesk 实例，会出现：

- 第一个实例占用端口
- 后续实例 MCP 启动失败
- Agent 到底连接哪个实例不明确

首版可以采用：

- 固定且可配置的回环端口，例如 `127.0.0.1:38471`
- 只允许一个实例启用 MCP
- 端口冲突时在设置页明确显示错误

如果未来需要多实例，再增加动态端口和本地发现文件。

## 4. 推荐的总体架构

建议新增两个逻辑层：

```text
AI Agent / MCP Client
        │
        │  MCP over 127.0.0.1 HTTP + Bearer Token
        ▼
EmbedDesk.Mcp
协议解析、工具列表、参数校验、审计、认证
        │
        ▼
EmbedDesk.Automation
统一会话注册表、资源所有权、读取游标、长任务、权限确认
        │
        ├── 串口会话 → SharedSerialPortService → COM
        ├── TCP/UDP 会话 → TcpUdpTransportService
        ├── SSH/Telnet 会话 → RemoteDebugService
        ├── 网络诊断服务
        ├── PID / 摄像头
        └── 设备连接与文件服务

WPF UI ────────────────┘
```

关键原则：

> **WPF UI 和 MCP 必须调用同一个自动化门面，不能各自维护一套会话。**

否则最终会出现：

- UI 认为串口被一个标签占用
- MCP 却创建了第二个串口连接
- 两边同时发送，数据顺序不可控
- 用户关闭 UI 标签后 MCP 仍然在工作
- 烧录工具和 AI 同时访问同一个 Flash

建议新增的自动化接口大致包括：

```csharp
public interface IAutomationHost
{
    Task<AppStatus> GetStatusAsync(CancellationToken ct);

    Task<IReadOnlyList<SerialPortInfo>> ListSerialPortsAsync(CancellationToken ct);
    Task<SerialSessionInfo> OpenSerialAsync(SerialOpenRequest request, CancellationToken ct);
    Task<SerialReadPage> ReadSerialAsync(SerialReadRequest request, CancellationToken ct);
    Task<WriteResult> WriteSerialAsync(SerialWriteRequest request, CancellationToken ct);
    Task CloseSerialAsync(string sessionId, CancellationToken ct);

    Task<TransportSessionInfo> OpenTransportAsync(TransportOpenRequest request, CancellationToken ct);
    Task<TransportReadPage> ReadTransportAsync(TransportReadRequest request, CancellationToken ct);
    Task<WriteResult> WriteTransportAsync(TransportWriteRequest request, CancellationToken ct);
    Task CloseTransportAsync(string sessionId, CancellationToken ct);
}
```

MCP 层只负责把这些接口映射成工具，不直接访问 WPF 控件。

## 5. MCP 通信方式建议

### 5.1 推荐：应用内回环 HTTP MCP

建议第一版采用：

- MCP 服务运行在 EmbedDesk 主进程内
- 只监听 `127.0.0.1`
- 默认关闭，由设置页显式开启
- 使用固定的可配置端口
- 使用 Bearer Token 或等价的请求认证
- 端点形如：

```text
http://127.0.0.1:38471/mcp
```

优点：

- AI 直接控制当前正在运行的 EmbedDesk 会话
- 不需要启动第二个进程
- 可以复用现有 `ServiceProvider`
- 托盘隐藏时仍可继续工作
- 退出 EmbedDesk 时统一清理

### 5.2 不建议第一版使用局域网监听

不要默认监听：

- `0.0.0.0`
- `+`
- 公网地址
- 连接中心中继
- 局域网文件 HTTP 服务

MCP 服务应是一个本地控制面，不是远程控制接口。

### 5.3 关于 stdio

部分 MCP 客户端只支持 stdio。直接让当前的 WPF `WinExe` 承担 stdio MCP 服务并不理想：

- 它是 GUI 程序
- 启动时要求管理员权限
- 重复启动会产生新的 EmbedDesk 实例
- 无法自然连接到已经运行的桌面会话

如果目标 Agent 客户端只支持 stdio，后续可以增加一个小型 `EmbedDesk.McpBridge`：

```text
Agent ← stdio MCP → EmbedDesk.McpBridge
                         │
                         └── 本地命名管道或回环 HTTP → EmbedDesk 主进程
```

但不应在第一版同时实现两套传输方式。

### 5.4 关于 ASP.NET Core Runtime

当前默认发布只假设目标机器安装了：

- .NET 8 Desktop Runtime
- WebView2 Runtime

因此不能为了 MCP 直接引入对 ASP.NET Core shared framework 的隐式依赖。

首版应优先评估：

- 使用基础 .NET 中可用的 `HttpListener`
- 或使用不会要求目标机器额外安装 ASP.NET Core Runtime 的 MCP 库
- 最终通过 `--packaging-check` 验证单文件发布

如果 MCP SDK 的 ASP.NET Core 依赖无法避免，需要把它视为产品运行时依赖变化，而不是普通 NuGet 引用。

## 6. 建议暴露的工具范围

### 6.1 第一阶段：只读与核心串口/网络

```text
app_status
app_list_capabilities
session_list

serial_list_ports
serial_open
serial_read
serial_write
serial_set_control_lines
serial_close

transport_open
transport_read
transport_write
transport_close

probe_dns
probe_ping
probe_tcp
probe_tls
```

串口写入支持明确编码：

```json
{
  "session_id": "serial-01",
  "data": "AT+RST\r
",
  "encoding": "utf8",
  "request_id": "..."
}
```

二进制数据使用：

```json
{
  "session_id": "serial-01",
  "data": "AA 55 01 00",
  "encoding": "hex"
}
```

不要让 AI 通过 PowerShell 构造 COM 参数、转义符、换行符和打开/关闭流程。

### 6.2 第二阶段：SSH 与终端

建议提供两类工具。

结构化命令执行：

```text
remote_exec
  profile_id
  command
  timeout_ms
  working_directory
  max_output_bytes
```

返回：

```text
stdout
stderr
exit_code
truncated
```

交互式终端：

```text
terminal_open
terminal_write
terminal_read
terminal_resize
terminal_close
```

交互式终端用于 TUI、登录和需要持续交互的场景；普通调试命令优先使用 `remote_exec`，避免 AI 解析屏幕文本。

### 6.3 第三阶段：远程文件、PID、摄像头

```text
remote_fs_list
remote_fs_read_text
remote_fs_write_text
remote_fs_upload
remote_fs_download
remote_fs_create_directory
remote_fs_delete

pid_read_samples
camera_capture_frame
```

摄像头可以返回 MCP 支持的图片内容；PID 返回结构化采样数据，而不是让 AI 解析 UI 表格。

### 6.4 第四阶段：连接中心和设备网络

```text
device_status
device_list_shared_services
device_list_mappings
device_add_mapping
device_remove_mapping
```

这些工具涉及网络暴露和设备授权，建议默认关闭，写入类操作要求人工确认。

### 6.5 不建议直接开放的能力

以下能力即使技术上可以封装，也不应该成为 AI 无提示可调用的普通工具：

- `serial_force_release`
- 固件擦除与烧录
- 物理磁盘写入
- Hosts 文件修改
- 删除远程文件
- 修改中继映射并监听所有网卡
- 修改设备归属和授权
- 读取密码、私钥、准入 Token、S3 密钥

这些操作可以实现为“由 AI 发起请求，由用户在 EmbedDesk 原生界面确认后执行”，但不能让 AI 自行授权自己。

## 7. MCP 的读取和长任务语义

MCP 工具不应该简单采用“长期打开一个 HTTP 请求，持续推送串口数据”的方式。建议统一使用序号读取。

```json
{
  "session_id": "serial-01",
  "after_sequence": 128,
  "max_bytes": 65536,
  "wait_ms": 2000
}
```

返回：

```json
{
  "sequence_start": 129,
  "sequence_next": 140,
  "bytes": "...",
  "encoding": "base64",
  "truncated": false,
  "state": "connected"
}
```

这样 AI 可以明确知道自己读到了哪一段，不会因为 UI 历史裁剪而重复或漏读。

烧录、批量下载、长时间测试等操作不要阻塞 MCP 请求，建议返回：

```text
job_id
status
progress
cancel_available
```

再提供：

```text
job_status
job_cancel
```

串口写入、网络发送等操作不可盲目重试。客户端超时后如果自动重发，可能造成重复控制命令。建议写入请求包含 `request_id`：

- 相同 `request_id` 的重复调用返回上次结果
- 不自动重复发送实际数据
- 工具结果明确返回实际写入字节数和发送序号

## 8. 安全设计

### 8.1 默认关闭，分组开启

- MCP 服务总开关默认关闭
- 开启后默认只读
- 串口写入、网络写入、SSH 执行、文件写入分别独立授权
- 固件、磁盘、Hosts、强制释放等能力默认不开放

### 8.2 仅本机回环

- 只绑定 `127.0.0.1` 和必要时 `::1`
- 不接受局域网来源
- 不通过中继暴露
- 不提供公网监听选项

### 8.3 Token 与设置分开

- Token 使用 Windows Credential Manager 保存
- 普通设置文件只记录是否启用和端口
- Token 不出现在普通日志、工具输出和配置文件
- 提供重新生成 Token 和断开客户端入口

当前项目已有 `WindowsCredentialStore`，可以复用这一模式。

### 8.4 防止本地网页和 DNS rebinding

即使只监听回环，也要：

- 校验 `Host`
- 校验或拒绝不合适的 `Origin`
- 不使用 `Access-Control-Allow-Origin: *`
- 对请求体设置大小上限
- 对请求设置超时和速率限制

### 8.5 危险操作必须由用户确认

尤其是：

- 串口强制释放
- 烧录
- 磁盘写入
- 远程文件删除
- 修改 Hosts
- 开启局域网监听
- 接受未知 SSH Host Key

MCP Token 只能证明“这是某个本地客户端”，不能证明“用户已经批准这次危险操作”。

### 8.6 审计但不记录敏感载荷

审计记录可以包含：

- 时间
- 工具名
- 会话 ID
- 成功失败
- 字节数
- 风险等级

不应默认记录：

- 密码
- 私钥
- Token
- 完整串口载荷
- SSH 命令全文
- 文件内容

## 9. 现有代码的具体改造点

### 9.1 建议优先抽出自动化门面

不要把 MCP 逻辑直接写进 `MainWindowViewModel` 或工具窗口。建议形成 `EmbedDesk.Automation`，由它负责：

- 会话注册
- 资源占用
- 读写队列
- 状态快照
- 权限检查
- 长任务
- 安全确认

UI 和 MCP 都调用它。

### 9.2 需要补充的底层能力

- [x] `ISerialPortChannel` 接收数据增加序列号，或由自动化层包装序列号（已由 `McpStreamBuffer` 包装）
- [x] 为串口和网络会话增加独立的有界读取环形缓冲区
- [x] `IRemoteDebugSession` 增加 `ExecuteCommandAsync`
- [x] 增加统一的 `SessionRegistry`，按 `session_id` 管理所有自动化会话（WPF 自动化宿主）
- [x] 增加 Agent 来源的可见标签，MCP 创建的串口/网络会话应出现在 UI 中
- [x] 对写入操作统一使用发送锁，复用现有 `_sendGate` 一类机制
- [ ] 增加 `profile_id` 级 SSH 凭据交互，避免 MCP 传递密码（当前通过配置名打开，缺少凭据时安全失败）
- [ ] 将 DNS、TLS、NAT、UPnP 等窗口逻辑抽成可注入服务

### 9.3 MCP 创建会话时应该可见

- AI 打开的串口或网络会话应显示在调试助手中
- 标签应标明来源是 Agent
- 用户可以看到、切换、关闭
- 用户关闭后，MCP 后续调用返回 `SESSION_CLOSED`

不建议让 MCP 创建完全不可见的后台串口，否则用户无法判断设备为什么被占用。

## 10. 实施阶段 TODO

### P0：协议底座验证

- [x] 评估官方或主流 C# MCP SDK（采用 `ModelContextProtocol.Core` 2.4.0）
- [x] 确认不会额外要求 ASP.NET Core Runtime（仅使用 Core + `HttpListener`）
- [x] 确认 `HttpListener` 或所选传输可在单文件发布中工作
- [x] 实现本地回环 MCP 宿主、认证、启停和设置
- [x] 实现 `app_status`、`tools/list`、`tools/call`
- [x] 使用官方 C# MCP 客户端完成握手和工具调用
- [x] 通过 `--packaging-check`

### P1：串口和 TCP/UDP

- [x] 串口扫描、打开、读取、写入、关闭
- [x] TCP/UDP 客户端和服务端
- [x] MCP 会话可见
- [x] 序号读取
- [x] 发送互斥
- [x] 写入 `request_id`
- [x] 资源冲突返回明确错误
- [ ] 验证串口和网络会话不会与 UI 现有操作交错

### P2：网络诊断和 SSH

- [x] DNS、Ping、TLS、TCP 检查
- [ ] SSH 连接和安全凭据交互（已支持安全失败，交互式凭据提示待完善）
- [x] `remote_exec`
- [x] 交互式终端
- [x] SFTP 文件列表和文本读取

### P3：PID、摄像头、连接中心

- [ ] 结构化采样
- [ ] 摄像头帧
- [x] 设备状态和共享服务只读查询
- [x] 映射写入已纳入独立高权限模式

### P4：危险工具

- [ ] 固件烧录（仍需为 ESP/STM32/C51/CH347 建立可审计事务）
- [ ] 磁盘写入
- [x] Hosts 管理区块修改已纳入独立高权限模式
- [x] 串口强制释放并在成功后打开已纳入独立高权限模式
- [x] 远程文件删除/重命名和可移动介质写入/格式化已纳入独立高权限模式

这一阶段应明确标注为“AI 辅助、人工监督”，不追求无人值守。

## 11. 需要接受的限制

MCP 能解决的是“调用方式和状态管理问题”，不能完全解决模型判断问题。

它会让下面这些事情变得更可靠：

- 不再手工拼接 PowerShell 串口命令
- 不再随意启动多个 `ssh.exe`
- 不再让每次操作都重新建立连接
- 不再依赖 AI 解析终端屏幕
- 串口、网络、远程会话可以被统一观察和关闭
- 用户能知道 AI 当前在操作什么

但它不能保证：

- AI 选择的协议命令本身正确
- AI 不会在设备返回恶意内容后误判
- 所有 TUI 程序都能被稳定自动化
- 固件烧录和磁盘写入绝对安全

合理目标不是“让 AI 无限制接管所有工具”，而是：

> **让 AI 通过结构化、可观察、可取消、可审计的接口控制 EmbedDesk。**

## 12. 验证计划

- [x] MCP 协议握手与工具发现
- [x] Token 缺失和错误 Token 拒绝
- [x] Host / Origin 校验
- [ ] 请求体、响应体和读取数据大小限制（请求体与读取窗口已测试，响应上限仍待专项验证）
- [ ] 超时、取消和重复关闭（重复关闭路径已覆盖，超时/取消仍待专项测试）
- [x] 相同 `request_id` 不会重复写入串口
- [x] 用户关闭标签后返回 `SESSION_CLOSED`
- [x] 同一串口被 UI 占用时 MCP 返回 `PORT_BUSY`
- [x] 本机串口模拟、TCP/UDP 回环测试
- [x] 单文件发布和终端资源检查
- [x] 设置页截图检查
- [x] 更新使用文档、架构文档和第三方许可说明

## 13. 最终建议

1. **做 MCP，但先做本地回环 HTTP MCP。**
2. **不做窗口按钮级自动化，做会话和资源级自动化。**
3. **第一版只覆盖串口、TCP/UDP 和基础网络诊断。**
4. **SSH 放在第二阶段，并增加非交互命令通道。**
5. **MCP 打开的会话必须出现在 UI 中。**
6. **默认只读，写操作分组开启，危险操作人工确认。**
7. **Token 存 Windows Credential Manager，不进入普通配置和日志。**
8. **先用单文件发布和真实 MCP 客户端做验证，再扩大工具范围。**

一句话总结：

> **这个项目的架构基础足以支持 MCP，且串口和网络调试非常适合优先接入；真正需要谨慎设计的是自动化会话门面、权限分级和危险操作边界，而不是 MCP 协议本身。**
