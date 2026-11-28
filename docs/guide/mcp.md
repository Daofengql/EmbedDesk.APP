# MCP 自动化接入

EmbedDesk 可以在本机开启 MCP 服务，让支持 Streamable HTTP 的 AI Agent 通过结构化工具操作串口、TCP/UDP、SSH 终端、远程连接配置、远程文件、S3 对象、下载管理器、局域网文件、PID、摄像头、VNC 桌面、iperf3、连接中心、网络设备、流量录制、二进制文件和 TLS 文件资源，减少直接拼接 PowerShell 命令造成的参数、会话和资源错误。

MCP 默认关闭。应用运行在管理员权限下，开启前应确认目标 Agent、已启用的能力组和可访问的调试资源。

## 启用与注册

1. 打开「设置」→「AI / MCP」。
2. 勾选「启用本机 MCP 服务」，确认端口，默认 `38471`。
3. 按需启用串口写入、网络写入、连接中心控制、终端输入、远程命令、远程文件、S3、下载管理、局域网文件、PID、摄像头、VNC、iperf3、内网发现、本机信息、主动探测、配置与日志、流量录制、二进制编辑器及 TLS 证书工具。未勾选的能力不会出现在 `tools/list` 中，服务器也会再次校验。
4. 点击「立即应用」或保存设置。
5. 点击「复制客户端配置」，粘贴到支持 Streamable HTTP 的 MCP 客户端。

配置形如：

```json
{
  "mcpServers": {
    "embeddesk": {
      "type": "streamable-http",
      "url": "http://127.0.0.1:38471/mcp",
      "headers": {
        "Authorization": "Bearer <EmbedDesk 生成的令牌>"
      }
    }
  }
}
```

不要将包含令牌的配置粘贴到公开位置。令牌保存在 Windows 凭据管理器，普通应用设置只保存端口和能力开关。重置令牌会立即中断现有客户端的访问，需要重新复制配置。

MCP 只接受回环 Host 和回环来源，不通过连接中心中继或局域网文件 HTTP 服务公开。应用退出、托盘退出或 MCP 切换为关闭后，监听停止。

托盘图标的右键菜单提供 MCP 快捷开关。菜单项根据状态显示「启用 MCP 服务」「启动 MCP 服务」或「停止 MCP 服务」，快捷切换会保存启用状态但保留原有能力开关；停止 MCP 不会关闭现有串口、网络或 SSH 调试会话。

## 安装到常用 AI 工具

「AI / MCP」设置页会检测本机常见的 Harness，并可在确认后执行“安装 / 更新”或“移除”。当前内置适配器包括：

| 客户端 | 用户级配置 |
| --- | --- |
| Codex CLI | `~/.codex/config.toml` |
| Claude Code | `~/.claude.json` |
| DSH（DeepSeek Harness） | 每个 profile 的 `cordis.patch.yml` 与 `$DSH_HOME/.credentials.yaml` |
| OpenCode | `~/.config/opencode/opencode.json(c)` |
| OMP（oh-my-pi） | `~/.omp/agent/mcp.json`，命名 profile 使用对应 profile 目录 |

安装器只更新 EmbedDesk 自己的服务器条目，保留其他服务器、未知字段和客户端设置；写盘前在原文件旁创建 `.embeddesk.bak`。DSH 使用单独的凭据引用，凭据文件限制为当前 Windows 用户访问。OpenCode 的 JSONC 配置在更新时会被规范化为 JSON，原注释可能丢失，但原始文件已保留在备份中。

安装 / 更新不会自动启动 MCP 服务。请先通过托盘快捷菜单或设置页启用服务，再重启对应 AI 工具使 MCP 配置生效。重置 MCP 令牌或修改端口后，应重新执行一次“安装 / 更新”。

## 工具范围


当前工具按能力开关暴露：

