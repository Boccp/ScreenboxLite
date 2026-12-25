# ScreenboxLite 构建记录与验证台账

本文档记录每次重要版本的构建环境、依赖锁定、编译产物、自动化自检以及真实视频基准验证结果，便于后续维护与跨设备复现。

---

## v2.0.12 构建记录（2026-12-25）

### 1. 根治 AV1 视频在 D3D11VA 零拷贝硬解下主画面静默花屏损坏（缩略图预览正常）
- **问题根因**：
  - `MpvPlayer.cs` 在 `v2.0.7` 将 `hwdec-extra-frames` 从默认值 `6` 调高至 `48`；在 NVIDIA 显卡上通过 `d3d11va` 零拷贝硬解 AV1（`av01`）时，基础参考表面数加上 `48` 超过了 `D3D11Texture2D` 数组 64 切片硬上限，导致主画面出现静默显存切片越界花屏（`libmpv` 无任何报错日志，像素 `MAE` 高达 `129~158`、`>99%` 像素失真）。
  - 实测分界线精确位于 `36 / 37`：`hwdec-extra-frames <= 36` 时逐像素完全一致（`MAE = 0.00`），`>= 37` 即全片花屏；而 `MpvThumbnailer` 采用 `hwdec=no` 软解（`libdav1d`），因此时间轴悬停预览完全正常。
- **修复方案**（`src/Mpv/MpvPlayer.cs`、`src/SelfTest.cs`）：
  1. 新增 `MpvPlayer.DefaultHwdecExtraFrames = 16`（约默认值 `6` 的 `2.7×`，既保证连续回退逐帧与抓帧余量，又跨 NVIDIA / Intel / AMD 显卡保持在 AV1 / HEVC / H.264 零花屏安全区内）。
  2. 在 `SelfTest.Run()` 中新增断言守卫，限制 `DefaultHwdecExtraFrames` 位于安全区间 `[8, 24]`。

---

## v2.0.11 构建记录（2026-12-17）

### 1. 根治打开视频卡顿数秒、截图模式二次 `~` 键偶发卡住及后台无效提示音
- **问题定位**：
  1. **打开视频数秒无法操作**（运行日志实测 `file.open` 的 `p95` 达 `3.2~3.8 s`、峰值 `5.16 s`）：
     - `libmpv` 原开启 `cache=yes` 流缓存且未限制 `demuxer-lavf-analyzeduration`（默认 `5 s`），打开含空数据子流的 `.ts` (`mpegts`) 或多流文件时在 `estimate_timings_from_pts` 上耗时 `3.6~5.1 s`，同时默认开启 `sub-auto` 扫描同目录全部文件及加载内封字幕触发系统字体库扫描，期间 `HasVideo` 为 `false` 无法交互；
     - `LoadVideo` 与 `Playlist.InitStartupContext` 原在 UI 线程同步枚举目录 `FileInfo[]`、逐条 `File.Exists` 并跨进程调用 `Shell.Application` COM 查询资源管理器窗口排序，目录较大或资源管理器繁忙时直接阻塞界面数秒。
  2. **`~` 模式进入后偶发无法通过再次按 `~` 交互（卡住一会）**：
     - `HandleTilde` 在 `_nav.Busy`（如长 GOP 回退解码耗时 `500~1900 ms`）或抓帧在途时仅置 `_saveWhenReady=true` 而不退出截图模式，界面冻结在准星态直至后台完成（若抓帧遇坏包返回失败甚至无法自动退出）；
     - `_tildeDown` 布尔锁在窗口焦点/护盾切换漏接 `WM_KEYUP` 时会粘滞在 `true`，吞掉下一次 `~` 按键。
  3. **高频连续无效提示音与静音音频流占用**：
     - 独立顶层护盾窗与 Popup 此前未被消息预处理覆盖，且未拦截 `WM_MENUCHAR / WM_SYSCHAR`，触发 Win32 `DefWindowProc` 的连续 `MessageBeep`；同时锁零/静音状态下 `mpv` 仍默认解码音轨并占用 Windows WASAPI 音频会话。
