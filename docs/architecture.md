# InkSense 系统架构设计

InkSense 的核心产品形态是面向创作者的**带屏数位屏（Pen Display）**：将华为 MatePad 11.5S + M-Pencil 变成 Windows 电脑的低延迟、高清晰度手绘屏，支持**镜像指定显示器**与**原生 3:2 独立扩展副屏**双模式。

---

## 1. 端到端分层架构

```text
+-------------------------------------------------------------------------+
|       Android / HarmonyOS Client (Kotlin + Jetpack Compose M3)          |
|  - Compose UI Chrome    : 连接大厅、配对引导、设置页、可折叠半透明快捷条 |
|  - SurfaceView Canvas   : AndroidView 承载零拷贝 MediaCodec 硬解与合成  |
|  - LocalInkOverlay      : 120/144Hz 本地瞬时光标 + 可选淡色预测笔迹层     |
|  - InputCollector       : 原始 MotionEvent 240Hz 历史采样/倾角/防误触    |
|  - ConnectionManager    : USB (ADB TCP) 即插即用 + Wi-Fi mDNS 自动发现    |
+-----------------------------------+-------------------------------------+
                                    |
         Control/Input Channel      |      Video Media Channel
     (USB TCP:19527 / Wi-Fi UDP)    |   (USB TCP:19528 / Wi-Fi UDP)
         ISKP v1 (CRC32 + ACK)      |     ISKP v1 VIDEO_CHUNK / FEEDBACK
                                    v
+-------------------------------------------------------------------------+
|               Windows Host (C# + Avalonia UI / .NET 10)                 |
|  - Studio UI & Tray     : Skia 暗色工作室面板 + 托盘常驻 + 折叠诊断抽屉  |
|  - DisplayManager       : 显示器枚举 + Virtual Display Driver (3:2副屏)  |
|  - SessionManager       : 会话握手、配对令牌、USB/Wi-Fi 切换、心跳监控    |
|  - AppProfileRouter     : 前台进程监控 -> 自动切换预设并推送 PROFILE_SYNC |
|  - InputEngine          : Windows Ink (PT_PEN + PT_TOUCH) 注入 + 看门狗  |
+-----------------------------------+-------------------------------------+
                                    | P/Invoke (稳定扁平 C ABI)
                                    v
+-------------------------------------------------------------------------+
|                    Core Native Engine (Rust cdylib)                     |
|  - Protocol Codec       : ISKP v1 帧编解码、IEEE CRC32、严格边界与 NaN 校验|
|  - Pen Signal Pipeline  : 压感曲线插值、轻度防抖平滑、坐标映射与等比换算   |
|  - Video Capture/Encode : windows-rs DXGI 采集 + Media Foundation 硬编  |
|  - Still Refiner        : 静止画面检测 + 高清/无损细节补帧编码             |
+-------------------------------------------------------------------------+
```

### 1.1 客户端与宿主技术栈约定

- **原生核心引擎（`core/`）**：**Rust**（`cdylib` 输出 `inksense_core.dll` + 独立可测纯 Rust crate）。
  - 利用 Rust 的内存安全、强类型与穷举模式匹配承载高频二进制协议编解码、严格边界校验、压感曲线与 One-Euro 防抖算法，通过 `cargo test` 零配置验证 ISKP v1 黄金向量；
  - 借助微软官方 `windows-rs` 调用 DXGI Desktop Duplication、D3D11 HDR→SDR 色调映射与 Windows Media Foundation 硬件 MFT（统一覆盖 NVIDIA / AMD / Intel 显卡 HEVC/H.264 硬编），导出稳定扁平 `extern "C"` ABI（可配合 `csbindgen` 自动生成 C# P/Invoke 绑定）。