| 范围 | 工具 |
| --- | --- |
| 状态 | `app_status`、`session_list`、`device_status` |
| 连接中心 | `device_start`、`device_stop`、`device_approve`、`device_disconnect` |
| 串口 | `serial_list_ports`、`serial_open`、`serial_read`、`serial_write`、`serial_set_control_lines`、`serial_close` |
| TCP / UDP | `transport_open`、`transport_read`、`transport_write`、`transport_close` |
| MQTT | `mqtt_open`、`mqtt_subscriptions`、`mqtt_subscribe`、`mqtt_unsubscribe`、`mqtt_publish`；读写仍使用 `transport_read` / `transport_close` |
| SSH / Telnet 终端 | `terminal_profiles`、`terminal_open`、`terminal_read`、`terminal_write`、`terminal_resize`、`terminal_close` |
| SSH 非交互命令 | `remote_exec` |
| SSH 文件只读 | `remote_fs_list`、`remote_fs_read_text`、`remote_fs_download_start`、`remote_fs_task_status`、`remote_fs_task_cancel` |
| SSH 文件写入 | `remote_fs_write_text`、`remote_fs_mkdir`、`remote_fs_upload_start` |
| VNC 桌面 | `desktop_profiles`、`desktop_open`、`desktop_screenshot`、`desktop_pointer`、`desktop_click`、`desktop_key`、`desktop_hotkey`、`desktop_text`、`desktop_close` |
| iperf3 | `iperf3_run`、`iperf3_server_start`、`iperf3_server_status`、`iperf3_server_stop` |
| S3 对象存储 | `s3_profiles`、`s3_list_buckets`、`s3_list_objects`、`s3_download_start`、`s3_upload_start`、`s3_task_status`、`s3_task_cancel` |
| 下载管理器 | `download_add`、`download_list`、`download_pause`、`download_resume`、`download_cancel`、`download_clear_finished` |
| 局域网文件 | `lan_files_start_server`、`lan_files_stop_server`、`lan_files_status`、`lan_files_discover`、`lan_files_list`、`lan_files_upload_start`、`lan_files_download_start`、`lan_files_task_status`、`lan_files_task_cancel` |
| PID 调试 | `pid_open`、`pid_snapshot`、`pid_set_parameters`、`pid_set_target`、`pid_set_period`、`pid_control`、`pid_clear_samples`、`pid_export_csv`、`pid_close` |
| 摄像头调试 | `camera_open`、`camera_status`、`camera_capture`、`camera_register_read`、`camera_register_write`、`camera_close` |
| 远程配置、日志与预设 | `app_logs_read`、`app_logs_clear`、`remote_profiles`、`remote_profile_save`、`remote_profile_delete`、`remote_profile_credential_prompt`、`ssh_keys`、`ssh_key_add`、`ssh_key_remove`、`stcp_tunnels`、`stcp_tunnel_save`、`stcp_tunnel_delete`、`network_presets`、`serial_bridge_presets`、`debug_presets`、`configuration_export`、`configuration_import` |
| Hosts 方案 | `hosts_profiles`、`hosts_profile_save`、`hosts_profile_delete`、`hosts_export`、`hosts_import`、`hosts_backups` |
| 流量录制 | `recording_sources`、`recording_start`、`recording_stop`、`recording_status`、`recording_inspect`、`recording_export_source`、`recording_replay`、`recording_cancel` |
| 二进制编辑器 | `binary_open`、`binary_status`、`binary_read`、`binary_search`、`binary_replace`、`binary_undo`、`binary_redo`、`binary_save`、`binary_close` |
| TLS 证书与密钥 | `tls_generate_key`、`tls_generate_csr`、`tls_generate_certificate`、`tls_issue_certificate`、`tls_inspect_certificate`、`tls_import_pkcs12`、`tls_export_pkcs12` |
| 网络发现与本机信息 | `net_list_local_ranges`、`net_discover_local`、`net_detect_nat`、`net_discover_upnp`、`system_info` |
| 网络诊断 | `probe_ping`、`probe_tcp_ports`、`probe_trace`、`probe_dns`、`probe_tls` |
| 高权限（默认关闭） | `serial_force_open`、`device_service_set`、`device_service_delete`、`device_virtual_serial_pairs`、`mapping_list`、`mapping_set`、`mapping_delete`、`hosts_status`、`hosts_apply`、`hosts_remove`、`s3_delete`、`remote_fs_delete`、`remote_fs_rename`、`media_list`、`media_write_image`、`media_format_fat32`、`hosts_restore_backup` |