- **修复方案**（`MpvPlayer.cs`、`Playlist.cs`、`MainWindow.Playback.cs`、`MainWindow.Screenshot.cs`、`MainWindow.Input.cs`）：
  1. **秒开加载优化**：`cache=auto` + `demuxer-lavf-analyzeduration=0.8` + `demuxer-lavf-probesize=4M` + `sid=no / sub-auto=no / audio-file-auto=no`；`LoadVideo` 立即 `0 ms` 异步起播视频，同目录播放列表与带 300ms 熔断/4s 缓存的 `Shell.Application` 排序探测全部移入后台线程异步回填。
  2. **二次 `~` 键 `0 ms` 立即退回交互**：移除 `_tildeDown` 粘滞锁；截图模式内再次按 `~` 时，无论是否有寻帧或抓帧在途，一律立即锁定当前归一化选框并 `0 ms` 退出截图模式恢复主界面交互，由后台队列在帧落定瞬间自动完成抓帧裁剪落盘。
  3. **零无效提示音与静音零音频会话**：全窗口/护盾/弹出层统一拦截 `WM_MENUCHAR (MNC_CLOSE)` 与 `WM_SYSCHAR`；锁零或静音时设 `aid=no` 彻底关闭音轨解码与 WASAPI 会话（解锁且音量 `> 0` 时动态切回 `auto`）。
  4. **跨机器拉取编译 `--self-test` 去抖竞态与兼容加固**（`MainWindow.Input.cs`、`MainWindow.cs`、`Settings.cs`、`SelfTest.cs`、`build.ps1`）：
     - `Debounce` 由 `15.625 ms` 粗粒度 `Environment.TickCount` 升级为 `Stopwatch.GetTimestamp()` 单调高精度计时，并在 `SelfTest` 连续 `~`/`Tab` 用例间显式跨过去抖窗口，根治「二次进入 `~` 截图模式」因同步秒退仅隔 `~31 ms < 45 ms` 被去抖吞键导致的随机自检失败（退出码 `1`）；
     - `--self-test` 启用 `Settings.SelfTestMode` 内存隔离（既不受本机 `settings.cfg` 已解锁音量状态污染，也不回写覆盖用户配置），同时将解锁状态下的底栏音量条展开阈值由 `980 px` 提升至 `1080 px`，消除 `980~1055 px` 窄窗挤压定点跳转框问题；
     - 兼容后台/非抢焦会话（系统 `ForegroundLockTimeout` 拦截时不误判 `GetFocus`），并在 `build.ps1` 中捕获 UTF-8 标准输出直接回显具体失败项。

---

## v2.0.10 构建记录（2026-12-17）

### 1. 根治滚轮逐帧卡死数秒无响应及未播放自动跑帧问题
- **问题根因（经本机运行日志 `20261217.log` 实证复现）**：
  1. **`frame-step` 属性合并导致 `StepForward` 卡死 `5000 ms`**：`v2.0.8` 异步化改造后，`CommandReply` 在 `libmpv` 刚启动 `frame-step`、内部临时将 `pause` 置为 `0` 的瞬间拉取状态把 `_livePaused` 改写为 `false`；而数毫秒后 `frame-step` 播完单帧自动把 `pause` 归位为 `1` 时，因首尾观察值均为 `1`，`libmpv` 属性观察器将其合并而不再派发 `IdPause` 事件，导致 `EventLoop` 在 `mpv_wait_event(-1)` 上无限休眠，`FrameNavigator` 卡在 `Op.StepForward` 苦等 **`5` 秒超时兜底**（日志多次记录 `[WARN] 导航操作超时兜底: StepForward`），期间滚轮完全失灵。
  2. **积压步数与 `12x` 突发步进造成「没播放却像在自动播放」**：5 秒卡死期间用户滚动滚轮产生的步数全部积攒在 `_pendingFrames`（上限高达 `60` 帧），超时解封瞬间触发 `StepMode.Turbo`（`speed=12.0` + `frame-step N`）在屏幕上连续快进播放数十帧（并引发 `[WARN] mpv[cplayer] Audio/Video desynchronisation detected!`）；同时 `CommandReply` 将 UI 的 `Paused` 污染为 `false`，导致暂停态下点击/拖动时间轴松手后误判为原处于播放态而自动恢复连续播放。
  3. **损坏 `.ts` (`mpegts`) 流警告刷屏**：`mpv_request_log_messages("warn")` 在遇到含损坏包的 `.ts` 录播文件时每秒涌入数百条 `Packet corrupt` 事件，挤压 `libmpv` 事件环。
