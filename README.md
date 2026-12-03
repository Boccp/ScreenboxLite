# ScreenboxLite

Windows 本地视频播放与逐帧裁剪截图工具，基于 C#（WPF）与 `libmpv`（`d3d11va` 硬件解码、`gpu-next` 渲染）构建，支持 H.264 / HEVC / AV1 / VP9 播放、逐帧找帧、原分辨率 PNG 裁剪与历史截图管理。

- 构建记录：[docs/BUILD_LOG.md](docs/BUILD_LOG.md)
- 性能实测：[docs/perf-baseline.md](docs/perf-baseline.md)
- 架构说明：[说明书_Agent接手与构建指南.md](说明书_Agent接手与构建指南.md)

---

## 安装与更新

### 安装包
在 GitHub Releases 下载 `ScreenboxSetup.exe`（内置主程序与 `libmpv-2.dll`），双击安装或执行静默更新：

```powershell
ScreenboxSetup.exe /silent
```

默认安装到 `%LocalAppData%\Programs\ScreenboxLite\ScreenboxLite.exe`，可选创建桌面快捷方式与常见视频格式关联。

### 从源码编译部署
```powershell
# 编译主程序与安装包并运行自检
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Test

# 编译并更新本机已安装版本
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\RepoSync.ps1 deploy -Only ScreenboxLite -NoPause
```

---

## 快捷键与使用

### 1. 播放与找帧

快捷键通过物理扫描码处理，不受中文输入法状态影响。

| 操作 | 说明 |
| :--- | :--- |
| `Space` / `K` / 单击画面 | 播放 / 暂停 |
| 鼠标滚轮上 / 下 | 上一帧 / 下一帧 |
| `Ctrl` 或 `Shift` + 滚轮 | 后退 / 前进 1 秒 |
| `,` / `.`（或 `S + A` / `S + D`） | 上一帧 / 下一帧 |
| 按住 `A` / 按住 `D` | 5 倍速快退 / 快进，松开暂停 |
| `1` / `2` / `3` | 前进 5s / 20s / 60s（按住 `E` 为后退） |
| `←` / `→` | 后退 / 前进 5s（按住 `Shift` 为 ±1s） |
| `Tab` | 水平镜像画面与截图（保存截图不重置，切换视频或关闭后重置） |
| `PageUp` / `PageDown` | 上一个 / 下一个同目录视频（继承 `DshGalleryExplorer` 或资源管理器排序） |
| 双击画面 / `F` / `F11` | 全屏切换 |

### 2. `~` 键框选截图

1. **进入截图模式**：按左上角 `~` 键暂停并冻结当前视频原始分辨率画面，显示十字准星与 5× 像素放大镜（含坐标与 HEX 色值），顶栏切换为保存目录工具栏。
2. **定框与微调**：
   - 按住左键拖拽画框，或单击两次分别指定起点与对角点；
   - 拖动选框内部平移，拖动四周 8 个控制柄调整边界；
   - 按 `R` 恢复上次保存时的归一化选框位置；
   - 按鼠标右键或 `Esc` 依次撤销边框调整、清除当前选框、退出截图模式。
3. **保存与历史队列**：
   - 再按 `~`（或 `Enter`）按原始视频像素裁剪保存 PNG；未画选框时直接保存整帧画面。
   - 点击底栏「历史截图」展开本次会话截图列表，可定位文件、删除或恢复误删项。

### 3. 音量锁 0
底栏默认开启「锁0」：强制静音并屏蔽 `↑ / ↓`、`M` 键与音量滑块，防止找帧时误触出声；点击「锁0」解锁后可正常调节音量。

---

## 配置与日志

- 配置文件：`%LocalAppData%\ScreenboxLite\settings.cfg`（保存目录、上次选框 `LastCrop`、音量与锁 0 状态）
- 运行日志：`%LocalAppData%\ScreenboxLite\logs\yyyyMMdd.log`（保留最近 7 天，加 `--verbose` 输出调试日志）

---

## 构建、自检与同步

使用系统内置 `.NET Framework 4.x` `csc.exe` 编译，无需安装额外 SDK：

```powershell
# 编译主程序并运行自动化自检
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -NoSetup -Test

# 真实视频端到端自检
.\out\ScreenboxLite.exe --self-test-ui "D:\test.mp4"

# 性能基准测试
.\out\ScreenboxLite.exe --bench "D:\test.mp4" ".\bench_report.txt"

# 查看仓库状态 / 拉取更新 / 发布新版本
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\RepoSync.ps1 status
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\RepoSync.ps1 pull -Only ScreenboxLite
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\RepoSync.ps1 push -Only ScreenboxLite -Message "更新说明"
```

## 目录结构

```text
ScreenboxLite/
├── build.ps1                  # 编译主程序与安装包（-Test 执行自检）
├── version.txt                # 版本号 (2.0.8)
├── tools/
│   ├── fetch-libmpv.ps1       # 下载并按 SHA256 校验 libmpv-2.dll
│   └── RepoSync.ps1           # Git 同步、Release 上传与本机部署脚本
├── lib/libmpv.lock            # libmpv 版本与哈希锁定文件
├── setup/ScreenboxSetup.cs    # 安装、更新与卸载程序源码
├── docs/
│   ├── BUILD_LOG.md           # 版本构建与修复记录
│   └── perf-baseline.md       # 性能基线报告
└── src/
    ├── Program.cs             # DPI 配置与命令行入口
    ├── SelfTest.cs            # 选框、布局防遮挡、镜像像素与连续截图自检
    ├── Core/                  # 日志、计时、设置、播放列表与 PNG 编码写入
    ├── Mpv/                   # libmpv 异步封装、双缓冲抓帧与按需时间轴缩略图
    └── Ui/                    # 视频宿主、帧导航、主界面、截图覆盖层与历史抽屉
```

## 开源协议

沿用上游 [Screenbox](https://github.com/huynhsontung/Screenbox) 协议（GPL-3.0 License）。