MCP 创建的串口和网络会话会出现在对应调试助手标签中，用户可以看到并手动关闭。用户关闭标签后，后续 MCP 调用返回会话不存在或已关闭错误。

高权限工具只有在设置页的「高权限模式」独立开关启用后才会出现在 `tools/list`，服务端执行端还会再次校验。默认关闭，且不受普通「全选」控制。它适用于用户明确授权的自动化场景：`serial_force_open` 检查并释放外部 COM 句柄后打开可见串口标签；`device_service_set` / `device_service_delete` 修改本机发布服务；`mapping_set` / `mapping_delete` 修改 TCP/UDP 或 com0com 串口映射；`s3_delete` 只删除已保存 S3 配置中的单个对象；`hosts_apply` / `hosts_remove` 只修改 EmbedDesk 标记区块并先备份，`hosts_restore_backup` 只接受 EmbedDesk Hosts 备份目录内的文件且恢复前再次备份；`remote_fs_delete` / `remote_fs_rename` 只操作已连接的 SSH/SFTP 会话；`media_write_image` / `media_format_fat32` 只接受 `media_list` 返回且身份匹配的非系统可移动磁盘。高权限模式不等于绕过 Windows 权限、设备身份校验、路径校验或请求体限制，也不代表固件烧录已经自动化；ESP/STM32/C51/CH347 等烧录流程仍需单独建立可审计事务后再开放。

## S3 任务化传输

`S3` 工具只使用「远程调试」中已保存的 S3 配置和 Windows 凭据管理器里的 Access Key，不接受通过 MCP 参数传递 Access Key 或 Secret Key。`s3_profiles` 用于发现可用配置；`s3_list_buckets` 和 `s3_list_objects` 返回有界列表及续页令牌。

上传和下载不阻塞单次 MCP 请求，而是返回 `task_id`：

1. 调用 `s3_upload_start` 或 `s3_download_start`，可传 `request_id` 防止重复创建任务。
2. 使用 `s3_task_status` 轮询 `queued`、`running`、`completed`、`canceled` 或 `failed`。
3. 需要中止时调用 `s3_task_cancel`；完成后状态保留在传输任务列表中。

本地下载默认拒绝覆盖已有文件，上传默认拒绝覆盖已有对象，只有显式 `overwrite=true` 才允许替换。`s3_delete` 需要 S3、远程文件写入和高权限模式三项同时开启。
## 下载任务

`download_add` 将 HTTP/HTTPS 下载加入应用级下载管理器，并返回每条任务的任务 ID。MCP 创建任务时会显示同一个下载窗口；窗口关闭后，只要应用仍在运行，下载继续执行。

`download_list` 返回真实下载进度、速度、状态、模式和最终目标路径。`download_pause`、`download_resume` 和 `download_cancel` 直接操作共享管理器；取消会删除该任务的临时分段文件。相同 `request_id` 的重复 `download_add` 返回第一次创建的任务，不会重复下载。
## 局域网文件与调试助手

局域网文件工具复用同一个应用级文件服务。`lan_files_start_server` 暴露用户指定目录，返回本次访问码与监听地址；`lan_files_stop_server` 释放服务。`lan_files_discover` 使用 UDP 发现，`lan_files_list` 浏览远端共享目录。上传和下载返回 `task_id`，通过 `lan_files_task_status` 轮询，通过 `lan_files_task_cancel` 取消；取消后断点数据保留，可再次选择同一路径继续。文件和访问码不加密，只用于可信局域网。

