# InkSense

> [!NOTE]
> **当前状态**　阶段 1 开发预览版。已有 Windows x64 宿主、Rust 原生引擎和 Android 调试 APK 的源码与构建脚本。协议、回环通信、输入状态机与合成图像硬编可自动测试。平板实测帧率、延迟、笔感与色准尚待验证。下文「产品目标」与路线图包含尚未交付的功能。

将 Android / HarmonyOS 平板（当前以 **华为 MatePad 11.5S + M-Pencil** 为核心目标设备）变成 Windows 原生高刷、低延迟、带压感与倾角的**专业数位屏（Pen Display）**的开源工程。

- **核心定位**：所见即所得的带屏数位屏（无盲画适应期），同时支持**镜像主屏/指定屏**与**匹配平板 3:2 原生比例的独立扩展副屏**。
- **目标软件**：Affinity (Pixel / Vector)、Adobe Photoshop 2025、Blender 5.x（以及 Krita 等原生支持 Windows Ink 的专业创作软件）。
- **设计理念**：面向创作者的 **Linear Obsidian** 暗色工作室体验 + 静默无打扰多屏流转 + 模块化、协议版本化、可自动化跨语言验证的正经工程。

## 快速开始

1. 在 Windows x64 安装 Rust stable（含 MSVC 构建工具与 Windows SDK）、.NET 10 SDK、Python 3、JDK 17 或 21、Android SDK Platform 35、Build Tools 35.0.0 和 Platform Tools。设置 `JAVA_HOME` 和 `ANDROID_HOME`。用 PowerShell 在仓库根目录运行 `./scripts/build.ps1`。脚本会校验协议、运行测试、构建原生 DLL 并生成两端程序。首次构建需要联网。
2. 运行 `dist/InkSense.Host/InkSense.Host.exe`，保留同目录的 DLL 和运行时文件。默认镜像主屏，首次试用建议先勾选「安全试笔」。关闭主窗口会缩到托盘，完全退出请用托盘菜单。
3. 将 `dist/InkSense-debug.apk` 安装到支持 Android 应用的平板上。开启 USB 调试，用数据线连接并在平板确认授权，打开平板上的 InkSense。宿主会自动寻找一台已授权的 USB 设备并建立两条 ADB 隧道。若提示找不到 ADB，请将 `platform-tools` 放在宿主程序目录，或设置 `ANDROID_HOME` 或 `PATH`。
4. 在平板有效画面区书写，观察电脑端试笔板、压力百分比和倾角。调好压感曲线后关闭「安全试笔」，切换到目标绘图软件。在平板轻触快捷条手柄可收起，长按可打开画布菜单。
5. 如需无线连接，在宿主「无线配对」中开启无线，从平板大厅选择电脑并输入六位码。无线默认关闭。**限可信局域网使用**，ISKP v1 没有加密，配对码、令牌、输入与画面在链路上可见。请勿开放公网端口。详见[连接与互操作约定](docs/interop.md)。

### 构建与验收

| PowerShell 命令 | 作用 |
| --- | --- |
| `./scripts/build.ps1` | 完整测试并发布自包含 Windows 目录与 Android 调试包 |
| `./scripts/build.ps1 -TestOnly` | 三端黄金向量、输入与传输回归、Android 静态检查，不打包 |
| `./scripts/build.ps1 -SkipAndroid` | 仅构建和测试 Rust 与 Windows |
| `./scripts/build.ps1 -Gpu` | 额外对合成图像验证 H.264、HEVC 和请求关键帧，需要对应的 GPU 编码能力 |
| `python tools/gen_vectors.py --check` | 只读校验仓库中的黄金向量 |

运行回环测试前请退出正在使用 19527 和 19528 端口的宿主，否则测试会报告跳过。测试使用模拟输入，不会移动系统光标或向前台程序发送按键。更多说明见 [Rust 引擎](core/README.md)、[Windows 宿主](windows/README.md) 和 [Android 客户端](android/README.md)。

### 本版边界

- 需要可运行 Android APK 的系统。M-Pencil 双击依赖固件公开笔尾按键事件。未实现厂商专有手势接口、应用内扫码和 HarmonyOS NEXT 原生客户端。
- 优先使用 HEVC，再尝试 H.264。硬编不可用时降级为低帧率 PNG。SDR 静止补帧使用整屏 PNG。60/120 fps 是目标档位，实际表现取决于显示器、显卡、网络与平板解码器。
- 虚拟扩展屏依赖另行安装的 Virtual Display Driver。显示模式与缩放受驱动和 Windows 设置约束。尚无自动 DPI 配置、驱动安装包、签名发布和自动更新。

## 产品目标

1. **双显示模式与静默连续多屏**：
   - 默认零驱动即可镜像电脑主屏或指定显示器开画（开启 Win11 HDR 时自动 GPU 色调映射为精准 sRGB，防发灰过曝）；
   - 集成开源虚拟显示器驱动引导（Virtual Display Driver），一键开启匹配 MatePad 11.5S 原生 **3:2 无黑边**（支持快捷手动切换 **2:3 竖屏**）的独立扩展副屏与舒适 150%–175% DPI；
   - 插线静默就绪不弹窗，利用固定虚拟屏拓扑实现 Windows 11 原生窗口空间记忆，拔线自动安全停用副屏归位窗口。
