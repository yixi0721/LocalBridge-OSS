# 构建、测试与打包

[返回首页](../README.md) · [Windows](#windows) · [Android](#android) · [配对与通信](#模块-04-通信复测) · [文件传输](#模块-05-文件互操作复测) · [打包](#模块-09-本地安装包与回归)

以下 PowerShell 命令从仓库根目录执行。运行互操作测试前，请使用独立测试设备和合成数据。测试可能安装调试包、修改测试设备状态或清理测试数据。

## Windows

Windows 10 22H2 与 Windows 11 共用自包含 x64 安装包。详见[兼容性对照表与验收范围](windows-compatibility.md)。

从源码构建需要 [.NET 10 SDK](https://learn.microsoft.com/dotnet/core/install/windows)。从仓库根目录在 PowerShell 中运行下面的命令。

```powershell
.\scripts\windows.ps1 build
.\scripts\windows.ps1 run
```

脚本优先使用 `%LOCALAPPDATA%\LocalBridge\dotnet\dotnet.exe`，也支持已在 `PATH` 中的 .NET 10 SDK。构建后应用位于 `apps/windows/bin/Debug/net10.0-windows10.0.19041.0/`。应用设置保存在 `%LOCALAPPDATA%\LocalBridge\settings.json`。

## Android

需要 JDK 17、Android SDK Platform 35 和 Build Tools 35.0.0。`JAVA_HOME` 指向 JDK，`ANDROID_HOME` 指向 Android SDK。Gradle Wrapper 固定 8.11.1，首次构建需要联网下载 Gradle 和依赖。本地调试使用应用 ID `com.localbridge.app`，最低版本为 Android 8.0（API 26）。

```powershell
Push-Location .\apps\android
.\gradlew.bat --no-daemon :app:assembleDebug
Pop-Location
```

调试 APK 位于 `apps/android/app/build/outputs/apk/debug/app-debug.apk`。验证启动时，连接一台经授权的调试设备，或启动一个模拟器。以下命令从仓库根目录运行，预期进入带底部导航的首页。

```powershell
$adb = Join-Path $env:ANDROID_HOME 'platform-tools\adb.exe'
& $adb devices
& $adb install -r .\apps\android\app\build\outputs\apk\debug\app-debug.apk
& $adb shell am start -W -n com.localbridge.app/.MainActivity
```

手机可在「设置 → 保持后台在线」开启局域网后台连接。[使用和复测](#android-保持后台在线)

## 模块 02 复测

常规启动进入未配对首页。启用演示后，在「设置 → 首页演示」选择场景，应用会返回首页。Windows 在仓库根目录运行以下命令。

```powershell
.\scripts\windows.ps1 run -Preview
```

Android 安装上面的调试包后，用以下命令重新启动演示。如有多个设备，在每条命令的 `$adb` 后加 `-s 设备序列号` 选择目标。

```powershell
& $adb shell am force-stop com.localbridge.app
& $adb shell am start -W -n com.localbridge.app/.MainActivity --ez preview true
```

| 操作 | 检查内容 |
| --- | --- |
| 依次切换首页、传输、设备、设置 | Windows 左侧导航，设置固定在左下。Android 底部悬浮导航，系统返回键可回首页。 |
| 设置中切换浅色、深色、跟随系统 | 页面和导航颜色一起变化，重启后保留选择。 |
| 未配对 | Windows 展示演示二维码，Android 有扫码入口。首次使用隐藏最近传输。 |
| 全部离线 | 展示离线设备和重新连接入口，快捷发送禁用。 |
| 单台在线、多台在线 | 单台自动选中，多台需先选目标。点击发送入口可核对当前目标，再点「演示发送」查看完成记录。 |
| 传输中 | 首页和传输页的进度一致。 |
| Windows 传输页 | 空记录时分别单击右上两个按钮，对照资源管理器实际路径。在设置中改为两个不同目录、同一目录后分别重测。 |

配对二维码、扫码、重连、进度和发送均为界面演示。Windows 目录按钮会实际打开配置路径，首次使用默认路径时会创建对应的 LocalBridge 子目录。隔离测试设置可在当前 PowerShell 进程中将 `$env:LOCALBRIDGE_PREVIEW_SETTINGS` 设为临时 JSON 文件的绝对路径，再用 `run -Preview` 启动。

### Android 二级面板复测

正常启动应用，连接一台允许文本互传的测试电脑。使用合成内容，在浅色、深色和放大系统字体后分别检查。

| 入口 | 操作和预期结果 |
| --- | --- |
| 首页 → 文本 | 只点一次「文本」，不再点编辑区。软键盘出现后直接输入，确认「发送」在键盘上方。只输入空格时不可发送。收起键盘后草稿保留，关闭面板再点「文本」可直接重新输入。 |
| 首页 → 文件 | 未选择时不可发送。分别选择文件、文件夹和粘贴文件，核对选中数量。取消一次系统选择后，之前选中的内容仍在。 |
| 最近传输、传输 → 记录 | 打开短文本、长文本、链接和长文件名。查看详情不弹键盘。复制保留原文和换行，文件和所在目录可分别打开。按[收发方向](#模块-06-文本链接和传输记录复测)检查重发操作。 |
| 设备 → 已配对电脑 | 修改名称并保存，重开核对。点每行文字或开关都只切换一次。核对验证码权限对应的通知访问入口，进入「解除配对」后取消，确认设备仍在。 |

## 模块 03 复测

在 Windows 10 22H2 或 Windows 11 上运行 `.\scripts\windows.ps1 run`，在「设置 → 桌面悬浮球」开启显示。悬浮球默认关闭，首次开启在屏幕右侧居中。主窗口的关闭行为见[模块 08 复测](#模块-08-复测)。

| 操作 | 预期结果 |
| --- | --- |
| 主窗口可见时，单击待机球，等窗口收起后再单击。重复两轮 | 每次收起时应用留在托盘，悬浮球仍可见。恢复时原页面回到前台。即便关闭按钮设为「询问」或「退出应用」，也不弹窗、不退出。 |
| 最小化主窗口，单击待机球 | 主窗口恢复到前台。拖动小球再松开不会切换窗口。 |
| 依次选择浅色、深色，把球拖到屏幕四角后右击 | 两项等高左对齐，菜单贴近球且不越过工作区。悬停底色柔和，用 ↑ ↓ 切换时焦点清楚，Esc 关闭菜单。 |
| 主窗口收起后，右击球选择「悬浮球设置」，再右击球选择「隐藏悬浮球」 | 第一项恢复主窗口并定位到「桌面悬浮球」，第二项关闭显示开关。可从设置重新开启。 |
| 拖到桌面中间，再拖到距左边缘约 50 个逻辑像素处松开 | 球随手移动，靠边吸附。重启恢复位置。关闭吸附后，松手仍会保证球完整可见。 |
| 调节直径、不透明度、闲置淡化、减少动态效果 | 即时生效，中央的蓝底标志始终为圆形。闲置约 6 秒后淡化，悬停恢复。减少动态效果时不播放流光和形态过渡。 |
| 最大化普通窗口，再进入和退出全屏 | 最大化保留悬浮球。默认在同屏全屏应用前隐藏，退出全屏后恢复。 |
| 传输页无记录或传输中 | 两个目录按钮一直独立，单击各自打开对应位置。 |

使用 `.\scripts\windows.ps1 run -Preview`，开启悬浮球后在「设置 → 悬浮球演示」选择样例。展开后单击右侧的「×」可收起面板。演示模式没有系统托盘，主窗口已收起时隐藏悬浮球会恢复主窗口。

- 设备上线时短暂显示名称。选择「传输中」后移开鼠标检查进度环，再悬停查看速度和进度。选择「接收完成」会在 `%LOCALAPPDATA%\LocalBridge\Preview` 创建示例文档，可单击打开所在目录。
- 在「设置 → 首页演示」选择多台在线，把测试文件拖到球上并选择设备。只演示发送状态，不读取或传输文件正文。
- 选择「验证码」后查看双向展开，等待 30 秒自动收起，或主动单击复制固定演示文字并查看对勾。单击会替换当前剪贴板内容。真实验证码接入和清理规则归模块 07。
- 在屏幕边缘展开时，内容向可见区域偏移，收起后回到原位。

### 桌面模糊对照

在 Windows 11 打开系统透明效果，保持测试窗口无遮挡。在仓库根目录运行以下命令。

```powershell
dotnet run --project .\scripts\GlassProbe
```

对照本机 `artifacts/module-03/` 中的 `plain.png`、`blur.png`、`reversed.png`。第一张条纹清晰，第二张仅圆内模糊、四角清晰，第三张球内蓝橙色随底图反转。该工具与 WPF 客户端共用 [DesktopGlass.cs](../apps/windows/DesktopGlass.cs)。

## 开发

客户端分别位于 `apps/windows/` 和 `apps/android/`。[设计系统](../design/README.md)记录两端的色彩和交互约定。开发顺序与复测要求见[开发与验收](development.md)。

### 模块 04 通信复测

1. 两端接入同一 IPv4 子网并保持应用打开。在 Windows 首页显示配对二维码，或进入「设备 → 添加设备」。在 Android 上点「扫一扫」。也可以在两端打开「添加设备」，从附近设备中选择对方。
2. 核对两端显示的六位配对数字，两端分别点「数字一致」。配对后，在「设备」点开对应设备即可修改名称或权限。
3. 断开其中一台设备的网络再恢复，查看其从离线自动回到在线。两端都可从设备设置解除配对。失去信任后，设备重新连接需要重新配对。

从仓库根目录运行。在 `adb devices` 中选择专用于调试的设备，`-WindowsAddress` 填写手机可以直连的电脑 IPv4 地址。两端开启同一局域网连接。

```powershell
.\tests\verify-interop.ps1 -Serial '<ADB 设备编号>' -WindowsAddress '<电脑在局域网内的 IPv4 地址>'
```

使用带宿主网关转发的 MuMu 时，可以在 Windows 回环地址上运行同一组检查。将示例中的 ADB 端口和宿主网关替换为该实例的值。

```powershell
.\tests\verify-interop.ps1 -Serial '127.0.0.1:16384' -WindowsAddress '10.0.2.2' -DiscoveryHost '10.0.2.2' -ListenAddress '127.0.0.1'
```

预期输出 `ANDROID PASS` 和 `WINDOWS PASS`。脚本用真实的 UDP 与双向 TLS 测试协议，覆盖配对校验、双方拒绝、独立设备权限、重连和解除配对。MuMu 命令使用单播发现。界面操作、实体相机扫码和实际局域网广播需另行验证。 [V1 协议](../protocol/v1.md)

#### Android VPN 复测

电脑与手机接入同一 IPv4 局域网，Windows 的 VPN 状态在两轮中保持一致。第一轮关闭手机 VPN，第二轮开启手机 VPN，并确认系统允许应用直连局域网。每轮使用尚未配对的测试设备或测试身份。

1. 在双端打开「添加设备」，确认附近设备列表能发现对端。
2. 用 Android 扫描 Windows 显示的二维码，在双端核对并确认配对。
3. 结束并重新打开 Android 应用，确认已配对设备自动上线。VPN 切换后也检查这条配对能继续连接。
4. 两端各发送一个合成文件，核对接收内容，或比较发送前后的 SHA-256。

自动化验收可在同一实体局域网运行上面的通信命令，并加跑 `-FileTransfer`。省略 `-DiscoveryHost` 时由 Android 发送子网广播。若 Android 的 VPN 策略阻止局域网 socket，连接应保持不可达。

### 模块 05 文件互操作复测

先按模块 04 的步骤配对，再用自己准备的测试文件复测正式界面。

| 操作 | 检查内容 |
| --- | --- |
| Windows 首页点击「发送文件」或「发送文件夹」 | 选择一项或多项后发给当前设备。也可把文件或文件夹拖入主窗口和悬浮球，或在主窗口按 Ctrl + V 粘贴从资源管理器复制的项目。 |
| Android 首页点击「照片」或「文件」 | 照片可多选。文件入口可把文件、文件夹或剪贴板文件加入同一批，再点击「发送」。 |
| A 开启自动接收，B 保持手动接收 | A 的批次直接保存。B 的批次出现一次「接收」和「拒绝」。也可在传输页处理待接收批次。 |
| 传输一个较大的文件并暂停、继续或断开网络 | 查看进度、速率与预计时间。恢复连接后检查续传，随后核对落盘内容。 |
| 更改照片和普通文件接收目录 | 在「设置 → 接收目录」分别设置，发送单张照片和含照片的文件夹，查看归类。Windows 传输页两个按钮各自单击打开对应目录。 |
| 接收时使所选目录不可用 | 保留本批次，修复目录后点「重试」，或用「选择临时目录」继续接收这批文件。 |

开启 Windows 悬浮球后可以观察传输进度环。接收完成时，点击「打开所在目录」可定位这批文件的实际位置。

在模块 04 的复测命令末尾加 `-FileTransfer`。例如，MuMu 模拟器 的运行命令如下。

```powershell
.\tests\verify-interop.ps1 -Serial '127.0.0.1:16384' -WindowsAddress '10.0.2.2' -DiscoveryHost '10.0.2.2' -ListenAddress '127.0.0.1' -FileTransfer
```

同一组连接上使用合成文件双向实传。检查批次确认、设备 A 自动接收与设备 B 手动确认、顶层照片归类、文件夹中的图片和空目录、同名去重与序号、两边各 48 MiB 文件中途暂停和重连续传、目标目录故障与临时目录、禁收与取消，以及内容损坏后拒绝保存。预期输出 `ANDROID PASS`、`WINDOWS PASS` 和各场景的通过记录。

Android 10 及以上的默认目录由 MediaStore 管理。接收目录通过系统选择器授权后，可读取该目录中已有的文件以检查重名。默认目录的同内容去重以系统允许应用读取的文件为准。 [Android 共享存储](https://developer.android.com/training/data-storage/shared/media) · [Android 目录授权](https://developer.android.com/training/data-storage/shared/documents-files)

#### Windows 接收确认复测

1. 从关闭「自动接收」的已配对设备发来测试文件或照片。分别让 Windows 主窗口位于其他应用之后、最小化、关闭至托盘，检查窗口恢复并在激活后显示「接收文件」。如果系统保留前台应用，检查 LocalBridge 任务栏图标闪烁，点击图标打开待处理的确认。
2. 在 Windows 主窗口打开一个弹窗，依次从多台已配对设备发来测试批次。检查当前弹窗可以继续操作。关闭后，按到达顺序处理各批次的「接收文件」确认。
3. 给一个测试设备开启「自动接收」，将 Windows 窗口关闭至托盘，再发来测试文件。检查文件保存到接收目录，主窗口和接收确认保持关闭。

### 模块 06 文本、链接和传输记录复测

在文件互操作命令中使用 `-TransferHistory` 运行文件回归和历史用例。例如，在 MuMu 模拟器 上运行下面的命令。

```powershell
.\tests\verify-interop.ps1 -Serial '127.0.0.1:16384' -WindowsAddress '10.0.2.2' -DiscoveryHost '10.0.2.2' -ListenAddress '127.0.0.1' -TransferHistory
```

预期双端输出 `TEXT_LINK_PERMISSIONS PASS`、带 `HISTORY` 的通过记录，以及 `ANDROID PASS` 和 `WINDOWS PASS`。用例使用合成文本与文件，覆盖双向多行文本和 HTTPS 链接、逐设备拒收、重开历史、重名与临时目录的实际位置、重新发送、删除与清空记录及旧批次兼容。文本上限为 32 KiB UTF-8。

配对后可用下列操作复测正式界面。

1. 保持双端在线且允许文本互传。在 Windows 首页选「发送文本」，在 Android 首页选「文本」。双向发送相同的两条内容，一条是首行标题、次行网址的多行文本，另一条是纯 HTTPS 链接。在首页最近传输和「传输 → 全部」中逐条查看，只有发送记录显示「重新发送」。切到「接收」确认没有该按钮，查看、复制、打开链接和删除记录仍可用。切到「发送」确认按钮可用，原设备离线后再确认按钮隐藏。
2. 发送文件后先在接收端暂缓确认，在「传输中」查看待接收批次。确认接收后切到「接收」，检查来源、大小、时间和照片缩略图。Android 点击记录打开操作面板。Windows 批量记录使用「查看项目」。
3. 更改默认接收目录，再从历史打开该次接收的文件或所在位置。Windows 传输页的「打开照片目录」和「打开文件目录」分别单击，检查它们打开当前配置的两个目录。Android 从记录进入系统文件选择器定位保存位置。 [Android 文件选择器](https://developer.android.com/reference/android/provider/DocumentsContract#EXTRA_INITIAL_URI)
4. 手机发送一个测试文件给电脑。电脑从「发送文件」选中刚收到的同一个文件发回手机。两端在「全部」中分别检查同名的两条记录，只有「发送到」的记录显示「重新发送」。切到「接收」后确认该文件仍没有「重新发送」，再切到「发送」确认可以重新发送。对单独发送的照片和整个文件夹重复检查，确认打开、定位和删除等原有操作仍在。
5. 从发送记录点「重新发送」，确认原设备收到。删除一条测试记录，再在隔离测试环境清空记录，检查原文件仍在。关闭并重开客户端，检查已删除的记录没有重新出现。

#### Windows 悬浮球快捷复制

在「设置 → 桌面悬浮球」开启显示，保持手机和电脑已连接。以下操作只用合成内容，单击预览会替换剪贴板内容。

1. 手机依次发送短文本、超长文本、中文与组合表情、多行文本、带查询参数和片段的 HTTPS 链接。每次检查预览只有一行，恰好 20 个可见字符时完整显示，超出时在前 20 个字符后追加 `…`。单击预览，确认出现对勾并收起。粘贴比对完整原文，包括空格、换行、表情和链接末尾。
2. 连发两条前 20 个字符相同、末尾不同的长文本。等第二条送达后单击，应复制第二条。再试一次，按住第一条再发送第二条，松开后应复制第一条，随后可单击第二条复制。两条都可在「传输 → 接收」查看。
3. 收到一条消息后不操作，30 秒后应收起且不复制。再发一条，在即将收起时按住，超过 30 秒后松开，仍应复制按下时的原文。重启 Windows 客户端，检查历史仍在且悬浮球不回放。
4. 用[模块 07 的合成数据](#模块-07-验证码体验与隐私复测)检查验证码优先展示。复制验证码后再复制普通文本，60 秒后普通文本仍保留。

在 Windows 上可用 .NET 10 单独复测接收事件，无需连接手机。通过时输出 `WINDOWS TEXT_RECEIVED_PERSISTENCE_ORDER_DUPLICATES_DENIAL_HISTORY_OUTBOUND PASS`。

```powershell
$sdk = Join-Path $env:LOCALAPPDATA 'LocalBridge/dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $sdk)) { $sdk = 'dotnet' }
& $sdk run --project tests/Interop.Windows/Interop.Windows.csproj -- text-received
```

### 模块 07 验证码体验与隐私复测

1. 在 Windows 的「设备」中选择已配对手机并开启「验证码快捷复制」。在 Android 的「设备」中选择电脑，打开「验证码接收电脑」。普通接收按提示授权通知访问。使用下方的伴生设备功能时，首次设置先关联电脑，再授予通知访问。切换接收电脑后，回原设备确认原开关已经关闭。
2. 在 Windows 的「设置 → 验证码」调整展示时长或开启隐私模式。开启桌面悬浮球后，用合成数据查看展开和点击复制。关闭悬浮球后，用合成数据检查固定通知的「有新验证码」提示，点击通知进入临时查看。
3. 复制后分别检查 60 秒清理、期间写入相同文本或文件路径后保留、锁屏清除和全屏抑制。录像、截图及日志使用合成数据。

```powershell
.\tests\verify-interop.ps1 -Serial '127.0.0.1:16384' -WindowsAddress '10.0.2.2' -DiscoveryHost '10.0.2.2' -ListenAddress '127.0.0.1' -VerificationCode
dotnet run --project tests/Interop.Windows/Interop.Windows.csproj -- code-privacy
```

第一条命令用 MuMu API 32 和两个 Windows 配对目标测试验证码识别、双端授权、指定电脑切换、离线丢弃、解除配对及历史排除。用例只发送合成数字，双端应出现 `CODE` 相关的 `PASS` 记录。第二条命令在隔离桌面验证 Windows 会话注册，并用模拟锁屏信号、剪贴板及单调时钟验证全屏和隐私模式、复制后的独立 60 秒、同文和文件列表保留。具备新建独立 Windows 窗口站条件时，可将参数换为 `code-privacy-native`，复测系统剪贴板的写入归属和历史排除。

单独检查默认短信应用时，在装有同签名应用和测试包的测试设备上运行下列命令。将 `$serial` 和 `$smsPackage` 分别设为设备序列号和系统选定的短信应用包名。通知访问未授权时将 `true` 改为 `false`。

```powershell
adb -s $serial shell am instrument -w -e scenario code-access -e granted true -e expectedSmsPackage $smsPackage com.localbridge.app.test/com.localbridge.app.connection.InteropInstrumentation
```

切换默认短信应用后，新包名应返回 `ANDROID PASS`，旧包名应返回 `ANDROID FAIL default SMS source`。系统没有默认应用时用 `none` 验证。此检查不读取通知内容。清单里的短信查询只用于让 Android 看见候选应用，LocalBridge 仅接受[系统确认的默认短信应用](https://developer.android.com/reference/android/provider/Telephony.Sms#getDefaultSmsPackage(android.content.Context))发来的新通知。

插桩测试结束后重新打开正式应用。要核对系统是否已绑定监听服务，可在测试设备上运行以下命令。授权后检查 `hasBound=true`，再撤销授权检查绑定已解除。部分系统可能隐藏服务信息。

```powershell
adb -s $serial shell dumpsys activity services com.localbridge.app/.connection.VerificationCodeListener | Select-String 'hasBound='
```

普通接收模式下，应用回到前台时会为已授权但尚未连接的监听服务请求重连。若仍未连接，可在「设备 → 接收电脑 → 通知访问设置」检查 LocalBridge 的状态。

#### Android 15 及以上的可选蓝牙核验

升级正式版会沿用原有配对。无需安装独立测试版，也不需要更换默认短信应用。两端应在同一局域网在线，手机支持系统伴生设备关联，Windows 支持低功耗蓝牙外设模式。点手机上的「关联电脑」后，仅在关联有效时发送。中途取消需再次完成核验。

1. 确认电脑上已为这部手机开启「验证码快捷复制」，手机上已将这台电脑选为「验证码接收电脑」。在电脑的「设备」里选中这部手机，点「开始蓝牙核验」。保持窗口打开，在 60 秒内到手机上这台电脑的设备设置中按需点「允许附近设备」和「关联电脑」，并在 Android 系统页面核对蓝牙名称后确认。名称不符时取消。
2. 关联后，如果手机尚未授权通知访问，点「授权通知访问」，只为正式版 LocalBridge 授权。已有授权可直接用「检测接收」复测。系统关联可能让应用接触更多敏感通知。应用只处理默认短信应用的新通知，只向指定电脑发送识别出的验证码。
3. 身份核验结束即停止临时蓝牙服务，后续传输继续走加密局域网连接。要停用，在手机上点「解除关联」。解除、换电脑或撤销授权后必须重新核验，系统暂时无法确认授权时暂停发送。离线时不缓存或补发。

关联成功且已有通知访问授权时，手机会自动刷新一次通知监听。显示「正在连接通知服务…」时，请等待 Android [完成监听连接](https://developer.android.com/reference/android/service/notification/NotificationListenerService#requestRebind(android.content.ComponentName))。已建立的新连接可以直接使用。恢复「已关联」后点「检测接收」，等出现「等待新短信通知」再验证。连接期间的旧通知不会补发。

若旧版手机端已经显示「已关联」但仍未识别，可保留现有授权，正常重启手机一次，解锁并打开 LocalBridge，等两端在线后复测。无需解除关联或关闭通知访问。系统或短信应用仍可能隐藏内容，实际效果以新通知和电脑端提示为准。

如果核验没有开始，请看电脑「设备设置」里的提示。蓝牙广播失败时保留当前配对，按提示检查电脑后点「重试」。手机连接中断时，等两端重新在线再开始。无需为此切换默认短信应用或反复开关通知访问。

Windows 会在广播启动时等待明确的 `Started`。在一台 Windows 11 电脑上，同一服务先回调 `Aborted` 且错误码是 `Success`，21 毫秒后回调 `Started`。仅启动阶段给这种中间状态短暂的恢复时间，等待期间不会向手机发起核验。已启动的广播中止、启动超时或用户取消都会结束本次请求。平台状态定义见 [Microsoft GATT 广播状态](https://learn.microsoft.com/en-us/uwp/api/windows.devices.bluetooth.genericattributeprofile.gattserviceprovideradvertisementstatus?view=winrt-26100)。

开发复测时，前两条命令只使用 Windows 本机回环和模拟蓝牙服务。第三条命令会安装调试包及插桩包，请使用空白的 Android 15 模拟器并替换示例序列号。

```powershell
dotnet run --project tests/Interop.Windows/Interop.Windows.csproj -- companion-offers
dotnet run --project tests/Interop.Windows/Interop.Windows.csproj -- companion-failures
.\tests\verify-interop.ps1 -Serial 'emulator-5554' -WindowsAddress '10.0.2.2' -DiscoveryHost '10.0.2.2' -ListenAddress '127.0.0.1' -Companion
```

第一条覆盖旧版配对、目标选择、身份核验、取消、超时、重连和撤权。第二条检查不同故障能否给出对应提示并释放核验入口。第三条核对 Android 和 Windows 的 `COMPANION` 与 `PASS` 结果。真实蓝牙发现、系统关联提示与厂商通知行为需单独验证。

在同一台已安装配套调试包和测试包的空白模拟器上，单独回放监听重连和合成通知。此用例无需授予通知访问，不读取设备上的通知。

```powershell
adb -s emulator-5554 shell am instrument -w -e scenario listener-refresh com.localbridge.app.test/com.localbridge.app.connection.InteropInstrumentation
```

预期输出包含 `LISTENER_REFRESH_AND_NOTIFICATION_CANDIDATES PASS`。核对同一关联只刷新一次、等待实际连接、授权失效时停止、旧回调不影响新连接，以及掩码、分段数字和多个不同候选不会被发送。

#### 检测接收

两端在线并授权后，在手机的「设备 → 接收电脑」里点「检测接收」，再用默认短信应用触发一条新的合成通知。检测状态只留在内存中。点击「停止」、关闭设备设置或等待两分钟即可清除。

只有已关联的接收电脑在主动检测时遇到监听断开、内容不可读或识别失败，才会看到「若仍无法接收验证码，请重启手机后重试。」正常关联、等待通知、发送成功、候选冲突或电脑离线时均不提示重启。

| 手机显示 | 核对方法 |
| --- | --- |
| 监听未连接 | 让应用回到前台后复查系统绑定。已关联时撤销通知访问会使关联失效。 |
| 等待新短信通知 | 确认默认短信应用在检测开始后发布了新通知。 |
| 短信通知没有可读内容 | 应用没有取得可读的通知正文。 |
| 通知中没有完整的验证码数字 | 可读文字中没有可用的连续数字。仅凭此提示无法判断内容是否被系统遮盖。 |
| 未识别出明确的验证码 | 通知中的数字与提示文字未能明确匹配，不发送。 |
| 检测到多个验证码，未发送 | 出现多个不同的候选值，应用不会替你选择。 |
| 电脑未就绪、发送失败 | 核对两端是否在线，以及 Windows 是否对这部手机开启「验证码快捷复制」。离线期间不补发。 |
| 手机已发出 | 手机已向连接写入数据。请另行核对电脑是否显示悬浮球或通知，当前协议没有收件回执。 |

[Android 通知访问](https://developer.android.com/reference/android/service/notification/NotificationListenerService) · [Android 15 验证码隐私规则](https://developer.android.com/about/versions/15/behavior-changes-all#otp-redaction)

### 模块 08 复测

在 Windows 正式模式下配对手机，准备两份测试文件。登录启动和资源管理器入口由当前用户在「设置 → Windows 集成」分别开启。两项都指向当前程序所在位置，移动程序后可在新位置重新开启。

| 操作 | 预期结果 |
| --- | --- |
| 首次关闭主窗口，选择「最小化到托盘」 | 主窗口隐藏，已连接手机可继续收发。手动接收的文件仍需确认。单击托盘图标恢复窗口，再关闭时沿用上次选择。可在「设置 → 关闭窗口时」改回「询问」或选择「退出应用」。 |
| 开启「登录 Windows 时启动」，重新登录 | 在托盘启动。打开主窗口或再次启动程序可回到同一实例。 |
| 分别在浅色、深色下收起主窗口，右击托盘图标 | 菜单随应用主题变化，完整显示在工作区内。用方向键切换焦点，按 Esc 关闭。选「打开 LocalBridge」恢复主窗口，选「退出」关闭连接并移除托盘图标。 |
| 开启「加入资源管理器『发送到』」，在资源管理器中多选文件和文件夹。Windows 10 右键选「发送到 → LocalBridge」，Windows 11 先选「显示更多选项」 | 启动或唤回主窗口，选择在线设备后发送整个批次。离线时可等待设备上线。关闭该开关后，快捷方式移除。 |
| 在 Android 相册或文件管理器中分享一个或多个文件，再从浏览器分享链接，均选择 LocalBridge | 选定在线电脑后才发送。连续分享可逐批选择或取消。首页选择和验证码接收电脑相互独立。 |
| Windows 隐藏主窗口，Android 开启保持后台在线后切到其他应用 | 两端继续收发。用合成数据检查 Windows 复制后计时清理，并在目标手机上复测后台连接。 |

从仓库根目录运行以下命令。用实际调试实例替换示例中的 MuMu 地址。

```powershell
dotnet run --project tests/Interop.Windows/Interop.Windows.csproj -- activation
.\tests\verify-interop.ps1 -Serial '127.0.0.1:16384' -WindowsAddress '10.0.2.2' -DiscoveryHost '10.0.2.2' -ListenAddress '127.0.0.1' -SystemIntegration
```

第一条命令检查 Windows 单实例激活和多项路径传递。第二条命令先执行模块 05 用例，再双向传输各 48 MiB 合成文件并校验 SHA-256。每端的 `THROUGHPUT` 从发送排队计至接收完成，包含准备、加密传输和保存。随后在传输中关闭测试连接并重建，检查自动续传，再让 Android 接收目录暂时失效，恢复目录后重试。两端应输出 `AUTOMATIC_RESUME`、目录重试和最终的 `PASS`。模拟器宿主回环与实体局域网的实测值分开记录。

目录故障期间，Android 还会检查分享请求的临时读取标志和 URI 是否匹配，并连续两次提交同一份合成文本。看到 `SHARE_GRANTS SINGLE_DISPATCH PASS` 表示无标志或 URI 不匹配的文件请求被拒绝，文本只入队一次且发送成功。第三方应用实际授予的文件读取权限需按上表另行复测。

#### Android 保持后台在线

开关默认关闭，应用记住选择。开启后，通知栏显示 LocalBridge 的静默通知，在线时显示已连接的电脑名称，离线时显示「等待设备连接」。点通知正文打开应用，点「停止后台运行」会关闭开关并移除通知。Android 13 及以上可在首次开启时允许发送通知，之后也可从提示中的「通知设置」恢复显示。[Android 通知权限](https://developer.android.com/develop/ui/compose/notifications/notification-permission)

配对、接收和验证码授权仍按设备管理。开启自动接收后，后台收到的文件按所选目录保存。需要确认的文件可打开应用处理。网络恢复后，Android 会自动重试。长时间锁屏时，系统深度休眠可能暂停网络。系统限制后台运行时，应用提供对应设置入口，荣耀设备可查看「应用启动管理」。[Android 深度休眠](https://developer.android.com/training/monitoring-device-state/doze-standby) · [荣耀后台运行设置](https://www.honor.com/cn/support/content/zh-cn00406916/)

在已授权的测试手机或空白模拟器上，用同一测试电脑配对。启用开关后切到其他应用、回到桌面，在锁屏第 5、15、30 分钟检查电脑在线状态。锁屏期间发送合成文本和文件，核对接收及文件 SHA-256。在后台断开并重新接通 Wi-Fi、让测试电脑休眠后唤醒，记录恢复时间及重连次数。检查通知的点击和停止操作，最后单列实际手机系统下的耗电和验证码接收结果。

空白模拟器装入匹配的应用和 AndroidTest 测试包后，可单独运行服务生命周期检查。应输出 `BACKGROUND_FOREGROUND_SERVICE_SHARED_LEASE_AND_STOP PASS`。

```powershell
$adb = Join-Path $env:ANDROID_HOME 'platform-tools\adb.exe'
$serial = 'emulator-5554'
& $adb -s $serial shell am instrument -w -e scenario background-online com.localbridge.app.test/com.localbridge.app.connection.InteropInstrumentation
```

Windows 回环夹具支持模拟电脑端暂时不可达。运行 `dotnet run --project tests/Interop.Windows/Interop.Windows.csproj -- background-online <空白测试目录>` 后，用 `background-pair` 插桩场景将空白模拟器配到夹具。向插桩传入 `host`、`port`、`windows` 和 `discovery`，官方模拟器的 `host` 为 `10.0.2.2`，`port` 和 `windows` 用夹具 `READY` 行返回的端口与设备指纹，`discovery` 可填 `5057`。完成后进应用开启开关。夹具的 `STATUS` 查看连接和尝试次数，`SEND` 发送合成文本和文件，`PAUSE` 和 `RESUME` 模拟电脑连接中断和恢复，`STOP` 退出夹具。

### 模块 09 本地安装包与回归

Windows 1.0.2 支持 Windows 10 22H2 和 Windows 11。Android 沿用 1.0.1（16）。两端均包含[个人热点修复](background-reconnect.md#在手机热点复测)。

发行版沿用原应用程序。开源版 Windows 安装器加入运行时许可确认页和第三方声明，安装包哈希与先前构建不同。可单独下载安装包，也可下载 `LocalBridge-Windows-1.0.2-Android-1.0.1.zip` 获取两端安装包。`SHA256SUMS.txt` 列出发行附件的校验值。

| 平台 | 发行文件 | 安装 |
| --- | --- | --- |
| Windows 10 22H2 / Windows 11 x64 | `LocalBridge-1.0.2-windows-x64-setup.exe` | 运行安装程序。安装范围为当前用户，默认路径为 `%LOCALAPPDATA%\Programs\LocalBridge`，安装包自带 .NET 运行时。安装程序未做 Authenticode 签名。 |
| Android 8.0 及以上 | `LocalBridge-1.0.1-android.apk` | 应用 ID 为 `com.localbridge.app`，版本名为 `1.0.1`，版本代码为 `16`。 |

双端均包含[可选蓝牙核验](#android-15-及以上的可选蓝牙核验)和[传输记录更新](#模块-06-文本链接和传输记录复测)，收到的文本、链接和文件都隐藏「重新发送」。Android 支持[保持后台在线](#android-保持后台在线)，使用新版[二级面板](#android-二级面板复测)，在首页轻点「文本」即可输入。Windows 包含[悬浮球交互](#模块-03-复测)和[托盘菜单](#模块-08-复测)更新。

Android 正式包沿用原签名和应用 ID，可覆盖签名相同的早期正式版本。独立伴生测试版和正式版的配对资料分开保存。已安装旧调试包时，可用空白测试设备验收本地签名 APK。

Windows 安装向导会显示[微软 .NET Library](../licenses/microsoft-dotnet-library-LICENSE.txt)和[Windows SDK](../licenses/microsoft-windows-sdk-LICENSE.rtf)的适用条款。使用静默安装时，需先阅读并同意相关条款，再显式传入 `/AcceptMicrosoftTerms=yes`。该参数仅针对随包分发的相关组件。

Windows 安装向导首次默认勾选「创建桌面快捷方式」，同一安装的后续覆盖默认沿用上次选择。Windows 卸载可从「设置 → 应用 → 安装的应用」启动。卸载会清理安装程序创建的快捷方式，以及指向被卸载程序的登录启动和「发送到」入口。接收文件和应用数据会保留。

在两代 Windows 的测试账号上，首次安装时确认复选框默认勾选。完成安装后，分别从开始菜单和桌面快捷方式启动，每次退出再换入口，确认任务栏显示 LocalBridge 的蓝底白色曲线图标。覆盖安装时取消勾选，检查原桌面快捷方式已移除，且开始菜单仍能启动。Windows 11 还可覆盖旧版验证图标和快捷方式更新。卸载后检查两处快捷方式均已清除，再以取消勾选的方式全新安装，确认只创建开始菜单入口。

在测试设备上用 `adb -s <序列号> install -r <新版 APK 路径>` 覆盖旧发行包。回到应用列表，确认 LocalBridge 显示蓝底白色曲线图标，点击可进入首页。

从仓库根目录打包。请把示例编译器路径替换为实际路径，并先设置 `$keystore`（密钥库文件路径）和 `$keyAlias`（签名别名）。自行构建的 Android 包与官方版签名不同，建议在独立测试设备上安装。Windows 使用 .NET 10 SDK 和 Inno Setup 6，已验证编译器 6.7.3。Android 使用本机 JDK 17、SDK 35 和 Build Tools 35.0.0。准备一个保存在仓库外的项目签名库和别名，升级时沿用同一签名库。

```powershell
$ErrorActionPreference = 'Stop'
$output = 'artifacts/release/candidate'
.\scripts\package-windows.ps1 -InnoCompiler 'C:\Tools\Inno Setup 6\ISCC.exe' -OutputDirectory $output
.\scripts\package-android.ps1 -Keystore $keystore -KeyAlias $keyAlias -OutputDirectory $output
$packages = @("$output/LocalBridge-1.0.2-windows-x64-setup.exe", "$output/LocalBridge-1.0.1-android.apk")
$zip = "$output/LocalBridge-Windows-1.0.2-Android-1.0.1.zip"
$notices = @('LICENSE', 'THIRD_PARTY_NOTICES.md', 'licenses')
$noticeZip = "$output/LocalBridge-1.0.2-notices.zip"
Compress-Archive -LiteralPath $notices -DestinationPath $noticeZip -Force
Compress-Archive -LiteralPath ($packages + $notices) -DestinationPath $zip -CompressionLevel NoCompression -Force
Get-FileHash -LiteralPath ($packages + $zip + $noticeZip) -Algorithm SHA256 |
    ForEach-Object { "$($_.Hash)  $([IO.Path]::GetFileName($_.Path))" } |
    Set-Content -LiteralPath "$output/SHA256SUMS.txt" -Encoding ascii
```

两个脚本均输出 SHA-256 并支持 `-OutputDirectory`。Android 脚本会先对齐再签名，并验证最终 APK。签名工具默认交互读取密码。自动化可以通过 `LOCALBRIDGE_ANDROID_STORE_PASS` 和 `LOCALBRIDGE_ANDROID_KEY_PASS` 传入当前进程环境。

安装后在同一 IPv4 局域网用合成数据配对，验证双向文本、链接、照片和目录传输、断线后重连与续传。更改接收目录后，在 Windows 传输页分别单击照片目录与文件目录按钮，核对各自打开的位置。再按[模块 08 复测](#模块-08-复测)检查实际 Windows Shell 和 Android 分享入口，按[模块 07 复测](#模块-07-验证码体验与隐私复测)检查系统允许的验证码流程。

要在已安装的 APK 上跑自动互操作回归，在 `apps/android` 按被测应用的构建类型生成测试包。Kotlin 内部方法的名称可能随构建类型变化，混用两种包会导致测试找不到方法。

| 被测应用 | 构建测试包 |
| --- | --- |
| Debug | `./gradlew.bat :app:assembleDebugAndroidTest` |
| Release | `./gradlew.bat -PlocalBridgeTestBuildType=release :app:assembleReleaseAndroidTest` |

用与被测 APK 相同的本地证书签名并安装对应测试包。对模块 04 至 08 的互操作命令加 `-UseInstalledPackages`，由脚本使用选定设备上现有的应用和测试包。隔离构建若使用独立应用 ID，同时传入 `-ApplicationId`。正式 APK 可在空白测试设备验证首次安装、重启与卸载。记录系统版本、设备类型和实际覆盖范围。