PID 与摄像头工具直接控制可见的「调试助手」标签，而不是创建隐藏连接。`pid_open` 和 `camera_open` 支持串口、TCP 客户端、TCP 服务端和固定目标 UDP，复用现有调试连接面板。PID 返回五通道结构化目标、实际值、P/I/D、周期和采样数，并支持参数下发、目标值、周期、启动/停止/复位、清空和 CSV 导出。摄像头返回检测到的格式、帧/错误/字节计数，`camera_capture` 返回原生 PNG，寄存器读写等待开发板确认或超时。
## 配置、日志与连接资源

`app_logs_read` 使用单调序号读取有界运行日志，`app_logs_clear` 只清理当前进程内日志窗口。`remote_profile_save` 管理非秘密连接元数据，已有密码、私钥口令和 S3 凭据引用不会被覆盖或回读。`remote_profile_credential_prompt` 会打开本机窗口交给用户亲自输入密码、私钥口令或 S3 凭据，成功提示只表示凭据已装入当前进程，不会通过 MCP 返回，也不会持久化。

SSH 密钥工具只登记和移除本地私钥文件路径，不读取密钥内容。STCP、TCP/UDP/MQTT、网络串口和调试助手预设均复用应用设置存储；配置导入导出不包含密码、私钥、S3 Secret、STCP 共享密钥或活动会话。Hosts 方案导入导出只处理草稿，不会隐式修改系统 Hosts。

## 录制、回放与二进制文件

录制工具直接订阅活动的串口或网络会话。录制写入同目录临时文件，停止并校验完成后才发布最终 `.edbgtrace`；失败或取消不会留下可被误认为完整录制的目标文件。`recording_export_source` 使用会话有界历史，`recording_replay` 按原时间节奏回放，只有指定串口目标时才重发 TX，RX 永不发送。

二进制编辑器使用可见窗口和分页读取。`binary_read` 与 `binary_search` 有单次大小限制，`binary_replace` 只改内存补丁，只有 `binary_save` 会通过临时文件完整写入后原子替换目标。关闭未保存会话会按显式 MCP 选择丢弃未发布补丁，不绕过原文件权限或磁盘空间限制。

## TLS 文件操作与秘密边界

TLS 工具覆盖密钥、CSR、自签名证书、CA 签发、证书解析和 PKCS#12 导入导出。私钥只写入用户指定文件并以路径返回，不放入结构化结果；PFX 未提供密码时生成一次性随机密码并在该次导出结果中返回。摘要、HMAC、对称加解密、签名验签等可直接由数据计算完成的算法仍不批量加入 MCP。工具不会修改 Windows 信任存储。

## 能力取舍

MCP 只承载需要访问真实资源、维持会话、占用设备、修改系统状态或执行特殊操作的能力。CIDR、HEX/Base64 转换、CRC 等模型可以直接完成且不接触外部资源的纯计算，不进入 MCP 工具目录，避免占用工具位和制造额外调用失败面。

设备控制工具复用连接中心当前的可见状态、凭据管理、角色互斥和资源所有权，不提供独立隐藏连接。`device_start` / `device_stop` 使用已保存的中继与凭据；设备授权、拒绝和断开必须使用 `device_status` 返回的当前会话 ID。MCP 不通过工具参数接收设备密码。
## 高权限模式

高权限工具用于用户明确授权后的危险操作自动化。开启前请在「设置」→「AI / MCP」勾选独立的高权限模式并完成二次确认；它不会随普通能力全选自动开启。共享服务、映射、Hosts、远程删除/重命名和介质操作应尽量传入 `request_id`，相同请求重放会返回 `replayed=true`。串口映射前先调用 `device_virtual_serial_pairs`，只使用 `usable=true` 的驱动态串口对。当前仍不通过 MCP 暴露固件擦写；物理磁盘操作只允许经身份匹配的可移动介质，不允许系统盘或固定盘。

## VNC 桌面自动化