- **修复方案**（`src/Mpv/MpvPlayer.cs`、`src/Ui/FrameNavigator.cs`）：
  1. **后台 `8 ms` 步进完成复核与 `Paused` 状态严格隔离**：在 `frame-step` 在途期间将后台事件循环 `mpv_wait_event` 唤醒粒度切至 `8 ms`（空闲与常规播放仍保持 `-1` 零轮询开销），一旦确认命令已应答且内核 `pause=1` 或 `eof=1` 立即触发 `StepCompleted`；彻底隔离内核瞬态 `_corePaused` 与用户播放态 `Paused`，杜绝步进污染 `Paused`。
  2. **取消 `12x` Turbo 连续跑帧，连滚 `≥ 3` 帧直接单飞精确跳转**：移除 `StepMode.Turbo` 倍速篡改，`MaxForwardPlaySteps` 由 `60` 收紧为 `2`（`1~2` 帧走原生单帧步进，`3` 帧及以上连滚直接合并为单次 `hr-seek-framedrop` 精确跳转一步落定）；`StepForward` 超时兜底从 `5000 ms` 收紧至 `350 ms` 并在超时时强制发送 `pause=true` 截停；`mpv` 日志订阅级别上调至 `error` 并处理 `QueueOverflow`。
  3. **多帧视频滚轮回归自检**（`src/SelfTest.cs`）：在 `--self-test` 中内置生成无声 `48` 帧 `25fps` RGB24 `.avi` 测试流，自动化校验连续 `10` 次单帧步进零超时、`Paused` 状态零污染、突发连滚一步落定及落定后画面静止零跑帧。

---

## v2.0.9 构建记录（2026-12-05）

### 1. 界面克制度、几何同心度与安装器视觉统一
- **收敛高饱和强调色与浮层层级**（`src/Ui/Theme.cs`、`src/Ui/MainWindow.cs`）：将高眩光霓虹青调整为低眩光天青色，倍速弹出层、时间轴预览窗、放大镜、历史截图抽屉与轻提示统一改为中性暗色微边框（`rgba(255,255,255,0.15)`），强调色仅保留给激活状态与选框主边。
- **去除落地页模板化空态与常驻说教文字**（`src/Ui/MainWindow.cs`）：移除空态卡片的发光圆形大徽章与六宫格边框矩阵，改为轻量居中入口；移除截图模式顶栏常驻长句提示。
- **历史截图抽屉同心圆角与高清重采样**（`src/Ui/MainWindow.History.cs`）：外卡片 `R=10` + 内边距 `6px` 搭配内舞台 `R=4` 同心圆角；缩略图由 `LowQuality` 改为 `HighQuality` 消除锯齿，补齐悬停亮度反馈，并将抽屉标题、按钮与分隔符统一为「历史截图 / 关闭」。
- **安装器暗色模板与命名统一**（`setup/ScreenboxSetup.cs`）：统一应用与快捷方式名称为 `Screenbox`（更新时自动清理旧版 `Screenbox (截图增强版).lnk`），并为安装器按钮与复选框补齐纯暗色 `ControlTemplate`，消除系统默认浅蓝悬停白边。

---

## v2.0.8 构建记录（2026-11-19）