2. **清晰度与跟手度平衡的画面管线**：
   - DXGI 桌面零拷贝采集 + 显卡硬件 HEVC（H.264 降级）高帧率（60/120fps）推流 + Android `MediaCodec` Surface 零拷贝直出；
   - **静止高清补帧**：画面停止变化后自动补发高清/无损细节帧，避免 4:2:0 色度抽样导致细线条、红蓝图标与小字发糊；
   - **低延迟本地反馈**：平板端提供 120/144Hz 本地悬停/落笔光标与可选的淡色瞬时预测笔迹层，消除高刷屏下的落笔拖影感。
3. **原生压感、倾角与多指触控体验**：
   - Windows Ink (`PT_PEN`) 原生注入，完整支持压感、倾角、悬停、侧键/橡皮擦与 **M-Pencil 笔杆双击**按软件自定义；
   - 内置可视化**压感曲线编辑器**（轻/标准/重手预设 + 自定义控制点）与轻度 One-Euro 笔迹防抖；
   - 支持 **Windows 原生多点触控 (`PT_TOUCH`) 透传**（PS / Affinity 双指捏合缩放、平移、旋转丝滑跟手），配合平板端严格防手掌误触。
4. **随软件自动切换且完全可自定义的极简快捷条**：
   - Windows 宿主自动识别当前前台软件（Photoshop / Affinity / Blender），实时向平板下发预设与按钮文案，支持任意自定义键鼠槽位与 JSON 预设导入导出；
   - 平板侧边可吸附左右边缘、可收起、落笔时自动变淡的半透明悬浮快捷条。
5. **USB 主力即插即用 + Wi-Fi 自动发现**：
   - 插上 Type-C 线通过 ADB 隧道自动高码率直连（零配置、超低抖动且同步充电）；
   - 拔线时通过局域网自动发现按电脑名称一键连接，无需手输 IP；Wi-Fi 下关键控制与起落笔带轻量 ACK 重传防卡键。

## 仓库结构（Monorepo）

### 已就绪（规范与黄金向量）
- [`docs/architecture.md`](docs/architecture.md)：端到端系统架构（画面管线、虚拟副屏、输入注入、双通道传输与容错）。
- [`docs/ux-design.md`](docs/ux-design.md)：双端共享视觉体系（Linear Obsidian × Crisp Paper）与交互规范。
- [`docs/protocol-v1.md`](docs/protocol-v1.md)：ISKP v1 二进制协议唯一规范（14 种消息类型、CRC32 与严格拒绝规则）。
- [`protocol/protocol-v1.json`](protocol/protocol-v1.json) & [`protocol/vectors/vectors.txt`](protocol/vectors/vectors.txt)：机器可读协议元数据与 **27 条 OK + 21 条 BAD 跨语言黄金测试向量**。
- [`tools/gen_vectors.py`](tools/gen_vectors.py)：确定性黄金测试向量生成与自检脚本。

### 代码模块
- `core/`：**Rust** 核心引擎（ISKP v1 编解码、CRC32、压感曲线与 One-Euro 防抖、坐标映射、基于 `windows-rs` 的 DXGI 采集 / HDR 色调映射 / Media Foundation 硬件编码与静止高清补帧；Cargo 构建，产出 `cdylib` `inksense_core.dll` 与 `cargo test` 单测）。
- `windows/`：**C# (.NET 10) + Avalonia UI** 桌面宿主 `InkSense.Host`（基于 Skia 的暗色工作室托盘面板、Windows Ink 笔/触控注入引擎、防卡键看门狗、前台软件自动预设路由、虚拟副屏引导）。
- `android/`：**Kotlin 2.x + Jetpack Compose (Material 3 Expressive)** 原生 Android 客户端（Version Catalog + Hilt + Coroutines + DataStore + Spotless/Detekt，`minSdk 26` / `arm64-v8a`），拆分为纯 JVM 可单测的 `:protocol`、共享视觉层 `:designsystem` 与 `:app`；画布由 `AndroidView` 承载原生 `SurfaceView` 实现零拷贝 `MediaCodec` 硬解与 240Hz 原始笔触/多指采集。
- [`scripts/build.ps1`](scripts/build.ps1)：一键构建、三端黄金向量回归与自动化自测脚本。

## 重新生成协议黄金向量

```bash
python tools/gen_vectors.py
```

## 路线图

- **阶段 1（核心数位屏闭环）**：
  - ISKP v1 协议与三端黄金向量验证（Rust / C# / Kotlin）；
  - USB（ADB TCP）主力直连 + Wi-Fi（UDP + mDNS 自动发现）混合传输；
  - DXGI 镜像捕获 + HDR 自动色调映射 + HEVC/H.264 硬件编解码实时画面传输；
  - Windows Ink 原生压感/倾角/多指触控注入、防卡死看门狗、暗色工作室 Avalonia 宿主与可折叠 Compose 快捷条（随前台软件自动同步预设）。
- **阶段 2（专业工作站完整体验）**：
  - 集成开源虚拟显示器驱动（Virtual Display Driver）一键引导，支持 MatePad 原生 3:2 横屏 / 2:3 竖屏无黑边独立扩展副屏与窗口空间记忆；
  - 画面静止高清/无损补帧（消除细线与 UI 文本色度发糊）；
  - 平板端本地瞬时光标与可选淡色预测笔迹层；
  - 可视化压感曲线编辑器、One-Euro 防抖平滑与自定义快捷键槽位导入导出。
- **阶段 3（分发与生态完善）**：
  - 正式安装程序（事务化防火墙与虚拟副屏组件引导）、开机托盘常驻、自动更新与签名分发；
  - 按需评估老旧软件兼容层（如 Wintab / VHF 虚拟驱动）。