- **Windows 桌面宿主（`windows/`）**：`C# (.NET 10) + Avalonia UI`。
  - 利用 Avalonia 原生 Skia 渲染构建高精度暗色工作室界面、可视化压感曲线编辑器与内置试笔板；
  - 托盘常驻内存低（约 60–90MB），避免与 Photoshop / Blender 争抢内存，并通过稳定扁平 C ABI（P/Invoke）调用 `core/` Rust 引擎及 Win32 `InjectSyntheticPointerInput` / `SetWinEventHook` 接口。
- **Android / HarmonyOS 客户端（`android/`）**：`Kotlin 2.x + Jetpack Compose (Material 3 Expressive)`。
  - 采用现代化模块与工程规范：`gradle/libs.versions.toml` 统一版本管理、多模块（`:protocol` 纯 JVM 协议与单测、`:designsystem` 视觉 Token 与通用组件、`:app` 应用与交互）、Hilt 依赖注入、Coroutines + `kotlinx-collections-immutable`、DataStore Preferences、Timber 日志、Spotless (`ktlint`) + Detekt 静态检查，目标 `minSdk 26` / `arm64-v8a`；
  - **零妥协性能隔离**：大厅、配对、设置与可折叠快捷条全面采用 Compose 声明式 UI；全屏数位屏画布由 `AndroidView` 承载原生 `SurfaceView`（零拷贝接收 `MediaCodec` 硬解帧与原始 240Hz `MotionEvent` 历史采样/倾角/防误触），完全绕开 Compose 重组开销。

---

## 2. 传输与连接架构（USB 主力 + Wi-Fi 自动发现）

为避免大体积视频关键帧（IDR）阻塞高频笔触与按键输入，数据链路拆分为**双逻辑通道**，但共享完全一致的 **ISKP v1 二进制帧封装**：

1. **USB 有线直连（主力模式）**：
   - Windows 宿主内置轻量 ADB 设备监听（无需用户手输命令），检测到 MatePad 插入且授权后自动建立两条 `adb reverse` TCP 隧道（控制/输入端口 `19527`、视频流端口 `19528`）。
   - 优势：带宽充裕（50~150 Mbps+）、几乎零抖动、天然顺序可靠、且同步给平板供电。
   - 信任策略：仅绑定本机回环（`127.0.0.1`），默认视为可信物理连接，免二次配对码。
2. **Wi-Fi 局域网模式（无线补充）**：
   - **自动发现**：Windows 宿主在局域网广播 mDNS（`_inksense._udp.local`）及 UDP 发现信标（端口 `19529`），携带主机名、服务端口与能力位；平板大厅直接以卡片展示在线电脑，点击即连，无需手输 IP。
   - **可靠语义保障**：Wi-Fi 下控制与输入通道走 UDP。普通高频 `PEN_BATCH(MOVE / HOVER)` 与 `TOUCH_FRAME(MOVE)` 采用尽力交付 + 序号去重；**关键边沿事件**（`HELLO`、`BYE`、`KEY_EVENT`、`PROFILE_SYNC`、`PEN_BATCH(DOWN_START / UP_END)`、`TOUCH_FRAME(DOWN / UP)`）置位 `FLAG_ACK_REQUIRED`，由接收方回 `ACK`，发送方在 20/40/80ms 内轻量重传（最多 4 次），彻底消除“撤销失灵”或“抬笔/松键丢包卡键”。
   - **局域网安全边界**：首次 Wi-Fi 配对采用 6 位一次性配对码（或主机 UI 一键允许 + 扫码），配对成功后生成 64 位会话/设备令牌保存于本地；每会话由宿主分配唯一 `sessionId`，客户端重启或断线重连后自动分配新 `sessionId` 并安全重置 `seq`。

---

## 3. 画面采集、显示模式与低延迟清晰度策略

