# usbip-win2 虚拟 USB 控制器接口来源

`src/EmbedDesk.Infrastructure/SerialRouting/UsbIpVhciInterop.cs` 与 `UsbIpCdcAcmServer.cs` 中的 VHCI 设备接口 GUID、IOCTL 控制码、结构体布局和 USB/IP v1.1.1 握手/URB 报文定义参考自 `usbip-win2` 的公开头文件并独立转写为 C#；本地环回 USB CDC-ACM 协议状态机、虚拟串口池管理和多拓扑路由引擎为 EmbedDesk 原创实现。

- 上游项目：[vadimgrn/usbip-win2](https://github.com/vadimgrn/usbip-win2)
- 核对提交：`77a781eaedc7f6b6cb171a92d378dee408ad7408`
- 参考文件：`include/usbip/vhci.h`、`include/usbip/consts.h`、`include/usbip/ch9.h`、`include/usbip/proto.h`、`include/usbip/proto_op.h`、`userspace/libusbip/src/vhci.cpp`
- 版权声明：Copyright (c) 2021-2026 Vadym Hrynchyshyn `<vadimgrn@gmail.com>`
- 许可：[BSD 2-Clause License](usbip-win2-BSD-2-Clause.txt)，与项目的 GPL-3.0-only 分发兼容，随单 EXE 嵌入。

驱动二进制（`usbip2_ude.sys`、`usbip2_filter.sys`）、安装程序和 `usbip.exe` 均不包含在 EmbedDesk 单 EXE 中。用户独立安装官方签名驱动时需遵循其上游许可及系统提示（首次安装/卸载 `usbip2_filter` 会短暂重启本地 USB 集线器 1–2 秒）。

可视化拓扑工作室的信息架构参考了开源项目 [SerialLoom](https://github.com/RahulP5/SerialLoom)（MIT 许可），但全部代码、WPF 视图、路由引擎及 NMEA 模拟器均为 EmbedDesk 独立 C#/WPF 实现，未包含其源码或资源文件。功能边界见 [串口拓扑与虚拟串口](../SerialRouter.md)。
