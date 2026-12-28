# ISKP (InkSense Pen & Display Protocol) v1 规范

ISKP v1 是 InkSense 桌面宿主（Windows）与平板客户端（Android / HarmonyOS）之间的唯一二进制通信规范，同时承载**笔触压感/倾角、原生多指触控、语义快捷键、前台软件预设同步、会话心跳与视频/静止高清补帧流**。

---

## 1. 传输映射与通用帧格式

### 1.1 双逻辑通道
为防止大体积视频关键帧阻塞低延迟输入事件，传输层拆分为两条独立逻辑通道，均采用完全相同的 ISKP v1 帧格式：
- **控制与输入通道（默认端口 `19527`）**：承载 `HELLO`、`HELLO_ACK`、`ACK`、`PING`、`PONG`、`BYE`、`PEN_BATCH`、`TOUCH_FRAME`、`KEY_EVENT`、`PROFILE_SYNC`、`DISPLAY_REQ`、`DISPLAY_STATE`、`VIDEO_FEEDBACK`。
  - **USB 模式**：通过 `adb reverse` 走 TCP 流，按 `28 + header.payloadLen + 4` 精确切帧。
  - **Wi-Fi 模式**：走 UDP 数据报（一包一帧）。关键控制与边沿事件置位 `FLAG_ACK_REQUIRED`，由接收方回 `ACK`，未确认时按 20/40/80ms 轻量重传（最多 4 次）。
- **视频媒体通道（默认端口 `19528`）**：承载 `VIDEO_CHUNK`。
  - **USB 模式**：独立 TCP 流（每块最大负载 `<= 65536` 字节）。
  - **Wi-Fi 模式**：UDP 分片数据报（发送端建议每块 `<= 1150` 字节以避免 IP 分片）或降级 TCP。
- **局域网发现（默认端口 `19529`）**：Wi-Fi 下通过 mDNS（`_inksense._udp.local`）或轻量 UDP 信标发现主机名称与端口，不属于 ISKP 会话帧。

### 1.2 字节序与校验
- **字节序**：所有多字节整数与 IEEE-754 `float32` 均为 **小端序（Little-Endian）**；唯一例外是 4 字节魔数固定 ASCII 字节序列 `'I','S','K','P'`。
- **帧尾校验**：IEEE CRC32（反射多项式 `0xEDB88320`，初值 `0xFFFFFFFF`，最终异或 `0xFFFFFFFF`），覆盖 `[帧头起始 .. 负载末尾]`（共 `28 + payloadLen` 字节，不含 CRC 自身），小端附加在帧尾。

### 1.3 固定 28 字节帧头

| 偏移 | 长度 | 类型 | 字段 | 说明 |
| --- | --- | --- | --- | --- |
| 0 | 4 | bytes | `magic` | 固定 `'I','S','K','P'`（`49 53 4B 50` hex） |
| 4 | 1 | u8 | `version` | 固定 `1` |
| 5 | 1 | u8 | `msgType` | 消息类型 ID，见第 2 节 |
| 6 | 2 | u16 | `flags` | bit0(`0x0001`)=`ACK_REQUIRED`；bit1(`0x0002`)=`RETRANSMIT`；其余位保留置 0 |
| 8 | 4 | u32 | `sessionId` | 会话 ID；`HELLO` 阶段置 `0`，握手成功后填 `HELLO_ACK.assignedSessionId` |
| 12 | 4 | u32 | `seq` | 发送端单调递增序号（每会话每发送方向从 1 开始） |
| 16 | 4 | u32 | `payloadLen` | 负载字节数（不含 28B 帧头与 4B CRC） |
| 20 | 8 | u64 | `timestampUs` | 发送端单调时钟微秒时间戳 |

- **帧总长** = `28 + payloadLen + 4`（最小 32 字节）。
- **协议级最大允许 `payloadLen`**：`65536` 字节（各消息另有更严格的专属长度上限）。

---

## 2. 消息类型与负载定义

所有负载采用**无对齐填充的紧密打包（packed）布局**。

### 2.1 会话与链路控制（1..6）