### 3.1 双显示模式与横竖屏 / 多屏工作流
- **镜像模式（默认零驱动可用）**：枚举 Windows 现有物理显示器，使用 DXGI Desktop Duplication 捕获指定屏幕画面；当电脑屏（如 16:9）与 MatePad（3:2）比例不一致时，平板端等比居中显示（黑边区域严格屏蔽笔触坐标，避免画圆变椭圆）。
- **独立扩展副屏模式（无黑边原生体验）**：
  - 集成成熟的开源虚拟显示器驱动（如 MikeTheTech Virtual Display Driver），宿主提供状态检测与一键安装引导，不自研高风险内核驱动。
  - **默认横屏 + 舒适 DPI**：默认启用 MatePad 11.5S 原生 **3:2 横屏**（推荐 `2100×1380` 或原生 `2800×1840` @ 60/120Hz），并自动应用 **150%–175%** 舒适 Windows DPI 缩放，保证 Photoshop / Affinity / Blender 的图标与菜单大小适合笔尖点按。
  - **手动一键竖屏**：不随平板重力感应乱晃自动旋转；创作者画竖版立绘/海报时，可在平板快捷菜单一键发送 `DISPLAY_REQ(SET_ORIENTATION=PORTRAIT)`，宿主动态将虚拟副屏切换为 **2:3 竖屏** 并下发 `DISPLAY_STATE` 通知平板无缝重排画布。
- **静默连续的多屏工作流（Calm Continuity）**：
  - **插线静默点亮**：USB-C 接入自动连上并点亮平板画布，Windows 宿主只在系统托盘图标亮起在线蓝点，绝不弹出主窗口抢占创作软件焦点；
  - **稳定副屏拓扑与空间记忆**：为 3:2 虚拟副屏维持持久稳定的显示器标识（固定 EDID / 拓扑 ID），充分利用 Windows 11 原生多显示器窗口位置记忆——第一次将 PS / Affinity / Blender 拖到平板后，拔线平滑收回主屏，下次再插线窗口自动回到平板原位；
  - **零默认全局热键**：不预设全局热键、不发明多余“送窗按钮”，避免与创作软件键位冲突；临时移窗顺应鼠标直接拖拽或 Windows 11 原生 `Win + Shift + ←/→`；
  - **拔线干脆归位**：断开连接或退出宿主时立即停用虚拟副屏，确保所有窗口平滑归位主屏、不留幽灵副屏；笔与实体鼠标共享连续跨屏物理光标。

### 3.2 色彩精度、HDR 兜底与视频清晰度策略
- **精准 sRGB + HDR 自动兜底**：
  - 3:2 虚拟副屏默认工作在精准 **SDR sRGB** 色彩空间，保证 PS / Affinity 画面与成图色彩一致；
  - 镜像已开启 Windows 11 HDR 的物理主屏时，DXGI 采集管线自动检测 FP16 HDR 表面并在编码前完成 GPU 色调映射（HDR -> SDR sRGB），杜绝平板画面发灰或高光过曝。
- **实时动态流**：优先使用显卡硬件编码（NVENC / AMF / Intel QSV / Windows Media Foundation）输出 **HEVC (H.265)**（硬件不支持时自动降级 H.264），采用低延迟 CBR/VBR、零 B 帧、超低缓冲直出到 Android `MediaCodec` Surface。
- **静止高清补帧（Still-Frame Refinement）**：
  - 常规 4:2:0 视频编码在画面静止时容易让 Photoshop / Affinity / Blender 的细矢量线、红蓝选区线与小号文字发糊。
  - 编码引擎检测画面连续静止约 150~250ms 后，自动触发一次高清晰度/无损静止帧（或局部脏矩形 tile，经 `VIDEO_CHUNK` 携带 `FLAG_STILL_REFINEMENT` 标志下发），平板端叠加刷新，确保停笔端详画面时文字与线条如原生屏幕般锐利。
- **丢包恢复**：无线弱网解码丢帧时，平板通过 `VIDEO_FEEDBACK(REQUEST_IDR)` 请求立刻补发关键帧，避免花屏持续。
- **明确非目标（音频边界）**：不转发 Windows 电脑音频，电脑声音继续走 PC 耳机或音箱，保持零音画同步负担与极致输入低延迟。