### 1. 根治高频截图「越用越卡」与最终「无响应（假死锁死）」问题
- **问题根因定位（五重叠加瓶颈与跨线程死锁）**：
  1. **历史队列全帧位图引用链永久泄漏**：`ScreenshotWriter.Crop` 使用 `CroppedBitmap`，而 `MakePreviewThumb` 返回 `FormatConvertedBitmap(TransformedBitmap(CroppedBitmap(fullFrame)))`（若裁剪框 `≤ 640px` 则直接返回 `CroppedBitmap`）。在 WPF 中上述包装器均通过 `.Source` 强引用整张原始全分辨率帧（1080p 单张 `8.3 MB`、4K 单张 `33.2 MB`），导致每保存一张截图都在 `_historyItems` 与 `_historyWrapPanel` 中永久钉死一整张未压缩视频原画与 WIC 管线，无法被 GC 回收；同时未打开抽屉时每次保存仍实时实例化完整卡片可视树并向非虚拟化 `WrapPanel` 头部插入，随张数增长呈线性退化。
  2. **`~` 模式滚帧期间非托管纹理与 LOH 大数组风暴**：每次滚轮换帧均新建非托管 WIC `BitmapSource`（`.NET 4` GC 仅感知约 80 字节托管壳，无法及时回收数 GB 非托管位图与 GPU 纹理），开启 `Tab` 镜像时还在大对象堆（LOH）重复分配整帧 `int[]`。
  3. **UI 线程同步调用 `libmpv` 与跨线程窗口消息形成经典死锁（「无响应」直接诱因）**：主窗口 UI 线程持有 `--wid` 宿主 `HWND`，而 `EnterScreenshotMode`、`CaptureFullFrameNow`、`SetHorizontalMirror`、`FrameNavigator` 曾直接同步调用 `mpv_command_ret("screenshot-raw")`、`mpv_command`、`mpv_get_property`、`mpv_set_property`，外加 `FocusMain` 跨线程 `AttachThreadInput` 与 200ms 轮询子窗口；当 `mpv` 的 `vo_gpu_next` / `w32_common` 线程等待父窗口线程处理 Win32/DXGI 消息、而 UI 线程正在等待 `mpv` 内部锁时，触发永久跨线程互等死锁。
  4. **最高优先级 `DispatcherPriority.Send` 事件洪泛与高频对象分配**：`MpvPlayer.Post` 原以最高优先级 `Send(10)` 投递每秒数十次 `time-pos` 等事件，压制 `Input(5)` 与 `Render(7)`；截图准星每次鼠标微移调用 WIC `CopyPixels(1×1)` 并新建未冻结 `SolidColorBrush`，且窗外轮询定时器常驻空转。
  5. **后台双实例软解与无上限并发 PNG 编码**：`MpvThumbnailer` 在每次切视频时立即启动 8 线程软解 64 个锚点（即使用户从未悬停时间轴），`ScreenshotWriter` 使用无上限 `ThreadPool` 并发编码多张大图，加剧 CPU 与内存峰值争用。
- **核心架构修复**：
  1. **UI 线程 100% 异步无锁化**（`MpvNative.cs`、`MpvPlayer.cs`、`FrameNavigator.cs`、`MainWindow.Input.cs`）：新增 `mpv_set_property_async` 绑定与后台事件线程实时维护的无锁 `LiveTimePos` / `LivePaused`；`SetPause`、`SetSpeed`、`SetHorizontalMirror`、`FrameNavigator` 全链路零同步 `libmpv` 调用；移除 `AttachThreadInput` 与高频子窗口轮询；`time-pos` 改为单槽原子合并 + `Normal/Background` 优先级投递。
  2. **独立单飞抓帧线程 + 双缓冲 `RawFrameBuffer` + 单一 `WriteableBitmap` 原地刷新**（`MpvPlayer.cs`、`MainWindow.Screenshot.cs`）：抓帧移入独立后台线程 `mpv-shot-grab`，进出 `~` 模式 UI 线程 `0 ms` 瞬时响应且首帧就绪前保持原生暂停画面零黑闪；滚轮换帧与 `Tab` 原位水平翻转直接复用双缓冲字节数组并 `WritePixels` 原地更新同一块 GPU 纹理，准星取色改为 `O(1)` 数组直读 + 单一画刷复用，窗外鼠标定时器仅在 `~` 模式激活且光标移动时触发。
  3. **完全解耦像素提取 + 串行后台写盘 + 历史抽屉惰性分页与内存封顶**（`ScreenshotWriter.cs`、`MainWindow.History.cs`）：裁剪图与 `384px` 缩略图一律提取为独立紧凑字节数组（彻底斩断对全尺寸原画帧的引用），由单线程后台队列顺序编码 PNG 并即时置空缓冲；历史抽屉未打开时 `0` 个控件创建，常驻内存缩略图封顶为最近 `48` 张（`≤ 15 MB`，旧条目滚动时按需从磁盘秒级重读），展开抽屉按页渲染 `36` 张并在收起时立即释放全部卡片可视树。
  4. **时间轴缩略图按需惰性唤醒**（`MpvThumbnailer.cs`）：切换视频不再预跑软解，仅在鼠标真正悬停时间轴触发 `Request()` 时才唤醒第二 `mpv` 实例（`192px` 宽、2 线程软解、缓存上限 `120`）。
- **自动化压力自检**（`SelfTest.cs`）：新增连续 `56` 张突发入队 + 真实 `libmpv` 连续 `20` 次极速进退 `~` 截图（含首帧未达时极速双击 `~` 预约保存与 `Tab` 翻转）压力测试，验证 UI 零阻塞、关闭态 `0` 物化卡片、超限自动卸载缩略图及托管内存净增 `< 25 MB`，全套自检一次通过（`exit 0`）。
- **界面、安装程序与开源文档文案精简**（`MainWindow*.cs`、`CropSelection.cs`、`ScreenboxSetup.cs`、`AssemblyInfo.cs`、`README.md`、`tools/RepoSync.ps1`）：去除空态主页、安装器、Tooltip、浮层提示及 `README.md` 中的口号式副标题、自夸形容词、装饰 Emoji 与状态自明场景下的冗余提示；改进 `RepoSync.ps1` Release 增量变更日志生成。