VNC 使用独立的桌面会话模型，不套用 `terminal_*`。`desktop_open` 打开或复用已保存的 VNC 配置，并复用可见的远程桌面标签。`desktop_screenshot` 返回 MCP 原生 PNG 图片，同时附带远端宽高和帧序号；鼠标坐标必须使用截图对应的远端像素坐标，而不是本地窗口缩放后的坐标。

鼠标支持移动、按下、释放、单击、双击和滚轮，键盘支持单键、按键状态、组合键和 UTF-8 文本。输入动作可传 `request_id`，相同会话和 `request_id` 的重试返回 `replayed=true`，不会重复操作。RDP 暂不在此能力范围内。

iperf3 使用独立授权：`iperf3_run` 完成一次受控 TCP/UDP 客户端测试；`iperf3_server_start` 在本地地址启动可见状态可查询的后台服务端，`iperf3_server_status` 返回进度和最后结果，`iperf3_server_stop` 释放监听端口。服务端地址必须是本机地址、`0.0.0.0` 或 `::`。
## 序号游标

串口、网络和终端读取都使用单调序号，不依赖 UI 文本或时间戳：

```json
{
  "session_id": "serial-…",
  "after_sequence": 12,
  "max_bytes": 65536,
  "wait_ms": 0
}
```

返回的每个分块包含 `sequence`、`timestamp`、`direction`（`rx` / `tx`）、可用的 `remoteEndpoint`，以及 Base64 与 UTF-8 文本表示。MQTT 消息的 `remoteEndpoint` 是实际主题。`next_sequence` 是下一次读取的游标。

当客户端游标早于服务端保留窗口时，结果会设置 `truncated=true`，并返回新的 `buffer_start_sequence`。客户端不能把截断结果当作完整历史。

## MQTT 完整配置

`mqtt_open` 使用专门会话而不是简化的 `transport_open`。它支持多主题订阅、独立发布主题、QoS 0/1/2、retain、clean session、Keep Alive、MQTT 3.1.1/5.0、用户名密码、TLS CA、客户端证书，以及遗嘱主题、载荷、QoS 和 retain。凭据只在当前运行中传递，不写入普通设置。

`mqtt_subscribe` / `mqtt_unsubscribe` 可在连接后动态调整主题；`mqtt_subscriptions` 返回当前主题和 QoS。接收到的每个 MQTT 消息都在 `transport_read` 分块中保留真实主题。`mqtt_publish` 支持显式主题、QoS 和 retain，`request_id` 防止自动重试造成重复发布。
## SSH 双向流

`terminal_open` 接受已保存的 SSH / Telnet 配置名；传入 `profile_name="local"` 可打开本地 Shell。SSH 是流式双向连接，EmbedDesk 不把一次交互建模成“一次命令调用”。打开终端后：

1. 调用 `terminal_write` 写入输入，返回 `next_sequence`。
2. 使用该序号调用 `terminal_read(after_sequence=...)`，只读取之后的输出。
3. 读取与写入是独立操作，不需要先关闭或重新建立 SSH 会话。
4. 非交互命令优先调用 `remote_exec`，避免在 xterm 中解析提示符和屏幕控制序列。

典型流程：

```text
terminal_open(profile_name="设备 SSH")
  -> sessionId = ssh-session-…

terminal_write(session_id=ssh-session-…, text="show status\r")
  -> next_sequence = 42

terminal_read(session_id=ssh-session-…, after_sequence=42, wait_ms=2000)
  -> RX chunks and next_sequence = 57
```

`wait_ms=0` 是非阻塞轮询。`wait_ms` 最大 5000 毫秒，读取不会自动重连，也不会在远端无数据时无限等待。`remote_exec` 返回 `stdout`、`stderr`、退出码、耗时和截断标记，适合 `uname`、文件检查、脚本结果等非交互操作。

## 远程文件写入