#### `1` — `HELLO`（平板 -> 宿主）
客户端发起会话握手、上报屏幕参数与硬件能力。
- `0..1`: `screenWidthPx` (`u16 LE`) — 平板物理屏幕宽（如 `2800`）
- `2..3`: `screenHeightPx` (`u16 LE`) — 平板物理屏幕高（如 `1840`）
- `4..5`: `refreshRateHz` (`u16 LE`) — 平板刷新率（如 `144`）
- `6..9`: `clientCaps` (`u32 LE`) — 能力位掩码：
  - bit0(`1`): HEVC 硬解；bit1(`2`): H.264 硬解；bit2(`4`): HEVC 10-bit；bit3(`8`): 多指触控；bit4(`16`): 笔倾角；bit5(`32`): 笔悬停；bit6(`64`): 笔杆双击；bit7(`128`): USB 通道
- `10..17`: `authToken` (`u64 LE`) — USB 本地回环可置 `0`；Wi-Fi 下填已配对令牌或由 6 位配对码派生的令牌
- `18`: `nameLen` (`u8`, `0..64`)
- `19..19+nameLen-1`: `deviceNameUtf8` (`[nameLen]` bytes，有效 UTF-8)
- **精确长度**：`19 + nameLen` 字节。

#### `2` — `HELLO_ACK`（宿主 -> 平板）
宿主确认握手、分配 `sessionId` 并下发协商后的推流参数（固定 **24 字节**）：
- `0`: `status` (`u8`) — `0=OK`, `1=PAIRING_REQUIRED`, `2=AUTH_FAILED`, `3=BUSY`, `4=UNSUPPORTED_VERSION`
- `1`: `videoCodec` (`u8`) — `0=NONE`, `1=H264`, `2=HEVC`, `3=HEVC_10BIT`
- `2`: `displayMode` (`u8`) — `0=MIRROR`, `1=EXTENDED_VIRTUAL`
- `3`: `reserved` (`u8`, 置 `0`)
- `4..7`: `assignedSessionId` (`u32 LE`, `status=0` 时必须非 `0`)
- `8..9`: `streamWidthPx` (`u16 LE`)
- `10..11`: `streamHeightPx` (`u16 LE`)
- `12..13`: `streamFps` (`u16 LE`)
- `14..15`: `videoPort` (`u16 LE`, 默认 `19528`)
- `16..19`: `hostCaps` (`u32 LE`) — bit0(`1`): 静止高清补帧；bit1(`2`): 虚拟扩展副屏；bit2(`4`): 原生多指触控；bit3(`8`): 前台软件自动预设同步
- `20..23`: `watchdogMs` (`u32 LE`, 默认 `800`)

#### `3` — `ACK`（双向）
确认带 `FLAG_ACK_REQUIRED` 的可靠消息（固定 **8 字节**）：
- `0..3`: `ackedSeq` (`u32 LE`)
- `4..7`: `status` (`u32 LE`, `0=OK`)

#### `4` — `PING` 与 `5` — `PONG`（双向）
固定 **8 字节**：
- `0..7`: `clientTimestampUs` (`u64 LE`) — 接收方原样回传于 `PONG`，用于无时钟同步的精确 RTT 测量。

#### `6` — `BYE`（双向）
固定 **1 字节**：
- `0`: `reason` (`u8`) — `0=NORMAL`, `1=APP_EXIT`, `2=HOST_SHUTDOWN`, `3=WATCHDOG_TIMEOUT`, `4=REPLACED`

---

### 2.2 输入与预设同步（10..13）

#### `10` — `PEN_BATCH`（平板 -> 宿主）
固定 **10 字节子头** + `count` 个采样点（每点 **24 字节**）：

子头（10 字节）：
- `0..1`: `count` (`u16 LE`, 范围 `1..48`，保证单帧 UDP 总长 `<= 1194` 字节不跨 MTU 分片)
- `2`: `batchAction` (`u8`) — `0=MOVE`, `1=DOWN_START`, `2=UP_END`, `3=HOVER`, `4=LEAVE`
- `3`: `batchFlags` (`u8`) — bit0(`1`)=笔侧键按下；bit1(`2`)=橡皮擦/倒置笔尖；bit2(`4`)=M-Pencil 笔杆双击触发
- `4..7`: `batchId` (`u32 LE`)
- `8..9`: `reserved` (`u16 LE`, 置 `0`)