---

## v2.0.7 构建记录（2026-11-18）

### 1. 全局 `Tab` 水平镜像持久化与高频滚帧/截图后恢复播放卡顿乱序修复
- **全局 `Tab` 水平镜像生命周期升级**（`MpvPlayer.cs`、`MainWindow.Screenshot.cs`、`MainWindow.Input.cs`、`MainWindow.cs`）：
  1. 无需先进入 `~` 截图模式，在普通播放或暂停状态按 `Tab`（或点击顶栏新增的「镜像 (Tab)」指示按钮）即可通过 `vo=gpu-next` GLSL 着色器实现 **GPU 零拷贝即时水平翻转**（完整保留 `d3d11va` 硬解，零重解码延迟）。
  2. 进入 `~` 截图模式自动继承当前翻转状态，保存截图或退出 `~` 模式后**保持翻转不自动复原**，直到**切换视频文件或关闭软件**时才自动重置为原始方向。
- **彻底解决多次暂停/滚帧/截图后恢复播放卡顿与画面快速乱序跳变**：
  1. **硬解表面池扩容**（`MpvPlayer.cs`）：配置 `hwdec-extra-frames=48`（默认仅 `6`），杜绝反复 `frame-back-step` 缓存帧与 `screenshot-raw` 抓帧耗尽 `d3d11va` 硬解纹理切片池导致的解码阻塞与参考帧错乱。
  2. **消除 `100x` 倍速冲击与导航残留**（`MpvPlayer.cs`、`FrameNavigator.cs`、`MainWindow.Playback.cs`）：单帧步进不再改动播放 `speed`（避免音频重采样器与 `ao=wasapi` 时钟失步追帧），多帧突发连滚限速为温和的 `12x`；后退连滚改为单飞合并（杜绝向硬解器并发狂发数十次 flush/seek）；恢复正常播放前强制执行 `CancelForPlay()` 清空在途导航队列，并在回退步进/突发连滚后自动重对齐音视频 PTS、释放 `vo->backstep` 缓存表面。
  3. **截图抓帧严格单飞节流**（`MainWindow.Screenshot.cs`）：修复 `RefreshFrozenFrameAsync` 在连续滚轮时并发派发多个 `GrabFrame()` 线程及 `_grabInFlight` 偶发死锁的问题，确保同一时刻最多 `1` 个 GPU 回读在途。
- **自动化验证**（`SelfTest.cs`）：新增内存合成左红右蓝非对称帧的端到端测试，覆盖非 `~` 模式下 `Tab` 启用、进 `~` 模式像素方向校验、保存后保持翻转、落盘 PNG 像素校验、切文件自动重置，全部通过（`exit 0`）。
- **发布工具链加固**（`tools/RepoSync.ps1`）：`Publish-Release` 新增远端 Release 附件完整性校验（若已推 tag 但大体积安装包上传中途断连缺失，重跑 `push` 会自动清理残缺附件并补传）及 `System32\curl.exe` HTTP/1.1 多重重试流式上传（避免 `.NET 4` `Invoke-RestMethod` 上传 `45.5 MB` 安装包偶发 TLS 连接重置）。

---

## v2.0.6 构建记录（2026-11-17）

### 1. 关键改进：重构全界面视觉层级并彻底消除控制栏挤压遮挡
- **问题定位**：
  1. `v2.0.5` 新增底栏「历史截图」按钮后，底栏横向元素总宽达 `~1,469 px`，在 `1280 px` 默认窗口与 `960 px` 分屏宽度下超过容器宽度，导致中央「定点跳转框 / 跳转按钮」与左侧帧号、右侧历史截图按钮发生重叠遮挡；
  2. 倍速 `ComboBox`、按钮悬停高亮、历史队列滚动条沿用系统默认白框/浅蓝 Aero 样式，且 `🔇`、`⛶` 等 Unicode 字符存在字体回退乱码及滑块圆点越界压线，界面层级模糊。
