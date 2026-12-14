# 后台连接回归

Android 每 3 秒发送一次心跳。TLS 会话先收到 `ready`，再收到电脑的 `pong`，才会显示在线。启动后和每次 `pong` 后都有独立的 12 秒期限。普通文本和文件帧仍走同一会话。超时会关闭旧套接字并清除在线、文本就绪和验证码发送状态。

Android 收到 Wi-Fi 或有线局域网可用及解除阻断的回调后，立即重新探测配对电脑。重连时也向同一子网内保存的电脑地址定向查询，更新 Windows 重启后变化的端口。持续不可达时从 3 秒开始退避，最多 30 秒。常驻通知优先显示验证码接收电脑的状态。

手机开启个人热点时，热点下行接口可能没有对应的 Wi-Fi `Network`。LocalBridge 根据当前共享接口和 IPv4 前缀更新可用路径。旧路径失效后，保留原配对，重新发现电脑地址与端口。Windows 也会尝试[向同一 Wi-Fi 子网内的网关发起查询](../protocol/v1.md#手机提供个人热点)。网络策略禁止本地直连时，设备保持离线。

「保持后台在线」使用 `connectedDevice` 前台服务。服务在有已确认在线的电脑时持有可续期的部分唤醒锁，断开最后一台电脑或停止服务时释放。已获得系统伴生关联的设备使用 Android 提供的后台运行权限。配对授权与验证码来源检查继续由原有流程处理。[Android 前台服务类型](https://developer.android.com/develop/background-work/services/fgs/service-types#connected-device) · [Android 伴生设备管理](https://developer.android.com/reference/android/companion/CompanionDeviceManager)

## 在专用模拟器复测

使用全新的 Android 15 官方模拟器及其 `AndroidWifi` 虚拟网络。从仓库根目录构建 Windows 回环程序。脚本会在指定模拟器上授权测试通知访问、切换 Wi-Fi、使用锁屏以及由模拟器注入合成短信。

```powershell
dotnet build .\tests\Interop.Windows\Interop.Windows.csproj
Push-Location .\apps\android
.\gradlew.bat --offline :app:assembleDebug :app:assembleDebugAndroidTest
Pop-Location

$adb = Join-Path $env:ANDROID_HOME 'platform-tools/adb.exe'
$serial = 'emulator-5554'
$avd = 'LocalBridgeReconnectApi35'
if ((& $adb -s $serial shell getprop ro.boot.qemu.avd_name) -ne $avd) { throw '请检查专用模拟器名称和串号' }
& $adb -s $serial install .\apps\android\app\build\outputs\apk\debug\app-debug.apk
& $adb -s $serial install .\apps\android\app\build\outputs\apk\androidTest\debug\app-debug-androidTest.apk
.\tests\verify-background-reconnect.ps1 -Adb $adb -Serial $serial -AvdName $avd
```

默认在锁屏 5、15、30 分钟检查同一已认证会话及实际收发。加 `-LockMinutes 0` 可以快速跑完整断流与恢复流程。用签名正式 APK 测试时，安装同证书签名、按 `-PlocalBridgeTestBuildType=release` 构建的 AndroidTest 包。

脚本等 Windows 的文本和文件完成确认，核对 Android 保存文件的 SHA-256，并核对 Windows 实际收到合成验证码。最后由测试包在界面退出及屏幕关闭后发起手机到 Windows 的文本和文件，Windows 校验接收值。单向断流时脚本保留电脑到手机的传输通道，验证迟到帧无法延长 Android 的在线状态。输出 `BACKGROUND_RECONNECT PASS` 后可查看输出目录的状态日志及两端时间线。

Android 诊断使用 `LocalBridgeConnection` 标签，Windows 回环程序启用 `LocalBridge.Connection` 跟踪源。诊断只记录时间和状态事件，例如心跳发送与收到、读取超时、网络回调、通知切换和重试间隔。

## 在手机热点复测

按[构建说明](build.md)准备 .NET、JDK 和 Android SDK 后，在仓库根目录运行以下两组检查，无需手机。Windows 用真实回环套接字验证发现、邀请、换端口和原配对恢复。Android 单元测试覆盖子网及广播计算、套接字绑定和查询格式。

```powershell
dotnet run --project .\tests\Interop.Windows\Interop.Windows.csproj -- hotspot-discovery
Push-Location .\apps\android
try {
    .\gradlew.bat :app:testDebugUnitTest --tests 'com.localbridge.app.connection.HotspotRouteTest'
} finally {
    Pop-Location
}
```

使用独立测试身份和测试目录。保留系统网络策略，先确认电脑的 Wi-Fi 网关与手机热点下行地址相同，两端地址在同一子网内。多网卡电脑需核对实际收发接口。USB 只用于控制测试和收集状态。

1. 在普通 Wi-Fi 下配对，记录测试身份和逐设备权限。由机主将电脑接入手机个人热点，等待自动恢复。核对仍为原配对、权限不变，实收一条合成文本。再单独用全新身份验证附近设备、邀请、扫码、双方数字确认及拒绝。
2. 分开验证有上游和无上游的热点。分别观察热点关开、电脑离开再接入、Windows 重启换端口。每次等待旧会话失效，再确认不需要重新配对。另在已经启用后台在线的测试环境锁屏复测，记录实际时长。
3. 两个方向各传输文本、图片、普通文件和包含嵌套文件的文件夹。读取接收端内容，逐文件比对源与落盘文件的 SHA-256，核对目录层级。仅用合成事件验证授权目标收到验证码、未授权目标收不到。

分别记录真实热点、模拟器热点和回环测试的结果。模拟器宿主别名单播无法证明物理网卡收到广播。日志中只保留状态、时间、校验结果及必要的测试环境信息。
