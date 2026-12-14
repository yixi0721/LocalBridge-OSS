# 参与 LocalBridge

欢迎提交复现步骤、改进文档或发送小范围的修复。涉及文件覆盖、设备信任、权限和消息隐私的改动，请先说明具体场景和预期行为。可能泄露数据或绕过授权的问题请[私下报告](SECURITY.md)。

## 本地开发

从本仓库的 `main` 新建分支。完整命令见[构建、测试与打包](docs/build.md)。Windows 需要 .NET 10 SDK，Android 需要 JDK 17、Android SDK 35 和 Build Tools 35.0.0。首次构建需要联网。

| 目录 | 内容 |
| --- | --- |
| [apps/windows](apps/windows) | C#、WPF 与 Windows 系统集成 |
| [apps/android](apps/android) | Kotlin 与 Jetpack Compose |
| [protocol](protocol/v1.md) | 发现、配对、传输和重连约定 |
| [tests](tests) | Windows 测试对端与跨端回归脚本 |
| [scripts](scripts) | Windows 启动、安装包构建及桌面效果检查 |
| [design](design/README.md) | 双端组件、主题和交互 |
| [docs](docs/development.md) | 功能范围、设计决策和验收方法 |

## 提交之前

- 在变更说明里写明用户会看到的变化、复现方法、测试环境和结果。请区分仅构建、模拟器、回环测试和真机验证。
- 调整传输协议时检查双方兼容性、拒绝授权和中断恢复。界面改动可附使用演示数据的截图。
- 自动化互操作脚本只在专用测试设备上运行。切勿提交真实验证码、短信内容、配对信息、证书私钥、签名库、本机配置或安装包。
- 原创贡献按[项目 MIT 许可](LICENSE)提供。引入新依赖时，请说明来源、版本和分发条件，并更新[第三方声明](THIRD_PARTY_NOTICES.md)。