- **改进方案**：
  1. **模块化分组与双行读数布局**（`MainWindow.cs`、`MainWindow.Playback.cs`）：播放切集、单帧步进、定点跳转、音量锁零分别收拢为等高胶囊模块；时间码与帧号改为纵向双行高对比度读数（节省 `~135 px` 横向空间且帧号常驻可读）；新增 `1150 px / 980 px / 930 px` 多档自适应折叠与 `ClipToBounds` 边界保护。
  2. **纯代码暗色控件模板与全矢量图标体系**（`Theme.cs`、`MainWindow.History.cs`、`MainWindow.Screenshot.cs`）：全面替换 Emoji 字符为 `16×16` 像素对齐矢量几何图标；定制暗色圆角按钮、向上弹出的暗色倍速下拉框、暗色细滚动条与内缩防越界音量滑轨；截图模式顶栏新增实时「镜像 (Tab)」状态指示按钮与「上次框 (R)」快捷按钮，并联动降低底栏透明度以明确交互焦点。
  3. **多宽度零遮挡自动化自检**（`SelfTest.cs`）：在 `--self-test` 中新增 `1440 / 1280 / 1100 / 960 / 820 px` 五档窗口宽度的真实包围盒碰撞断言，确保顶栏与底栏在任何宽度下 `0 px` 遮挡。

---

## v2.0.5 构建记录（2026-11-16，提交 `b260412`）

### 1. 底栏历史截图队列抽屉与原位误删恢复
- **背景与目标**：移除原先保存截图后自动弹出、易遮挡底栏「上一集/下一集」按钮的悬浮卡片弹窗，改为按需展开的大尺寸高清历史队列抽屉。
- **核心变更**：
  1. **历史截图队列（`MainWindow.History.cs`）**：新增 `368 × 276` 大尺寸卡片网格抽屉（`MA_NOACTIVATE` 无焦点夺取 + 按键直通主窗口），按最新在前排列本次会话全部截图，支持单击定位资源管理器文件与 `Esc` 一键收起。
  2. **单点删除与原位无损恢复（`ScreenshotWriter.cs`、`SaveSync`）**：新增异步落盘同步锁 `SaveSync`；点击「删除」立即将磁盘文件移入会话隔离临时回收目录，**保留原卡片槽位零跳动**并原位切换为「恢复误删」按钮，支持一键无损还原回原目录原文件名。
  3. **自动化自检（`SelfTest.cs`）**：新增历史队列计数、不自动弹窗、展开保持三段式零位移、单点删除与原位恢复往返验证。

---

## v2.0.4 构建记录（2026-11-16，提交 `c12e59f`）

### 1. 截图模式水平镜像翻转与同步脚本代理接入
- **核心变更**：
  1. **水平镜像翻转（`ScreenshotWriter.FlipHorizontal`、`CropSelection.MirrorHorizontal`、`MainWindow.Screenshot.cs`）**：在 `~` 截图模式内支持按 `Tab` 键对冻结帧及已画选框执行像素级对称水平翻转，保存结果同步翻转。
  2. **双机同步增强（`tools/RepoSync.ps1`）**：自动读取本机环境变量、Git 配置与 Windows 系统代理（`ProxyEnable` / `ProxyServer`），并复用 Git Credential Manager / `gh` 登录凭据，解决代理环境下推送与上传 GitHub Release 超时问题。
  3. **自动化自检（`SelfTest.cs`）**：新增 `CropSelection.MirrorHorizontal` 几何对称往返与 `FlipHorizontal` 逐像素翻转校验。

---

## v2.0.3 构建记录（2026-11-16，提交 `7301d9d`）

### 1. 素材库播放列表优先、高密度悬停缩略图与窗外防误点护盾
- **核心变更**：
  1. **素材库排序与显式列表优先（`Playlist.cs`）**：支持解析 `DshGalleryExplorer` 传入的 `DSH_GALLERY_PLAYLIST_FILE`（四色标签筛选/排序列表）与 `DSH_GALLERY_SORT_SPEC`，优先级高于资源管理器窗口排序与自然序兜底。
  2. **0.08s 高密度精确悬停预览与切集防串帧（`MpvThumbnailer.cs`）**：将精确时间桶细化至 `0.08s`（约 `12.5 fps` 预览密度），区分关键帧粗锚点与悬停精确帧缓存；切集加载时等待新文件 `PlaybackRestart` 并持续消费 `vo_libmpv` 渲染请求，消除切集残留旧尺寸与 `200 ms` 阻塞。
  3. **截图模式全屏防误点护盾（`MainWindow.Input.cs`）**：进入 `~` 截图模式时在主窗口紧邻下一层 Z 序挂载透明 `WS_EX_NOACTIVATE` 护盾窗口（`Alpha=1`）并拦截窗口 `8px` 缩放边框命中，支持从屏幕边缘安心起笔框选而绝不误点桌面或后台窗口、不丢失主窗口焦点。
  4. **构建安全策略兼容（`build.ps1`、`tools/RepoSync.ps1`）**：将自检与静默安装复刻至 `%TEMP%` 执行，兼容 Windows 安全策略对受保护目录的拦截。

