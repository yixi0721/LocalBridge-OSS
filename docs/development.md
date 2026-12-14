# V1.0 开发与验收

[构建、测试与打包](build.md) · [功能范围](V1.0.md) · [协议](../protocol/v1.md) · [术语](../GLOSSARY.md)

## 仓库分工

按[双端原生决策](adr/0002-native-clients.md)在同一仓库开发。Windows 客户端位于 `apps/windows/`，Android 客户端位于 `apps/android/`。两端共享 `protocol/` 中的协议、`design/` 中的视觉规范与资源、`tests/` 中的互操作用例。`scripts/` 存放构建检查脚本，`docs/` 存放产品需求、计划与架构决策。各模块的复测步骤收录在[构建文档](build.md)。

## 模块顺序

| 编号 | 交付范围 | 验收重点 |
| --- | --- | --- |
| 01 | 开发环境与项目初始化 | 保留现有工具，验证 .NET 10 WPF 最小应用可构建并启动，Android Compose 最小应用可生成调试 APK。分别记录构建与实际运行结果。 |
| 02 | 双端设计系统与主界面 | 实机或模拟器运行截图，检查主题、导航、首页状态与两个目录按钮。 |
| 03 | Windows 桌面悬浮球 | 可交互原型，实测桌面背景模糊、拖动、吸附、展开收缩和全屏隐藏。 |
| 04 | 设备发现、配对与加密通信 | 验证双端发现、配对、权限、断线重连与解除配对，遵循[局域网直连决策](adr/0001-lan-only.md)。 |
| 05 | 文件传输与自动分类 | 双向实传，检查目录、重名、混合文件夹、续传和完整性。 |
| 06 | 文本、链接和传输记录 | 双向收发，验证筛选、打开实际保存位置和清空记录保留文件。 |
| 07 | 验证码体验与隐私 | 在系统允许且用户授权范围内验收。使用模拟数据验证展示、指定电脑、锁屏、条件清理和日志排除，另列真实系统兼容性。 |
| 08 | 系统集成、性能与异常 | 检查托盘、右键、分享菜单、后台行为、网络与目录故障。 |
| 09 | 真机联调、安装包与本地验收 | 双端安装和回归检查，记录未覆盖机型与遗留问题，交付本地安装包。 |

模块 01 先检查验证条件。首次具备相应设备条件时优先验证 Android 验证码隐私限制和 Windows 原生毛玻璃可行性。区分系统能力验证、模拟演示与功能验收，不以模拟结果替代真机结论。

每个模块执行实际测试，发现问题在当前模块修复并复测。界面附真实运行截图，动效交付可交互原型。无法实测时写明具体缺项、可复现命令及已验证范围。

### Windows 双系统回归

涉及 Windows 客户端或安装脚本的改动，按 [Windows 兼容性与验收](windows-compatibility.md) 在 Windows 10 22H2 x64、Windows 11 x64 检查同一份安装包。记录系统完整版本、安装包 SHA-256、显示驱动和网络环境。分开记录首次安装、同版覆盖、跨版本升级与卸载。独立列出回环通信、跨设备传输、实体热点和蓝牙核验的结果。

## 构建基线

Windows 使用 [.NET 10 SDK](https://learn.microsoft.com/en-us/dotnet/core/install/windows) 和命令行构建。若要从 Visual Studio 内直接面向 .NET 10 开发，需另看[版本要求](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs)。本项目不要求升级 IDE。

Android 优先复用 JDK 17、Android SDK 35 和 Build Tools 35.0.0，选择[兼容的构建插件](https://developer.android.com/build/releases/agp-8-9-0-release-notes)并在仓库固定版本。通过 [Gradle Wrapper](https://developer.android.com/build/building-cmdline) 构建，首次联网获取构建依赖。机器路径保持在本地，避免修改其他项目依赖。
