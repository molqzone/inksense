# InkSense.Host

Windows x64 桌面宿主采用 .NET 10、Avalonia 11 和 Rust 原生引擎。建议使用 Windows 10 22H2 或 Windows 11，显卡需支持 D3D11 和 Media Foundation 硬件编码。高刷、HDR 与不同 DPI 组合应在目标设备上验收。

## 本地开发

在仓库根目录使用 PowerShell 运行以下命令。完整构建也可以直接运行 `./scripts/build.ps1 -SkipAndroid`。

```powershell
cargo build --release --locked --manifest-path core/Cargo.toml
dotnet run --project windows/InkSense.Tests -c Release
dotnet run --project windows/InkSense.Host -c Release
```

宿主构建时复制 `core/target/release/inksense_core.dll`。若缺少该文件，界面会显示提示，压感仅作线性分段映射，防抖不可用，画面使用 PNG 兼容模式。发布目录需要保留所有依赖文件。程序接受 `--tray` 静默启动，也可使用 `--render panel.png` 在不启动 ADB 和监听端口的情况下渲染工作室。

## 操作与故障排查

- **连接**　请确认 Windows 宿主和 Android 客户端都在运行，只有一台授权的 USB 设备。ADB 查找顺序为宿主目录下的 platform-tools、ANDROID_HOME、ANDROID_SDK_ROOT、用户 Android SDK 和 PATH。Wi-Fi 需要可信网络，使用 [互操作约定](../docs/interop.md) 所列端口。宿主不自动修改防火墙。
- **试笔**　「安全试笔」暂停对绘图软件的系统输入，试笔板会显示压感粗细及倾角。可上下拖动压感曲线的三个控制点，或选用轻手、标准、重手预设。若绘图软件以管理员身份启动，普通权限宿主可能无法向其注入输入。
- **软件预设**　自动跟随通用、Photoshop、Affinity 与 Blender。手选或编辑后锁定，勾选「自动跟随」恢复。点击快捷条行可修改标签、键盘鼠标组合、点按或按住模式，也可以添加自定义槽位或移除现有槽位。每个预设最多同步 12 项。键名可用 `Ctrl+Shift+Z`、`MouseMiddle`、`Wheel`、`VK_BA` 等，笔杆双击额外支持 `B/E`。导出当前预设即可获得可编辑的 JSON 示范，导入会替换相同编号的预设。
- **画质**　平衡、清晰和流畅分别请求 60 fps / 40 Mbps、60 fps / 80 Mbps、120 fps / 60 Mbps。编码器和桌面刷新决定实际输出，静止时无需连续发送。无可用硬编时使用最高 5 fps 的 PNG 兼容模式，带宽和 CPU 占用可能较高。HDR 路径不使用 GDI 静止补帧。
- **多屏**　通过「3:2 独立扩展屏」中的引导打开 Virtual Display Driver 发布页，在系统中安装和配置驱动。已有活动虚拟屏会直接复用。若只有未启用的 VDD，宿主会尝试在桌面右侧临时启用驱动提供的 2100×1380 或 2800×1840 模式，断开时停用，下次建立视频连接时按偏好重新启用。可使用 Windows 显示设置调整 150% 或 175% 缩放。方向切换仅适用于识别出的非主屏虚拟输出。若用户自行修改排列或参数，宿主将保留用户的配置。物理显示器热插拔后点击「刷新屏幕」。
- **诊断**　展开底部抽屉查看帧率、RTT、码率、样本数、重传与错误，并可手动导出。设置与预设保存在 `%LOCALAPPDATA%\InkSense`。无线凭据文件 `paired-device` 不应分享。「忘记平板」可撤销绑定。
- **退出**　关闭面板仅隐藏窗口。通过托盘右键退出宿主。登录时自动启动由「外观与启动」中的可选开关管理，仅修改当前用户的 Run 项。