---

## v2.0.1 构建记录（2026-11-16）

### 1. 关键修复：彻底解决原生子窗口与跳转框抢占 Win32 键盘焦点导致全快捷键失效
- **故障现象**：v2.0.0 在真实交互中出现 `~`、`Space`、`A/D`、`S+A/D`、`1/2/3`、`F`、`Esc` 等键盘快捷键整体失效，仅鼠标滚轮与进度条点击可用。
- **根因定位（四层耦合焦点漏洞）**：
  1. `libmpv`（`force-window=yes` + `vo=gpu-next`）在后台 VO 线程异步创建原生子 HWND；旧版 `DisableChildInput()` 在 `Initialize()` 后 `0.1 ms` 同步执行时子窗口尚未诞生，随后点击画面命中 `mpv` 子窗口并在其线程触发 `SetFocus(mpvHwnd)`，将所有 `WM_KEYDOWN` 导向 `mpv` 线程丢弃（而 `WM_MOUSEWHEEL` 仍经由 `DefWindowProc` 冒泡回父窗口）。
  2. WPF `HwndHost` 默认 `Focusable = true` 且实现 `IKeyboardInputSink`；进出 `~` 截图模式切换 `_videoHost.Visibility`（`ShowWindow(SW_HIDE)`）会导致 Win32 `GetFocus()` 置 `NULL`。
  3. 旧版 `FocusMain()` 仅调用 WPF `Focus(); Keyboard.Focus(this)`；当 WPF 逻辑焦点仍在 `MainWindow` 时属于空操作，不会调用 Win32 `user32!SetFocus(mainHwnd)` 收复原生焦点。
  4. 底栏 `_jumpBox`（定点跳转框）是视觉树中唯一可聚焦子控件（`IsTabStop = true`），WPF 自动焦点遍历或点选后点击无焦点按钮/时间轴无法释放输入态，导致快捷键被输入态屏蔽。
- **修复架构（纵深防御）**：
  - **`VideoHost.cs` + `app.manifest`**：宿主 HWND 创建即带 `WS_DISABLED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE`，拦截 `WM_PARENTNOTIFY(WM_CREATE)` 在 `mpv` 子窗口创建瞬间禁用并附加穿透样式，关闭 `HwndHost` 全部 `IKeyboardInputSink` 入口，并在 `WM_SETFOCUS` / `WM_KEY*` 上兜底归还根窗口。
  - **`MainWindow.Input.cs`**：`FocusMain()` 同时收复 Win32 `SetFocus`（含跨线程 `GetGUIThreadInfo` + `AttachThreadInput` 恢复）、通过 `ImmAssociateContext(hwnd, 0)` 屏蔽中文输入法候选框干扰、挂载 `ComponentDispatcher.ThreadPreprocessMessage` + `WndProc` 统一按**物理扫描码 + 虚拟键码**处理全量快捷键（含 `Space/K`、`,/.`、`A/D`、`S+A/D`、`1/2/3`、`E+1/2/3`、`~`、`R`、`F/F11`、`Esc`、`Enter`），并在 `WndProc` 直接处理舞台单击暂停与双击无损全屏。
  - **`_jumpBox` 按需聚焦**：默认 `Focusable = false, IsTabStop = false`，仅在鼠标点入 `_jumpBox` 时开启编辑，按 `Enter`/`Esc` 或点击窗口其余任意位置（含视频画面、时间轴、按钮）立即解除并归还主窗口焦点，辅以 `200 ms` 前台焦点自愈守卫。