### 3.3 平板端本地光标与预测笔迹层
- 在视频 Surface 上方叠加一层独立轻量透明绘图层（120/144Hz 刷新）：
  - **本地瞬时光标（默认开启）**：M-Pencil 悬停或落笔瞬间立即在笔尖处渲染极简准星/光环，无需等待视频往返。
  - **淡色预测笔迹层（可选开关）**：勾线场景下可在落笔瞬间以极淡线条补齐最近 15~30ms 的笔迹，随真实视频帧到达平滑淡出；厚涂/复杂材质笔刷用户可一键关闭预测笔迹，仅保留本地光标。

---

## 4. 输入管线：Windows Ink 笔触、原生多指触控与防误触

### 4.1 笔输入状态机与信号处理
1. **Android 端采集**：读取 `MotionEvent` 的 `TOOL_TYPE_STYLUS` / `TOOL_TYPE_ERASER` 全量历史采样点（含每点相对时间偏移 `dtUs`），解析归一化坐标、真实压感、`AXIS_TILT` + `AXIS_ORIENTATION` 分解的 `tiltXRad`/`tiltYRad`，以及 M-Pencil 笔杆双击事件。
2. **Rust Core 信号管线**：
   - **压感曲线**：支持预设（轻手 / 标准 / 重手）与多控制点样条/Gamma 映射，输出平滑单调的 `[0.0, 1.0]` 压感值。
   - **轻度防抖平滑（可选）**：基于速度自适应的轻量 One-Euro Filter，仅抑制慢速画斜线时的硬件高频锯齿，快速甩笔时零拖尾。
   - **高精度坐标映射**：把归一化 `[0.0, 1.0]` 精确映射到目标显示器的物理像素坐标与 Windows HIMETRIC 亚像素坐标，正确处理多显示器虚拟桌面负原点与混合 DPI。
3. **Windows Ink 注入引擎**：
   - 使用 `CreateSyntheticPointerDevice(PT_PEN)` + `InjectSyntheticPointerInput` 原生注入 `POINTER_PEN_INFO`（压感 `0..1024`、倾角 `-90..+90°`、悬停 `INRANGE`、落笔 `INCONTACT`、橡皮擦与侧键标志）。
   - 严格状态机：`OUT_OF_RANGE` → `HOVERING` → `CONTACT` 严格配对，杜绝悬空残留按下状态。

### 4.2 原生多指触控透传与防手掌误触
- **防手掌误触（Android 侧主防）**：
  - 只要 M-Pencil 处于悬停或接触状态，或抬笔后的冷却窗口内（默认 150ms），强制丢弃所有手指触控事件；
  - 过滤超大接触面积（`AXIS_TOUCH_MAJOR` 异常）的手掌压屏事件。
- **分软件触控策略（由 `PROFILE_SYNC.touchPolicy` 控制）**：
  - **Photoshop 2025 / Affinity（默认 `NATIVE_TOUCH`）**：通过 `TOUCH_FRAME` 透传到 Windows `CreateSyntheticPointerDevice(PT_TOUCH)`，直接驱动软件原生的双指捏合缩放、画布旋转与平移，丝滑度等同原生触屏设备。
  - **Blender 5.x（默认 `GESTURE_SHORTCUTS` 或 `PEN_ONLY`）**：鉴于 Blender 对 Windows 触屏手势支持较弱，可将双指手势映射为视图轨道旋转/平移/缩放，或切换为纯笔防误触 + 侧边快捷条操作。

---

## 5. 语义快捷键与前台软件自动预设路由

平板端**不硬编码具体快捷键**，只发送统一语义指令 ID（见 `docs/protocol-v1.md`）；Windows 宿主监听系统前台窗口进程变化（`EVENT_SYSTEM_FOREGROUND`），自动匹配预设并向平板下发 `PROFILE_SYNC` 更新侧边快捷条文案。