每个采样点（24 字节，5 × `f32 LE` + 1 × `u32 LE`）：
- `0..3`: `normX` (`f32 LE`, 有限值且在 `[0.0, 1.0]`，相对有效视频画布区归一化横坐标)
- `4..7`: `normY` (`f32 LE`, 有限值且在 `[0.0, 1.0]`)
- `8..11`: `pressure` (`f32 LE`, 有限值且在 `[0.0, 1.0]`，悬停/抬笔为 `0.0`)
- `12..15`: `tiltXRad` (`f32 LE`, 有限值且在 `[-1.571, +1.571]` 弧度)
- `16..19`: `tiltYRad` (`f32 LE`, 有限值且在 `[-1.571, +1.571]` 弧度)
- `20..23`: `dtUs` (`u32 LE`, 该采样点相对帧头 `timestampUs` 的微秒偏移，用于还原 Android 历史点时间间隔)

- **精确长度**：`10 + count * 24` 字节。
- **可靠性要求**：Wi-Fi UDP 下 `batchAction` 为 `DOWN_START(1)` 或 `UP_END(2)` 时必须置位 `FLAG_ACK_REQUIRED`。

#### `11` — `TOUCH_FRAME`（平板 -> 宿主）
用于原生多点触控透传（Photoshop / Affinity 双指缩放、旋转、平移），经平板端防手掌误触过滤后发送。

子头（4 字节）：
- `0`: `count` (`u8`, 范围 `1..10`)
- `1`: `touchFlags` (`u8`) — bit0(`1`)=`CANCEL_ALL`（全部触点强制取消，例如笔突然靠近屏幕时）
- `2..3`: `reserved` (`u16 LE`, 置 `0`)

每个触点（16 字节）：
- `0..1`: `pointerId` (`u16 LE`)
- `2`: `action` (`u8`) — `0=MOVE`, `1=DOWN`, `2=UP`, `3=CANCEL`
- `3`: `reserved` (`u8`, 置 `0`)
- `4..7`: `normX` (`f32 LE`, 有限值且在 `[0.0, 1.0]`)
- `8..11`: `normY` (`f32 LE`, 有限值且在 `[0.0, 1.0]`)
- `12..15`: `contactRadiusNorm` (`f32 LE`, 有限值且在 `[0.0, 1.0]`)

- **精确长度**：`4 + count * 16` 字节。

#### `12` — `KEY_EVENT`（平板 -> 宿主）
语义快捷键与自定义槽位指令（固定 **8 字节**）：
- `0..1`: `cmdId` (`u16 LE`)：
  - 内置语义指令（`1..99`）：`1=UNDO`, `2=REDO`, `3=NAV_HOLD`, `4=TOOL_A`, `5=TOOL_B`, `6=CANCEL`, `7=RIGHT_CLICK`, `8=ENTER`, `9=MOD_A`, `10=MOD_B`, `11=MOD_C`, `12=BRUSH_DEC`, `13=BRUSH_INC`, `14=ZOOM_STEP`, `15=PEN_DOUBLE_TAP`
  - 用户自定义槽位（`100..255`）：由 Windows 宿主在 `PROFILE_SYNC` 中动态分配标签与行为，对应创作者自定义的任意键鼠组合键
- `2`: `action` (`u8`) — `1=DOWN`, `2=UP`, `3=TAP`
- `3`: `modifiers` (`u8`) — bit0(`1`)=Ctrl, bit1(`2`)=Shift, bit2(`4`)=Alt
- `4..7`: `param` (`i32 LE`) — **有符号**扩展参数（如滚轮/缩放步数 `+1`/`-1`，无则 `0`）
- **可靠性要求**：Wi-Fi UDP 下必须置位 `FLAG_ACK_REQUIRED`。

