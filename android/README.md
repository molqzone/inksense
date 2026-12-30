# InkSense 平板端

面向可运行 Android APK 的平板，最低 Android 8.0（API 26），随包原生库为 arm64-v8a。HarmonyOS 设备需要支持 Android 应用与 ADB。

## 构建与测试

安装 JDK 17 或 21、Android SDK Platform 35、Build Tools 35.0.0 和 Platform Tools。设置 `JAVA_HOME` 与 `ANDROID_HOME`，或用 Android Studio 打开本目录并指定 SDK。使用仓库内的 Gradle Wrapper，无需另装 Gradle。

在本目录使用 PowerShell 执行以下命令。首次构建需要联网获取 Gradle 和依赖。

```powershell
.\gradlew.bat :protocol:test :app:testDebugUnitTest :app:assembleDebug
.\gradlew.bat spotlessCheck detekt
```

macOS 或 Linux 使用 `sh gradlew` 代替 `.\gradlew.bat`。APK 位于 `app/build/outputs/apk/debug/app-debug.apk`，仅供调试。Windows 如果清理构建目录时提示 `classes.jar` 被占用，可先执行 `.\gradlew.bat --stop` 再重新构建。

- `:protocol` 是纯 JVM 模块，覆盖共享向量的 27 个合法帧、21 个拒绝用例、UTF-8 校验、TCP 长度边界、视频分片重组与帧号回绕。
- `:app:testDebugUnitTest` 在本机临时端口建立模拟宿主，验证 USB 双 TCP 通道、断开通知、UDP 同端口收视频与丢包重传。测试无需连接平板，也不会注入系统输入。
- `:designsystem` 管理调色板、间距、状态点与等宽读数。
- `spotlessApply` 用 ktlint 整理 Kotlin 源码。Detekt 使用 `detekt.yml`。

## 连接与试笔

1. 在 Windows 打开 InkSense，选择要镜像的屏幕。首次测试建议启用「安全试笔 · 暂停系统注入」。
2. **USB**。在平板启用 USB 调试，使用支持数据传输的线连接电脑，并在平板确认对这台电脑的授权。宿主需要能找到 `adb.exe`。打开平板应用，默认每两秒尝试一次本地连接。可关闭「插线后自动连接」并点「USB 直连」手动连接。宿主会建立 19527 与 19528 两条 ADB 反向隧道。
3. **Wi-Fi**。仅在可信局域网使用。宿主打开「无线配对」，开启无线并点「生成配对码」。平板从「局域网」选择对应电脑，输入两分钟内有效的六位码。成功后按主机名和地址保存令牌，换地址或撤销配对后需重新输入。发现依赖 mDNS 或 UDP 19529 广播，控制和视频使用 UDP 19527 与 19528。无线数据未加密。
4. 在平板有效画面内试笔。镜像的黑边不接受笔触。确认压感与倾角后，在宿主关闭安全试笔即可向前台绘图应用发送输入。

## 画布与快捷条

- 顶部短柄轻触收起或展开，向内滑动展开，拖过屏幕中线换边。长按手柄、点「画布」或使用系统返回键打开画布菜单。
- 宿主同步前台应用、按钮标签与触控策略。按住型快捷键在松手或取消时发送释放事件，落笔时快捷条变淡。
- 菜单可切换本地光标、淡色预测笔迹、仅笔输入、快捷条位置、静止补帧与副屏模式。竖屏开关在宿主确认扩展模式后显示，实际支持取决于 Windows 显示配置。
- 点击「断开连接」会暂停本次自动 USB 重连，手动点击 USB 可再次连接。切到后台时会关闭当前会话。大厅右上角「偏好设置」可调外观、对比度与动态效果。

## 已知边界

- 实时画面使用 MediaCodec 和 SurfaceView，支持 Annex B 格式的 H.264 / HEVC。静止补帧和宿主无硬编时的低帧率备用画面使用全屏 PNG。当前不合成局部图块。实际帧率、笔采样率与延迟需在实机测量，菜单显示协商帧率和往返时延。
- 采集 Android 公开的触笔、压感、倾角、侧键及历史采样。笔杆快捷操作要求系统将其报告为 `KEYCODE_STYLUS_BUTTON_TAIL`，未接入厂商私有双击接口。悬停、落笔和离笔后 150 毫秒内抑制画布触控。手势快捷模式实现双指缩放，完整多点操作需使用原生触控策略。
- 无线连接需要用户点选主机。配对使用六位码，未实现扫码。屏幕、硬解器和真实手写笔事件需要平板与 Windows 宿主联调验证。
