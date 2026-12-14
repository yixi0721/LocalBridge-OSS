# LocalBridge 双端设计系统

双端使用相同的状态词、色彩角色和线性图标，在各自的原生控件中实现。改动色彩角色时同步检查 [WPF 色板](../apps/windows/BridgeTheme.cs)和 [Compose 色板](../apps/android/app/src/main/java/com/localbridge/app/BridgeTheme.kt)。

| 色彩角色 | 浅色 | 深色 |
| --- | --- | --- |
| 页面背景 | `#F5F5F7` | `#1C1C1E` |
| 导航表面 | `#F8FAFF` | `#22242A` |
| 卡片 | `#FFFFFF` | `#262629` |
| 正文 | `#17181D` | `#F2F3F6` |
| 次要文本 | `#5D626D` | `#ABB0BC` |
| 分隔线 | `#DFE3EA` | `#3C3D45` |
| 主色 | `#007AFF` | `#007AFF` |
| 主要按钮底色 | `#0065D7` | `#0065D7` |
| 选中底色 | `#E7F2FF` | `#263952` |
| 选中文字与线条 | `#005EC4` | `#92C5FF` |
| 在线状态 | `#187849` | `#6CDB9C` |

选中项同时使用背景和勾选图标或导航语义，设备在线状态同时提供文字。正文卡片保留实底。Windows 使用半透明侧栏，弹窗打开时模糊主界面。Android 12 及以上的悬浮导航对下方页面取样并模糊，旧系统使用高不透明度底色。Windows 标题栏由系统绘制，并随应用外观配色。[Microsoft DWM 窗口属性](https://learn.microsoft.com/windows/win32/api/dwmapi/ne-dwmapi-dwmwindowattribute)

页面切换约 175～180 毫秒，主题切换约 210 毫秒。默认跟随系统，用户主动选择浅色或深色后保存到本端。线性图标在两端共用 24 单位参考坐标。

仅一台设备在线时自动选中，多台在线时由用户选择。传输区域随会话内演示记录出现。[演示二维码](pairing-preview.png)的内容为固定字串 `localbridge:preview`，用于检查二维码尺寸和对比度。演示场景的入口和验收步骤见 [构建与测试](../docs/build.md#模块-02-复测)。

实际配对时，Windows 的二维码使用白底，Android 提供「扫一扫」和「附近设备」两个入口。确认窗口突出设备名称与六位配对数字，提供「数字一致」和「拒绝」。设备设置集中显示设备名、四项权限与解除配对操作。

## Android 二级面板

文件与文本发送、传输记录详情和设备设置共用 [BridgeSheet](../apps/android/app/src/main/java/com/localbridge/app/BridgeSheet.kt)。顶部显示对象和关闭按钮，内容超出可用高度时可滚动。发送按钮固定在编辑区下方。只有从首页打开文本发送时自动调起键盘。

文件来源和权限开关整行可点。详情优先展示复制、打开等常用操作，删除记录和解除配对使用独立的红色操作。并排按钮在窄屏或大字号下改为上下排列。[面板复测](../docs/build.md#android-二级面板复测)

## Windows 桌面悬浮球

悬浮球中央复用主窗口的 BrandMark，蓝色底形裁成圆形。悬浮球默认直径 56 个逻辑像素。窗口位置保存为屏幕像素，展开时按工作区边界平移内容，保留待机球心。默认形态过渡 245 毫秒，内容淡入 190 毫秒。

悬浮球和系统托盘共用 [Windows 快捷菜单](../apps/windows/BridgeMenu.xaml)。两项等高、文字左对齐，使用卡片底色和细边框。鼠标悬停时用柔和的控件底色，键盘焦点另用清晰的圆角描边。菜单优先贴近触发位置，空间不足时换侧并在所在屏幕的工作区内调整位置，保留阴影空间。

[Windows Composition 背景画刷](https://learn.microsoft.com/uwp/api/windows.ui.composition.compositor.createhostbackdropbrush)采样窗口后方画面。窗口开启 [DWMWA_USE_HOSTBACKDROPBRUSH](https://learn.microsoft.com/windows/win32/api/dwmapi/ne-dwmapi-dwmwindowattribute)，按球体和面板的实际轮廓裁剪。背景窗口承载模糊，WPF 上层负责高光、标志、文字和输入。系统关闭透明效果、开启高对比度或背景画刷不可用时保留实色底。复现见[桌面模糊对照](../docs/build.md#桌面模糊对照)。
