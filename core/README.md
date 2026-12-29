# InkSense Core

在本目录用 Rust stable 构建。Windows 建议使用 x64 MSVC 工具链和 Windows SDK，也可用 x64 GNU 工具链配合 MinGW-w64 binutils。协议和笔信号处理可在其他平台独立测试。

```powershell
cargo test --locked
cargo clippy --locked --all-targets -- -D warnings
cargo build --release --locked
```

将 `target/release/inksense_core.dll` 放在同架构的 `InkSense.Host.exe` 旁边。C 接口见 [inksense_core.h](include/inksense_core.h)。

| cdecl 函数 | 调用约定 |
| --- | --- |
| `isk_validate` | 传入完整帧的指针和字节数，返回 0 表示合法。 |
| `isk_pen_new` / `isk_pen_reset` / `isk_pen_free` | 创建、重置和释放单支笔的状态。 |
| `isk_pen_process` | 接收归一化采样、微秒时间戳、压感曲线、滤波档位和屏幕参数，成功时返回 0 并写入 `IskPenResult`。 |
| `isk_video_open` | 按物理桌面原点选屏，指定偶数宽高、帧率、码率和编码格式。失败返回空指针。 |
| `isk_video_next` | 写入调用方缓冲区并返回字节数，空闲时返回 0，采集或编码失败返回 -1，容量不足返回 -2。 |
| `isk_video_error` / `isk_video_close` | 读取同线程最近一次视频错误的 HRESULT，或释放视频句柄。 |

## 验证范围

- `protocol::Frame` 借用原始负载，按 [ISKP v1](../docs/protocol-v1.md) 执行长度、类型、标志位、UTF-8、数值边界与 CRC 校验。编码和解码共用校验逻辑。默认测试读取仓库内全部黄金向量，检查正确帧的头字段与逐字节重编码结果，并验证全部坏帧均被拒绝。
- 每支笔使用独立的 `IskPen`，落笔或更换目标屏时重置。压感曲线经过 0、25%、50%、75%、100% 五个点，以单调三次 Hermite 插值计算。One-Euro 滤波器按速度调整双轴共用的截止频率。坐标变换使用显示器物理像素范围和有效 DPI，保留负原点与 HIMETRIC 子像素信息。
- Windows 画面路径使用指定显示器的 DXGI Desktop Duplication。FP16 scRGB 输入经计算着色器压缩高光并应用 sRGB 传递函数。D3D11 视频处理器把 RGB 转为 BT.709 NV12 纹理，异步 Media Foundation 硬件编码器通过 DXGI 设备管理器直接读取纹理。宿主按客户端能力依次尝试 HEVC 和 H.264。输出为带内参数集的 Annex B 访问单元。
- 在具备硬件编码器的 Windows 上运行以下可选测试。它们使用合成色块，分别验证 SDR 到 H.264、FP16 到 HEVC 的 GPU 转换、编码和关键帧请求。测试不读取桌面。若设备只支持 H.264，可将过滤条件改为 `gpu_avc`。

```powershell
cargo test --locked gpu_ -- --ignored --test-threads=1
```

真实显示器的捕获权限、HDR 映射色准、稳定帧率和端到端延迟需要连接实际设备验证。显卡驱动决定是否支持低延迟、零 B 帧和强制 IDR 等选项。调用者须在同一 MTA 线程完成视频句柄的创建、轮询与销毁，并在显示模式变化或设备丢失后重建。