#### `13` — `PROFILE_SYNC`（宿主 -> 平板）
当 Windows 前台软件切换或用户修改预设时下发，驱动平板自动刷新悬浮快捷条标签与触控策略：
- `0`: `profileId` (`u8`)
- `1`: `touchPolicy` (`u8`) — `0=NATIVE_TOUCH`, `1=GESTURE_SHORTCUTS`, `2=PEN_ONLY`
- `2`: `nameLen` (`u8`, `1..48`)
- `3..3+nameLen-1`: `profileNameUtf8` (`[nameLen]` bytes，有效 UTF-8，如 `"Photoshop"`)
- 紧接 1 字节：`slotCount` (`u8`, `0..12`)
- 随后重复 `slotCount` 个槽位，每个槽位：
  - `cmdId` (`u16 LE`, 内置 `1..99` 或自定义槽位 `100..255`)
  - `slotFlags` (`u8`) — bit0(`1`)=按住模式(`HOLD`)，bit1(`2`)=切换态(`TOGGLE`)
  - `labelLen` (`u8`, `1..24`)
  - `labelUtf8` (`[labelLen]` bytes，有效 UTF-8，如 `"自由变换"`)

#### `14` — `DISPLAY_REQ`（平板 -> 宿主）
平板端快捷菜单发起显示控制请求，例如一键切换横/竖屏或开关静止高清补帧（固定 **4 字节**）：
- `0`: `reqType` (`u8`) — `1=SET_ORIENTATION`, `2=SET_DISPLAY_MODE`, `3=SET_STILL_REFINE`
- `1`: `value` (`u8`)：
  - `reqType=1`：`0=LANDSCAPE (3:2)`, `1=PORTRAIT (2:3)`
  - `reqType=2`：`0=MIRROR`, `1=EXTENDED_VIRTUAL`
  - `reqType=3`：`0=OFF`, `1=ON`
- `2..3`: `reserved` (`u16 LE`, 置 `0`)
- **可靠性要求**：Wi-Fi UDP 下必须置位 `FLAG_ACK_REQUIRED`。

#### `15` — `DISPLAY_STATE`（宿主 -> 平板）
宿主完成显示模式、横竖屏旋转、分辨率或 DPI 变更后下发，通知平板刷新画布比例与状态提示（固定 **12 字节**）：
- `0`: `displayMode` (`u8`) — `0=MIRROR`, `1=EXTENDED_VIRTUAL`
- `1`: `orientation` (`u8`) — `0=LANDSCAPE`, `1=PORTRAIT`
- `2`: `videoCodec` (`u8`) — `0=NONE`, `1=H264`, `2=HEVC`, `3=HEVC_10BIT`
- `3`: `stateFlags` (`u8`) — bit0(`1`)=`HDR_TONEMAPPED_SDR`, bit1(`2`)=`STILL_REFINE_ON`
- `4..5`: `streamWidthPx` (`u16 LE`, `> 0`)
- `6..7`: `streamHeightPx` (`u16 LE`, `> 0`)
- `8..9`: `streamFps` (`u16 LE`, `> 0`)
- `10..11`: `dpiPercent` (`u16 LE`, 如 `150`、`175`、`200`)
- **可靠性要求**：Wi-Fi UDP 下必须置位 `FLAG_ACK_REQUIRED`。

---

### 2.3 视频流与清晰度反馈（20..21）

#### `20` — `VIDEO_CHUNK`（宿主 -> 平板，视频通道）
承载实时 H.264 / HEVC 编码单元或静止高清补帧（支持单帧或分片重组）。