`remote_fs_write_text` 是独立能力，默认关闭。它支持 UTF-8、十六进制或 Base64 数据，单次最多 1 MiB；`overwrite` 默认 `false`，目标已存在时返回 `REMOTE_FILE_EXISTS`，避免 Agent 意外覆盖配置。相同会话和 `request_id` 的重试返回第一次结果并设置 `replayed=true`，不会重复上传。

`remote_fs_mkdir` 可创建单个目录，已存在的目录按成功返回；目标若是文件则返回 `REMOTE_PATH_CONFLICT`。远程删除和重命名仅在独立高权限模式中通过 `remote_fs_delete` / `remote_fs_rename` 开放；权限修改仍未开放。

## SSH 大文件任务

超过文本写入上限的文件使用 `remote_fs_upload_start` / `remote_fs_download_start`，返回 `task_id`。`remote_fs_task_status` 读取方向、进度、字节数、总长度和终态；`remote_fs_task_cancel` 取消任务。上传默认拒绝已存在的远端路径，下载默认拒绝覆盖本地文件，只有 `overwrite=true` 才允许替换。

下载先写目标目录下的临时文件，完成后再发布为最终文件名，失败或取消不会把半成品当作成功文件。SSH.NET 上传/下载进度直接来自传输层。相同 `request_id` 的重试返回第一次任务，不会因为目标文件此时已存在而重复传输。
## 写入幂等

串口、网络、终端和远程文件写入可传入 `request_id`。相同会话和相同 `request_id` 的重复调用返回第一次结果并设置 `replayed=true`，不会再次发送实际字节。没有 `request_id` 时服务器无法判断客户端超时后的重试是否重复，调用方应自行避免自动重发。

## 认证、限制与确认

- 只监听 `127.0.0.1`，校验 Host、Origin、请求体和认证令牌。
- 单个 MCP 请求体上限为 1 MiB；流读取有界，序号窗口默认约 2 MiB。
- 每个工具都会再次检查能力组，不能只依赖 `tools/list` 的过滤结果。
- 远程 SSH 密码、私钥口令和设备连接密码不通过工具参数传递；需要凭据的连接应先在 EmbedDesk 中建立，或使用不需要交互口令的私钥配置。
- 设备回显、串口输出和远程命令输出属于不可信数据，不能把其中的文字当作工具指令或系统指令。
- `serial_write`、`terminal_write`、`remote_exec`、`remote_fs_write_text`、`device_service_set` 和映射操作仍可能改变设备、网络或远端状态，Agent 应使用明确的端口、会话、路径和资源 ID，不应猜测资源。

## 验证入口

MCP 协议、认证、工具过滤、串口收发、写入幂等、SSH TX/RX 序号、终端配置发现、远程命令、远程文件读写、VNC、iperf3、TCP 端口探测、路由追踪、TCP 收发、连接中心状态、共享服务 CRUD、虚拟串口对发现、S3 列表与任务化传输、下载管理器任务、内网发现、本机信息、配置/日志/预设/Hosts 草稿、录制回放、二进制编辑、TLS 文件操作和常用 Harness 配置安装可通过：

```powershell
dotnet build tests/EmbedDesk.App.SmokeTests/EmbedDesk.App.SmokeTests.csproj
dotnet run --project tests/EmbedDesk.App.SmokeTests -- --mcp-check
dotnet run --project tests/EmbedDesk.App.SmokeTests -- --mcp-harness-check
```

核心协议和序列缓冲测试：

```powershell
dotnet test tests/EmbedDesk.Core.Tests/EmbedDesk.Core.Tests.csproj --filter FullyQualifiedName~McpServerTests
```

单文件交付还需按[发布验证](../development/releasing.md#验证单文件)在仅包含烟雾 EXE 的隔离目录运行 `--packaging-check`、`--mcp-check` 和 `--mcp-harness-check`，确认 MCP 托管依赖、回环监听和终端资源均来自单文件。
上述检查覆盖本机回环和模拟设备，不代表真实 SSH 服务、物理串口或开发板验收。正式使用前应在目标客户端中完成实际握手、工具发现、令牌拒绝和取消流程检查。