### 2. 构建产物与自动化真窗自检（`--self-test` & `--self-test-ui`）
- **构建命令**：
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Test
  .\out\ScreenboxLite.exe --self-test-ui "<测试视频.mp4>"
  ```
- **验证结果（全部 `exit 0`）**：
  - `VideoHost` 与 `mpv` 异步渲染子窗口 `100%` 处于禁用输入态，`WindowFromPoint` 与 `ChildWindowFromPointEx` 在播放画面中心 `100%` 命中 `MainWindow` HWND；
  - `d3d11` 硬解画面在 `WS_DISABLED | WS_EX_TRANSPARENT` 宿主下正常呈现（屏幕采样非黑屏）且 `GrabFrame()` 原画抓帧正常；
  - 模拟点入 `_jumpBox` 后点击播放中的视频画面：立即解除输入态、收复 Win32 `GetFocus()` 并触发单击暂停；
  - 模拟消息队列链路及中文输入法 `VK_PROCESSKEY (0xE5)` + 硬件扫描码链路：`Space`、`D` 长按快进、`.` / `,` 逐帧、`S+D` 逐帧、`1` / `E+1` 秒跳、`F` 全屏、`~` 进退截图模式及 `Esc` 返回全部 `100%` 通过。

---

## v2.0.0 构建记录（2026-11-14）

### 1. 构建环境与工具链
- **操作系统**：Windows x64（24 逻辑 CPU）
- **编译器**：`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`（C# 5，`/optimize+ /warn:4 /platform:x64`）
- **原生解码引擎锁（`lib/libmpv.lock`）**：
  - 包名：`mpv-dev-x86_64-20261111-git-bcde6b93cc.7z`（Client API `2.6`）
  - SHA256：`88504ee5560942a955405e99dfb5971368e4cf851321f36565bf2a667271db1b`
- **构建命令**：
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Test
  ```

### 2. 构建产物与自检结果
| 产物路径 | 大小 | 编译耗时 | 编译警告 | `--self-test` 结果 |
| :--- | ---: | ---: | ---: | :--- |
| `out\ScreenboxLite.exe` | `149.0 KB` | `~0.3 s` | `0` | **PASS (`exit 0`)** |
| `out\ScreenboxSetup.exe` | `45.4 MB`（内嵌 `ScreenboxLite.exe` + GZip 压缩 `libmpv-2.dll` + 锁文件） | `~0.8 s`（总计） | `0` | 安装器 `/silent` 幂等覆盖验证通过 |

**`--self-test` 覆盖项**：
1. `CropSelection` 选框几何状态机（左键拖拽定框、两次单击蓝图定框、越界钳制、8 控制柄缩放、归一化 `LastCrop` 恢复、多级右键撤销）。
2. 时间戳格式化与解析边界测试。
3. `DSH_GALLERY_SORT_SPEC` 素材库排序协议解析与自然序播放列表一致性验证。
4. `Settings` 配置文件读写往返兼容性（含默认 `VolumeZeroLocked = true`）。

### 3. 四种编码规格 `--bench` 实测汇总（v1 基线 vs v2.0.0）
测试样本覆盖：`480p24 H.264`、`1080p30 H.264 (GOP=250)`、`1080p60 AV1 (GOP=600)`、`4K60 HEVC (GOP=600)`。详细分位数见 [perf-baseline.md](perf-baseline.md)。

- **文件打开首帧就绪**：
  - `1080p60 AV1`：从 v1 `9,754.8 ms`（整片有损转码 H.264）降至 **`9.5 ms`**（原生 `d3d11va` 硬解直开，**提速 1026×**，零画质损失）。
  - `4K60 HEVC`：**`12.6 ms`**。
- **`~` 键全分辨率无损抓帧 (`GrabFrame` `bgr0`)**：
  - `1080p30 H.264`：`224.0 ms` → **`19.0 ms`**（**11.8×**）
  - `1080p60 AV1`：`375.7 ms` → **`19.7 ms`**（**19.1×**）
  - `4K60 HEVC`：`1,273.7 ms` → **`44.1 ms`**（**28.9×**）
- **单帧步进与滚轮连滚精度**：
  - 前进单帧（`Turbo` 模式）：平均 **`0.4–0.6 ms`**（`p50 = 0.3–0.4 ms`），`480p H.264` / `1080p60 AV1` / `4K60 HEVC` 连续 100 步命中率 `100/100`，零超时卡死。
  - 滚轮突发连滚（`+8` 帧合并步进）：基于 `mpv_command_async` 单调序号与 `IsPausedNow()` 确定性收敛，8 帧精准落位不丢帧。