子头（20 字节）+ 编码数据（`>= 1` 字节，且总负载 `<= 65536` 字节）：
- `0..3`: `frameId` (`u32 LE`, 单调递增视频帧号)
- `4..5`: `chunkIndex` (`u16 LE`, `0 <= chunkIndex < chunkCount`)
- `6..7`: `chunkCount` (`u16 LE`, `>= 1`)
- `8`: `codec` (`u8`) — `1=H264`, `2=HEVC`, `3=HEVC_10BIT`, `10=STILL_LOSSLESS`
- `9`: `frameFlags` (`u8`) — bit0(`1`)=`KEYFRAME_IDR`, bit1(`2`)=`STILL_REFINEMENT`, bit2(`4`)=`CODEC_CONFIG`
- `10..11`: `widthPx` (`u16 LE`, `> 0`)
- `12..13`: `heightPx` (`u16 LE`, `> 0`)
- `14..15`: `tileX` (`u16 LE`, 全屏帧置 `0`)
- `16..17`: `tileY` (`u16 LE`, 全屏帧置 `0`)
- `18..19`: `reserved` (`u16 LE`, 置 `0`)
- `20..`: `chunkData` (`payloadLen - 20` 字节，`>= 1` 字节)

#### `21` — `VIDEO_FEEDBACK`（平板 -> 宿主，控制通道）
用于丢包 IDR 恢复、静止高清补帧请求或解码延迟统计上报（固定 **12 字节**）：
- `0`: `feedbackType` (`u8`) — `1=REQUEST_IDR`, `2=STATS_REPORT`, `3=REQUEST_STILL_REFRESH`
- `1..3`: `reserved` (3 bytes, 置 `0`)
- `4..7`: `lastDecodedFrameId` (`u32 LE`)
- `8..11`: `decodeTimeUs` (`u32 LE`)

---

## 3. 严格校验与拒绝规则

Rust / C# / Kotlin 三端解码器遇以下任一情形**必须拒绝整个帧并返回非零错误码**，绝不允许部分解码或向系统注入非法数据：

1. 帧总长 `< 32`（不足 28B 头 + 4B CRC）或 `> 65536 + 32`；
2. `magic != "ISKP"` 或 `version != 1`；
3. `header.payloadLen != frameLen - 32`；
4. 帧尾 IEEE CRC32 不匹配；
5. `msgType` 不在已定义集合 `{1, 2, 3, 4, 5, 6, 10, 11, 12, 13, 14, 15, 20, 21}` 内；
6. 各消息负载长度、枚举值或数值边界违反规范：
   - `HELLO`：`nameLen > 64` 或长度 `!= 19 + nameLen`；
   - `HELLO_ACK`：长度 `!= 24`、`status > 4`、`videoCodec > 3`、`displayMode > 1`；
   - `ACK`：长度 `!= 8`；
   - `PING` / `PONG`：长度 `!= 8`；
   - `BYE`：长度 `!= 1` 或 `reason > 4`；
   - `PEN_BATCH`：`count` 不在 `1..48`、`batchAction > 4`、长度 `!= 10 + count * 24`，或任意浮点为 `NaN`/`Inf`、`normX`/`normY`/`pressure` 超出 `[0.0, 1.0]`、`tiltXRad`/`tiltYRad` 超出 `[-1.571, +1.571]`；
   - `TOUCH_FRAME`：`count` 不在 `1..10`、长度 `!= 4 + count * 16`、任意触点 `action > 3`，或任意浮点为 `NaN`/`Inf`、超出 `[0.0, 1.0]`；
   - `KEY_EVENT`：长度 `!= 8` 或 `action` 不在 `1..3`；
   - `PROFILE_SYNC`：`touchPolicy > 2`、`nameLen` 不在 `1..48`、`slotCount > 12`、任意槽位 `labelLen` 不在 `1..24`，或遍历完所有槽位后总字节数与 `payloadLen` 不精确相等；
   - `DISPLAY_REQ`：长度 `!= 4`、`reqType` 不在 `1..3`，或 `value > 1`；
   - `DISPLAY_STATE`：长度 `!= 12`、`displayMode > 1`、`orientation > 1`、`videoCodec > 3`、`streamWidthPx == 0`、`streamHeightPx == 0` 或 `streamFps == 0`；
   - `VIDEO_CHUNK`：长度 `< 21`、`chunkCount == 0`、`chunkIndex >= chunkCount`、`codec` 不在 `{1, 2, 3, 10}`、`widthPx == 0` 或 `heightPx == 0`；
   - `VIDEO_FEEDBACK`：长度 `!= 12` 或 `feedbackType` 不在 `1..3`。