| 语义指令 | `cmdId` | Affinity 预设 | Photoshop 2025 预设 | Blender 5.x 预设 |
| --- | --- | --- | --- | --- |
| 撤销 | `1 (UNDO)` | `Ctrl+Z` | `Ctrl+Z` | `Ctrl+Z` |
| 重做 | `2 (REDO)` | `Ctrl+Y` | `Ctrl+Shift+Z` | `Ctrl+Shift+Z` |
| 导航按住 | `3 (NAV_HOLD)` | 按住 `Space`（平移） | 按住 `Space`（抓手） | 按住鼠标中键（旋转视角） |
| 工具 A | `4 (TOOL_A)` | `B`（画笔） | `B`（画笔） | 可配置（默认画笔） |
| 工具 B | `5 (TOOL_B)` | `E`（橡皮擦） | `E`（橡皮擦） | 按住 `Shift`（雕刻平滑） |
| 取消 | `6 (CANCEL)` | `Esc` | `Esc` | `Esc` |
| 右键 | `7 (RIGHT_CLICK)` | 鼠标右键 | 鼠标右键 | 鼠标右键 |
| 确认 | `8 (ENTER)` | `Enter` | `Enter` | `Enter` |
| 修饰键 A | `9 (MOD_A)` | 按住 `Shift` | 按住 `Shift` | 按住 `Shift`（平移/平滑） |
| 修饰键 B | `10 (MOD_B)` | 按住 `Ctrl` | 按住 `Ctrl` | 按住 `Ctrl`（雕刻反向） |
| 修饰键 C | `11 (MOD_C)` | 按住 `Alt`（吸色） | 按住 `Alt`（吸色） | 按住 `Alt` |
| 笔刷缩小 | `12 (BRUSH_DEC)` | `[` | `[` | `[` 或 `F` 缩放 |
| 笔刷放大 | `13 (BRUSH_INC)` | `]` | `]` | `]` |
| 缩放/滚轮步进 | `14 (ZOOM_STEP)` | `Ctrl+滚轮`（带符号 `param`） | `Ctrl+滚轮`（带符号 `param`） | 滚轮缩放（带符号 `param`） |
| M-Pencil 笔杆双击 | `15 (PEN_DOUBLE_TAP)` | 切换画笔/橡皮擦（可自定义） | 切换画笔/橡皮擦（可自定义） | 撤销或切换平滑（可自定义） |

> 注：除内置语义指令（`cmdId = 1..99`）外，协议预留 **`100..255` 为完全自定义用户槽位**。创作者可在 Windows 宿主 Avalonia 面板中为任意软件新增自定义快捷按钮（绑定任意键盘组合键/鼠标键、自定义中文短名、点按或按住模式），自动经 `PROFILE_SYNC` 同步至平板，并支持按软件导出/导入 JSON 预设文件；同时支持随时手动锁定预设。

---

## 6. 可靠性与安全边界

1. **防卡死看门狗**：输入流活跃时间超过 `watchdogMs`（默认 `800ms`）且仍有笔尖接触、触控接触或按键按住时，立即强制补发全部释放事件（笔 UP、触控 CANCEL、键盘/鼠标松开）。
2. **退出与异常清理**：宿主关闭、切换显示模式、断开连接或收到 `BYE` 时，统一释放所有合成输入设备状态、虚拟键状态与原生 Rust 句柄。
3. **测试安全预览模式**：Windows 宿主内置压感/笔迹自测画板，支持一键暂停系统级注入以安全调试压感曲线与防抖效果。
4. **零系统侵入**：不创建 VPN 接口、不修改系统路由表、不占用 Android VPN 槽位、不依赖未签名自研内核驱动。
5. **跨语言协议一致性**：`protocol/protocol-v1.json` 与 `protocol/vectors/vectors.txt` 作为 Rust、C#、Kotlin 三方编解码的唯一契约，任何协议字段变更必须同步通过三方黄金向量测试。
