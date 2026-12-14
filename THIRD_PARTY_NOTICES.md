# LocalBridge 第三方软件许可与声明

本文随 LocalBridge v1.0.2 的 Windows x64 安装包、该发行版所附的 Android 1.0.1（16）安装包及源码提供。各组件的许可和版权声明见随附文件。

## Windows x64

- **QRCoder 1.9.0** 用于生成配对二维码。随附 [MIT 许可与版权声明](licenses/qrcoder-1.9.0-LICENSE.txt)。
- **.NET 10.0.16 基础运行时**和 **Windows Desktop 10.0.16** 随自包含安装包分发。随附 [基础运行时 MIT 许可](licenses/dotnet-runtime-10.0.16-LICENSE.txt)、[基础运行时第三方声明](licenses/dotnet-runtime-10.0.16-THIRD-PARTY-NOTICES.txt)、[桌面运行时 MIT 许可](licenses/dotnet-desktop-10.0.16-LICENSE.txt)、[WPF 第三方声明](licenses/wpf-10.0.16-THIRD-PARTY-NOTICES.txt)及 [Windows Forms 第三方声明](licenses/winforms-10.0.16-THIRD-PARTY-NOTICES.txt)。
- **Microsoft .NET Library License** 适用于安装包内的 `coreclr.dll`、`Microsoft.DiaSymReader.Native.amd64.dll`、`PresentationNative_cor3.dll`、`vcruntime140_cor3.dll` 和 `wpfgfx_cor3.dll`。随附 [Microsoft .NET Library License 英文正文](licenses/microsoft-dotnet-library-LICENSE.txt)。[微软的 .NET Windows 文件许可说明](https://github.com/dotnet/core/blob/main/license-information-windows.md)
- **Microsoft Windows SDK** 的许可适用于 `D3DCompiler_47_cor3.dll`。`Microsoft.Windows.SDK.NET.Ref` 10.0.19041.57 包随应用提供了 `Microsoft.Windows.SDK.NET.dll` 和 `WinRT.Runtime.dll`，该包列明 Windows SDK 许可。随附 [Microsoft Windows SDK 许可原文](licenses/microsoft-windows-sdk-LICENSE.rtf)及 [C#/WinRT 2.2 上游 MIT 许可](licenses/cswinrt-2.2-LICENSE.txt)。[微软的 Windows SDK 可再分发文件清单](https://learn.microsoft.com/en-us/legal/windows-sdk/redist)
- **Inno Setup 6.7.3** 生成安装及卸载程序。随附 [Inno Setup 许可](licenses/inno-setup-6.7.3-LICENSE.txt)、[RemObjects Pascal Script 许可](licenses/inno-setup-pascal-script-LICENSE.md)和 [LZMA SDK 上游说明](licenses/inno-setup-lzma-sdk-ATTRIBUTION.txt)。

## Android

- **AndroidX 和 Jetpack Compose** 由 Android 开源项目提供。应用包含 Compose 1.8.0、Material 3 1.3.2、Activity Compose 1.10.1、Material Icons Core 1.7.8，以及 AndroidX Core、Lifecycle、Saved State、Collection、Graphics Path 等依赖。随附 [AndroidX Apache 2.0 许可](licenses/androidx-APACHE-2.0.txt)及 [Google Material Design Icons 许可](licenses/material-design-icons-LICENSE.txt)。
- **JourneyApps ZXing Android Embedded 4.3.0** 和 **ZXing Core 3.4.1** 用于扫描二维码。随附 [JourneyApps Apache 2.0 许可](licenses/journeyapps-zxing-4.3.0-LICENSE.txt)、[ZXing 许可](licenses/zxing-core-3.4.1-LICENSE.txt)及 [ZXing NOTICE](licenses/zxing-core-3.4.1-NOTICE.txt)。
- **Kotlin 标准库 2.1.20** 与 **Kotlin 协程 Core 和 Android 1.7.3** 随应用分发。随附 [Kotlin Apache 2.0 许可](licenses/kotlin-2.1.20-LICENSE.txt)、[Kotlin 版权声明](licenses/kotlin-2.1.20-COPYRIGHT.txt)、[Kotlin NOTICE](licenses/kotlin-2.1.20-NOTICE.txt)及 [kotlinx.coroutines Apache 2.0 许可](licenses/kotlinx-coroutines-1.7.3-LICENSE.txt)。
- **Guava ListenableFuture 1.0** 包含 The Guava Authors 的代码，原版权年份为 2007 年。随附 [Guava Apache 2.0 许可](licenses/guava-listenablefuture-LICENSE.txt)。
- **JetBrains Annotations 23.0.0** 与 **JSpecify 1.0.0** 提供注解。随附 [JetBrains Annotations Apache 2.0 许可](licenses/jetbrains-annotations-23.0.0-LICENSE.txt)和 [JSpecify Apache 2.0 许可](licenses/jspecify-1.0.0-LICENSE.txt)。

## 源码

- **Gradle Wrapper 8.11.1** 的脚本和 JAR 随源码分发，使用 [JAR 中的 Apache 2.0 许可](licenses/gradle-wrapper-8.11.1-LICENSE.txt)。[Gradle 发布版本的校验值](https://gradle.org/release-checksums/#8.11.1)
