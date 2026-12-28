# InkSense

> [!NOTE]
> **当前状态**：架构设计、双端视觉与交互规范、ISKP v1 二进制协议及跨语言黄金测试向量已冻结完成；即将进入阶段 1 代码实现。

将 Android / HarmonyOS 平板（当前以 **华为 MatePad 11.5S + M-Pencil** 为核心目标设备）变成 Windows 原生高刷、低延迟、带压感与倾角的**专业数位屏（Pen Display）**的开源工程。

- **核心定位**：所见即所得的带屏数位屏（无盲画适应期），同时支持**镜像主屏/指定屏**与**匹配平板 3:2 原生比例的独立扩展副屏**。
- **目标软件**：Affinity (Pixel / Vector)、Adobe Photoshop 2025、Blender 5.x（以及 Krita 等原生支持 Windows Ink 的专业创作软件）。
- **设计理念**：面向创作者的 **Linear Obsidian** 暗色工作室体验 + 静默无打扰多屏流转 + 模块化、协议版本化、可自动化跨语言验证的正经工程。

## 核心特性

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

### 规划中模块（阶段 1 起落地）
- `core/`：**Rust** 核心引擎（ISKP v1 编解码、CRC32、压感曲线与 One-Euro 防抖、坐标映射、基于 `windows-rs` 的 DXGI 采集 / HDR 色调映射 / Media Foundation 硬件编码与静止高清补帧；Cargo 构建，产出 `cdylib` `inksense_core.dll` 与 `cargo test` 单测）。
- `windows/`：**C# (.NET 10) + Avalonia UI** 桌面宿主 `InkSense.Host`（基于 Skia 的暗色工作室托盘面板、Windows Ink 笔/触控注入引擎、防卡键看门狗、前台软件自动预设路由、虚拟副屏引导）。
- `android/`：**Kotlin 2.x + Jetpack Compose (Material 3 Expressive)** 原生 Android 客户端（Version Catalog + Hilt + Coroutines + DataStore + Spotless/Detekt，`minSdk 26` / `arm64-v8a`），拆分为纯 JVM 可单测的 `:protocol`、共享视觉层 `:designsystem` 与 `:app`；画布由 `AndroidView` 承载原生 `SurfaceView` 实现零拷贝 `MediaCodec` 硬解与 240Hz 原始笔触/多指采集。
- `scripts/`：一键构建、三端黄金向量回归与自动化自测脚本。

## 验证协议黄金向量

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
