# LocalBridge

**手机短信验证码直传电脑，桌面悬浮球一键复制。** [开启并授权](docs/guide.md#验证码快捷复制)后，Android 手机从新收到的短信通知中识别验证码，通过局域网只发给你指定的在线 Windows 电脑。

两端还可以互传原图、文件夹、文本和链接。无需注册账号，传输不经过云端。

**[下载 Windows 版](https://github.com/yixi0721/LocalBridge-OSS/releases/download/v1.0.2/LocalBridge-1.0.2-windows-x64-setup.exe)**　·　**[下载 Android 版](https://github.com/yixi0721/LocalBridge-OSS/releases/download/v1.0.2/LocalBridge-1.0.1-android.apk)**　·　[双端打包下载](https://github.com/yixi0721/LocalBridge-OSS/releases/download/v1.0.2/LocalBridge-Windows-1.0.2-Android-1.0.1.zip)　·　[版本说明](https://github.com/yixi0721/LocalBridge-OSS/releases/tag/v1.0.2)

https://github.com/user-attachments/assets/33686666-5829-4c01-91bb-732e181156e8

<sub>配乐 · Vaundy《東京フラッシュ》　｜　片中使用模拟通知演示验证码复制。</sub>

<details>
<summary>查看 Windows 和 Android 界面截图</summary>

<p align="center">
  <img src="docs/images/windows.png" width="73%" alt="Windows 首页，选择已配对的手机，发送文件、文件夹或文本">
  <img src="docs/images/android.png" width="21.7%" alt="Android 首页，选择电脑并查看最近的文件夹、链接和照片">
</p>

</details>

## 安装

| 设备 | 系统要求 | 安装方法 |
| --- | --- | --- |
| Windows 电脑 | Windows 10 22H2 或 Windows 11，x64 | 运行 1.0.2 安装程序，已包含 .NET 运行时。 |
| Android 手机 | Android 8.0 及以上 | 在手机上打开 1.0.1 APK，按系统提示安装。已装 1.0.1（16）无需重装。 |

v1.0.2 更新了 Windows 客户端，两端版本号不同是正常的。Windows 安装程序未做 Authenticode 签名。安装前请[校验下载文件](docs/guide.md#校验安装包)。

## 第一次传文件

1. **连到同一个网络。** 手机和电脑连接同一个 Wi-Fi，或让电脑连接手机的个人热点。打开两端的 LocalBridge。
2. **配对。** 在电脑上打开「设备 → 添加设备」，用手机上的「扫一扫」扫描二维码。也可以在「附近设备」里选择对方。核对两端显示的六位数字，完全一致时在两端点击「数字一致」。
3. **发送。** 在手机首页选中电脑，点「照片」选择原图并发送。在电脑上确认接收，打开「传输 → 打开照片目录」即可查看。反过来，把文件或文件夹拖进电脑主窗口就能发到手机。

## 日常使用

- **验证码一键复制**　在电脑的「设备」页选中手机，开启「验证码快捷复制」。在手机上将这台电脑设为「验证码接收电脑」。能否识别取决于 Android 系统和默认短信应用。[查看设置步骤与限制](docs/guide.md#验证码快捷复制)
- **文件夹和大文件**　保留目录层级，可暂停、继续，网络恢复后支持断点续传。照片和普通文件的保存位置可分别设置。
- **文本和链接**　在手机的系统分享菜单中选择 LocalBridge，或在电脑上点「发送文本」。用完可清空本机传输记录，已保存的文件会保留。
- **桌面悬浮球**　在 Windows「设置 → 桌面悬浮球」开启。拖入文件即可发送，单击小球可收起或恢复主窗口。

遇到问题可先看[找不到设备](docs/guide.md#找不到设备)、[锁屏后掉线](docs/guide.md#锁屏后掉线)或[查找接收文件](docs/guide.md#查找接收文件)。仍无法解决时，请[提交问题](https://github.com/yixi0721/LocalBridge-OSS/issues/new/choose)，不要附上配对二维码、验证码或私人文件。

## 参与项目

[构建与测试](docs/build.md) · [通信协议](protocol/v1.md) · [设计规范](design/README.md) · [贡献指南](CONTRIBUTING.md) · [私下报告安全问题](SECURITY.md)

LocalBridge 的原创代码采用 [MIT 许可证](LICENSE)。第三方依赖沿用各自的[许可与声明](THIRD_PARTY_NOTICES.md)，也可[单独下载声明包](https://github.com/yixi0721/LocalBridge-OSS/releases/download/v1.0.2/LocalBridge-1.0.2-notices.zip)。
