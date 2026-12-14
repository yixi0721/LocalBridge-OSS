# 两端分别使用原生客户端，共享通信约定

Windows 11 使用 C#、.NET 10 LTS、WPF 和 Win32，Android 使用 Kotlin 和 Jetpack Compose。桌面独立悬浮窗、托盘和资源管理器集成，以及手机端分享和授权流程，都需要深度适配各自系统。相较于 Flutter 方案，团队接受分别维护两套界面的成本，在同一仓库共享通信协议、视觉规范和跨端测试用例。

2026-12-14 扩展至 Windows 10 22H2 x64。两代 Windows 共用 WPF 客户端、设备身份、通信协议和自包含安装包。[桌面合成器的主机背景画刷](https://learn.microsoft.com/windows/win32/api/dwmapi/ne-dwmapi-dwmwindowattribute)从 Windows 11 内部版本 22000 开始可用。运行时先判断系统版本，再按系统设置和实际可用能力选择效果，保留悬浮球的形状和交互。参见 [Windows 兼容性与验收](../windows-compatibility.md)。
