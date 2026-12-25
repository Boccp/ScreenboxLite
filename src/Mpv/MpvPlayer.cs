using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenboxLite.Core;

namespace ScreenboxLite.Mpv
{
    /// <summary>
    /// 可复用的原始 Bgr32 视频帧像素缓冲区（双缓冲复用，消除逐帧滚轮时的 LOH 大数组与非托管 WIC 纹理泄漏）。
    /// </summary>
    internal sealed class RawFrameBuffer
    {
        public byte[] Pixels;
        public int Width;
        public int Height;
        public int Stride;
        public bool IsMirrored;

        public bool IsValid
        {
            get { return Pixels != null && Width > 0 && Height > 0 && Stride >= Width * 4 && Pixels.Length >= Stride * Height; }
        }

        public void EnsureCapacity(int neededBytes)
        {
            if (Pixels == null || Pixels.Length < neededBytes)
            {
                Pixels = new byte[neededBytes];
            }
        }

        public void Clear()
        {
            Pixels = null;
            Width = 0;
            Height = 0;
            Stride = 0;
            IsMirrored = false;
        }

        /// <summary>原位水平翻转每一行 Bgr32 像素（零内存分配）。</summary>
        public void FlipHorizontalInPlace()
        {
            if (!IsValid) return;
            byte[] buf = Pixels;
            int w = Width;
            int h = Height;
            int stride = Stride;
            for (int y = 0; y < h; y++)
            {
                int l = y * stride;
                int r = l + (w - 1) * 4;
                while (l < r)
                {
                    byte b0 = buf[l];
                    byte b1 = buf[l + 1];
                    byte b2 = buf[l + 2];
                    byte b3 = buf[l + 3];

                    buf[l] = buf[r];
                    buf[l + 1] = buf[r + 1];
                    buf[l + 2] = buf[r + 2];
                    buf[l + 3] = buf[r + 3];

                    buf[r] = b0;
                    buf[r + 1] = b1;
                    buf[r + 2] = b2;
                    buf[r + 3] = b3;

                    l += 4;
                    r -= 4;
                }
            }
            IsMirrored = !IsMirrored;
        }
    }

    /// <summary>
    /// libmpv 播放器封装。
    /// - 视频直接渲染到宿主 HWND（d3d11 + 硬解，零拷贝），由 mpv 负责呈现节奏；
    /// - UI 线程（--wid 宿主窗口所属线程）严格只调用异步无锁接口（mpv_command_async / mpv_set_property_async / 原子缓存读取），
    ///   彻底杜绝 UI 线程与 vo_gpu_next / w32_common 窗口线程互等造成的“无响应”死锁；
    /// - 原始帧抓取（screenshot-raw）通过串行门控在后台线程写入可复用字节缓冲区，避免并发抓帧与非托管位图堆积。
    /// </summary>
    internal sealed class MpvPlayer : IDisposable
    {
        private IntPtr _h;
        private readonly Dispatcher _ui;
        private Thread _eventThread;
        private volatile bool _disposed;
        private long _nextCmdId;
        private readonly object _grabGate = new object();

        // 后台事件线程实时同步的无锁状态（供 UI 线程零阻塞读取，绝不在 UI 线程调用同步 mpv_get_property）
        private long _liveTimePosBits;
        private volatile bool _corePaused = true;
        private volatile bool _coreEof;
        private volatile bool _userPaused = true;
        private long _activeStepCmdId;
        private ulong _workerLastAckedCmdId;
        private ulong _workerLastAckedAnyId;
        private ulong _lastPauseSetId;
        private int _timePostQueued;

        // ---- UI 线程可读的状态 ----
        public double TimePos { get; private set; }
        public double Duration { get; private set; }
        public bool Paused { get; private set; }
        public double Fps { get; private set; }
        public int VideoWidth { get; private set; }
        public int VideoHeight { get; private set; }
        public bool EofReached { get; private set; }
        public string CurrentPath { get; private set; }
        public ulong LastAckedCmdId { get; private set; }
        public bool HasVideo { get { return VideoWidth > 0 && VideoHeight > 0; } }

        /// <summary>后台事件线程实时维护的精确播放位置（无锁读取，不触发同步 libmpv 调用）。</summary>
        public double LiveTimePos
        {
            get { return BitConverter.Int64BitsToDouble(Interlocked.Read(ref _liveTimePosBits)); }
        }

        /// <summary>后台事件线程实时维护的 mpv 内核暂停标志（无锁读取，不触发同步 libmpv 调用）。</summary>
        public bool LivePaused
        {
            get { return _corePaused; }
        }

        /// <summary>当前是否有尚未落定的 frame-step 步进命令在 mpv 内核中执行。</summary>
        public bool IsSteppingInCore
        {
            get { return Interlocked.Read(ref _activeStepCmdId) != 0; }
        }

        /// <summary>帧时长（秒），fps 未知时按 30fps 估计。</summary>
        public double FrameDuration { get { return Fps > 1 ? 1.0 / Fps : 1.0 / 30.0; } }

        public event Action FileLoaded;
        public event Action<int> EndFile;          // reason
        public event Action PlaybackRestart;       // seek 完成、新帧已就绪
        public event Action TimeChanged;
        public event Action PauseChanged;
        public event Action VideoChanged;          // 尺寸/帧率/时长
        public event Action VideoReconfig;         // VO 重新配置（窗口可能重建）
        public event Action<ulong, int> CommandReply; // (cmdId, error)
        public event Action<ulong> StepCompleted;  // frame-step 帧呈现完毕且内核重新归位暂停

        private const ulong IdTime = 1, IdDuration = 2, IdPause = 3, IdWidth = 4, IdHeight = 5,
                            IdFps = 6, IdEof = 7, IdVfFps = 8;

        /// <summary>
        /// D3D11VA 零拷贝硬解额外表面数上限：AV1 硬解在 NVIDIA/Intel/AMD 上受 Texture2DArray 切片总数硬限（RTX 实测 AV1 在 >36 时即发生 64 切片越界静默花屏），
        /// 16 帧既远高于 mpv 默认值 6（满足连续回退逐帧与抓帧），又跨显卡保持在 AV1/HEVC/H.264 零花屏安全区内。
        /// </summary>
        internal static readonly int DefaultHwdecExtraFrames = 16;

        public MpvPlayer(Dispatcher ui)
        {
            _ui = ui;
        }

        public static string LibraryVersion()
        {
            ulong v = MpvNative.mpv_client_api_version();
            return (v >> 16) + "." + (v & 0xFFFF);
        }

        public void Initialize(IntPtr hostHwnd, bool startSilent = true)
        {
            _h = MpvNative.mpv_create();
            if (_h == IntPtr.Zero) throw new InvalidOperationException("mpv_create 失败");

            var opts = new List<KeyValuePair<string, string>>
            {
                Opt("wid", hostHwnd.ToInt64().ToString(CultureInfo.InvariantCulture)),
                Opt("config", "no"),               // 不读取用户的 mpv.conf，行为可预期
                Opt("terminal", "no"),
                Opt("load-scripts", "no"),
                Opt("ytdl", "no"),
                Opt("osc", "no"),
                Opt("osd-level", "0"),
                Opt("input-default-bindings", "no"),
                Opt("input-vo-keyboard", "no"),    // 键盘一律由 WPF 处理（含输入法下的物理键）
                Opt("input-cursor", "no"),         // 鼠标一律由 WPF 处理
                Opt("cursor-autohide", "no"),
                Opt("force-window", "yes"),        // 窗口常驻，切换视频不重建
                Opt("idle", "yes"),
                Opt("keep-open", "yes"),           // 播完停在最后一帧
                Opt("vo", "gpu-next"),
                Opt("gpu-api", "d3d11"),
                Opt("hwdec", "auto-safe"),         // 硬解（含 AV1/HEVC），不再需要 ffmpeg 转码
                Opt("hwdec-extra-frames", DefaultHwdecExtraFrames.ToString(CultureInfo.InvariantCulture)), // 跨显卡 AV1 D3D11VA 安全上限（实测 >36 触发 64 切片越界花屏），兼顾回退逐帧与抓帧帧池余量
                Opt("aid", startSilent ? "no" : "auto"), // 锁0/静音时直接关闭音轨解码，完全不打开 Windows WASAPI 音频会话且加速起播
                Opt("sid", "no"),                  // 不加载内封字幕轨，避免 libass 首次扫描系统字体库造成数秒打开卡顿
                Opt("sub-auto", "no"),             // 禁止打开视频时扫描同目录全部文件匹配外挂字幕（大目录下会阻塞数秒）
                Opt("audio-file-auto", "no"),      // 禁止扫描同目录匹配外挂音轨
                Opt("audio-pitch-correction", "yes"),
                Opt("hr-seek", "yes"),             // 绝对定位一律精确到帧
                Opt("hr-seek-framedrop", "yes"),   // 实测：精确跳转快约 2 倍、4K 长 GOP 回退 p50 从 1180ms 降至 83ms，落点一致
                Opt("cache", "auto"),              // 本地文件走原生随机访问 + demuxer 包缓存，避免 stream_cache 预读阻塞 .ts/mp4 首包探测
                Opt("demuxer-lavf-analyzeduration", "0.8"), // 限制流信息探测上限 0.8s（默认 5s 会使含空子流的 .ts 打开卡顿 3.6~5.1s）
                Opt("demuxer-lavf-probesize", "4194304"),   // 4MiB 快速首帧探测
                Opt("demuxer-max-bytes", "128MiB"),
                Opt("demuxer-max-back-bytes", "128MiB"),
                Opt("screenshot-format", "png")
            };
            _audioEnabled = !startSilent;
            foreach (var kv in opts) SetOption(kv.Key, kv.Value);
            // 调优/对比实验用：SCREENBOX_MPV_OPTS="key=value;key2=value2"
            string extra = Environment.GetEnvironmentVariable("SCREENBOX_MPV_OPTS");
            if (!string.IsNullOrEmpty(extra))
            {
                foreach (string pair in extra.Split(';'))
                {
                    int eq = pair.IndexOf('=');
                    if (eq > 0) SetOption(pair.Substring(0, eq).Trim(), pair.Substring(eq + 1).Trim());
                }
            }

            int err = MpvNative.mpv_initialize(_h);
            if (err < 0) throw new InvalidOperationException("mpv_initialize 失败: " + MpvNative.ErrorString(err));

            // 仅订阅 error 级别日志，避免损坏 .ts (mpegts) 流解复用时每秒数千条 Packet corrupt 警告塞满 libmpv 事件环导致丢事件
            MpvNative.mpv_request_log_messages(_h, MpvNative.Utf8("error"));
            Observe(IdTime, "time-pos", MpvFormat.Double);
            Observe(IdDuration, "duration", MpvFormat.Double);
            Observe(IdPause, "pause", MpvFormat.Flag);
            Observe(IdWidth, "dwidth", MpvFormat.Int64);
            Observe(IdHeight, "dheight", MpvFormat.Int64);
            Observe(IdFps, "container-fps", MpvFormat.Double);
            Observe(IdVfFps, "estimated-vf-fps", MpvFormat.Double);
            Observe(IdEof, "eof-reached", MpvFormat.Flag);

            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv-events" };
            _eventThread.Start();
            Log.Info("mpv 初始化完成，client API " + LibraryVersion());
        }

        private static KeyValuePair<string, string> Opt(string k, string v)
        {
            return new KeyValuePair<string, string>(k, v);
        }

        private void SetOption(string name, string value)
        {
            int err = MpvNative.mpv_set_option_string(_h, MpvNative.Utf8(name), MpvNative.Utf8(value));
            if (err < 0) Log.Warn("mpv 选项 " + name + "=" + value + " 无效: " + MpvNative.ErrorString(err));
        }

        private void Observe(ulong id, string name, MpvFormat fmt)
        {
            MpvNative.mpv_observe_property(_h, id, MpvNative.Utf8(name), fmt);
        }

        // ================= 命令（UI 线程全异步无锁） =================

        private double _userSpeed = 1.0;
        private bool _turboActive;
        private bool _audioEnabled;
        private volatile bool _dirtyForResume;
        private volatile bool _horizontalMirror;
        private static string _hflipShaderPath;
        private static volatile bool _grabMirrorProbed;
        private static volatile bool _grabIncludesMirrorShader;
        private RawFrameBuffer _probeScratch;

        public bool IsHorizontalMirrored { get { return _horizontalMirror; } }

        public void Load(string path)
        {
            CurrentPath = path;
            TimePos = 0;
            Interlocked.Exchange(ref _liveTimePosBits, BitConverter.DoubleToInt64Bits(0.0));
            Interlocked.Exchange(ref _activeStepCmdId, 0);
            _coreEof = false;
            Duration = 0;
            EofReached = false;
            _dirtyForResume = false;
            EndStepping();
            CommandAsync("loadfile", path, "replace");
        }

        public void SetPause(bool pause)
        {
            Interlocked.Exchange(ref _activeStepCmdId, 0);
            EndStepping();
            if (!pause && _dirtyForResume)
            {
                _dirtyForResume = false;
                if (!EofReached && Duration > 0)
                {
                    double pts = LiveTimePos;
                    if (pts <= 0) pts = TimePos;
                    if (pts > 0)
                        SeekAbsolute(Math.Max(0, pts - FrameDuration * 0.25), true);
                }
            }
            _userPaused = pause;
            if (Paused != pause)
            {
                Paused = pause;
                Raise(PauseChanged);
            }
            ulong pid = (ulong)Interlocked.Increment(ref _nextCmdId);
            _lastPauseSetId = pid;
            SetFlagAsync("pause", pause, pid);
        }

        public void ClearActiveStep()
        {
            Interlocked.Exchange(ref _activeStepCmdId, 0);
        }

        public void AbortStepToPause()
        {
            if (Interlocked.Exchange(ref _activeStepCmdId, 0) != 0)
            {
                EndStepping();
                _userPaused = true;
                if (!Paused)
                {
                    Paused = true;
                    Raise(PauseChanged);
                }
                ulong pid = (ulong)Interlocked.Increment(ref _nextCmdId);
                _lastPauseSetId = pid;
                SetFlagAsync("pause", true, pid);
            }
        }

        public void SetSpeed(double speed)
        {
            _userSpeed = speed;
            if (!_turboActive) SetDoubleAsync("speed", speed);
        }

        public void SetVolume(double volume01) { SetDoubleAsync("volume", Math.Round(volume01 * 100.0, 1)); }
        public void SetMute(bool mute) { SetFlagAsync("mute", mute); }

        /// <summary>锁0或静音时彻底关闭音轨解码与 WASAPI 音频流（0 后台音频会话占用）；解除静音且音量 > 0 时即时切回 auto。</summary>
        public void SetAudioTrackEnabled(bool enabled)
        {
            if (_disposed || _h == IntPtr.Zero || _audioEnabled == enabled) return;
            _audioEnabled = enabled;
            CommandAsync("set", "aid", enabled ? "auto" : "no");
        }

        /// <summary>GPU 着色器级无损水平镜像翻转（异步投递，绝不在 UI 线程阻塞等待 VO 编译着色器）。</summary>
        public void SetHorizontalMirror(bool mirror)
        {
            if (_h == IntPtr.Zero || _horizontalMirror == mirror) return;
            _horizontalMirror = mirror;
            if (mirror)
            {
                string shader = EnsureHflipShaderFile();
                CommandAsync("change-list", "glsl-shaders", "set", shader);
            }
            else
            {
                CommandAsync("change-list", "glsl-shaders", "clr", "");
            }
        }

        private static string EnsureHflipShaderFile()
        {
            if (!string.IsNullOrEmpty(_hflipShaderPath) && File.Exists(_hflipShaderPath))
                return _hflipShaderPath;
            string dir = Path.Combine(Path.GetTempPath(), "ScreenboxLite");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "hflip_main_v1.glsl");
            const string glsl =
                "//!HOOK MAIN\n" +
                "//!BIND HOOKED\n" +
                "//!DESC Screenbox Horizontal Mirror\n" +
                "vec4 hook() {\n" +
                "    return HOOKED_tex(vec2(1.0 - HOOKED_pos.x, HOOKED_pos.y));\n" +
                "}\n";
            if (!File.Exists(path))
                File.WriteAllText(path, glsl, new UTF8Encoding(false));
            _hflipShaderPath = path;
            return path;
        }

        /// <summary>精确定位（exact=false 时只到关键帧，用于拖动预览）。</summary>
        public ulong SeekAbsolute(double seconds, bool exact)
        {
            Interlocked.Exchange(ref _activeStepCmdId, 0);
            return CommandAsync("seek", seconds.ToString("0.######", CultureInfo.InvariantCulture), exact ? "absolute+exact" : "absolute+keyframes");
        }

        public enum StepMode { Play, Seek, Turbo }

        /// <summary>
        /// 逐帧前进方式：仅对 1~2 帧微小步进使用原生 frame-step（绝不篡改 speed 为 12x，彻底杜绝自动快进跑帧与音画失步警告）；
        /// 3 帧及以上连滚由 FrameNavigator 直接合并为单次 hr-seek-framedrop 精确跳转。
        /// </summary>
        public static StepMode ForwardStepMode = StepMode.Play;

        public ulong FrameStep(int frames)
        {
            int count = Math.Max(1, frames);
            string n = count.ToString(CultureInfo.InvariantCulture);
            _dirtyForResume = true;
            ulong cid;
            switch (ForwardStepMode)
            {
                case StepMode.Seek:
                    cid = CommandAsync("frame-step", n, "seek");
                    break;
                default:
                    cid = CommandAsync("frame-step", n, "mute");
                    break;
            }
            if (cid != 0)
            {
                Interlocked.Exchange(ref _activeStepCmdId, (long)cid);
                MpvNative.mpv_wakeup(_h);
            }
            return cid;
        }

        /// <summary>逐帧序列结束（由导航器调用），恢复用户设定的正常播放速度。</summary>
        public void EndStepping()
        {
            if (_turboActive)
            {
                _turboActive = false;
                SetDoubleAsync("speed", _userSpeed);
            }
        }

        public ulong FrameBackStep()
        {
            Interlocked.Exchange(ref _activeStepCmdId, 0);
            _dirtyForResume = true;
            return CommandAsync("frame-back-step");
        }

        /// <summary>
        /// 在后台线程中串行抓取当前视频原始帧到可复用缓冲区（零 WIC 对象泄漏、零 LOH 重复分配），
        /// 并自动将缓冲区的镜像方向对齐至 wantMirrored。请勿在 UI 线程高频调用。
        /// </summary>
        public bool GrabFrameInto(RawFrameBuffer dst, bool wantMirrored)
        {
            if (_disposed || _h == IntPtr.Zero || dst == null) return false;
            lock (_grabGate)
            {
                if (_disposed || _h == IntPtr.Zero) return false;
                bool activeShader = _horizontalMirror;
                if (!GrabRawOnce(dst)) return false;

                if (activeShader && !_grabMirrorProbed && !IsCenterRowSymmetric(dst))
                {
                    if (_probeScratch == null) _probeScratch = new RawFrameBuffer();
                    string shader = EnsureHflipShaderFile();
                    CommandSyncOnWorker("change-list", "glsl-shaders", "clr", "");
                    bool okNoShader = GrabRawOnce(_probeScratch);
                    if (_horizontalMirror)
                        CommandSyncOnWorker("change-list", "glsl-shaders", "set", shader);
                    if (okNoShader && !IsCenterRowSymmetric(_probeScratch))
                    {
                        _grabIncludesMirrorShader = !AreCenterRowsIdentical(dst, _probeScratch);
                        _grabMirrorProbed = true;
                    }
                    _probeScratch.Clear();
                }

                bool rawAlreadyMirrored = activeShader && _grabIncludesMirrorShader;
                dst.IsMirrored = rawAlreadyMirrored;
                if (dst.IsMirrored != wantMirrored)
                {
                    dst.FlipHorizontalInPlace();
                }
                return true;
            }
        }

        private bool GrabRawOnce(RawFrameBuffer dst)
        {
            if (_disposed || _h == IntPtr.Zero) return false;
            IntPtr[] args = MpvNative.AllocArgs(new[] { "screenshot-raw", "video", "bgr0" });
            try
            {
                MpvNode result;
                int err = MpvNative.mpv_command_ret(_h, args, out result);
                if (err < 0)
                {
                    Log.Warn("screenshot-raw 失败: " + MpvNative.ErrorString(err));
                    return false;
                }
                try
                {
                    return CopyNodeToBuffer(result, dst);
                }
                finally
                {
                    MpvNative.mpv_free_node_contents(ref result);
                }
            }
            finally
            {
                MpvNative.FreeArgs(args);
            }
        }

        private static bool CopyNodeToBuffer(MpvNode node, RawFrameBuffer dst)
        {
            if (node.Format != MpvFormat.NodeMap || node.U == IntPtr.Zero) return false;
            var list = (MpvNodeList)Marshal.PtrToStructure(node.U, typeof(MpvNodeList));
            long w = 0, h = 0, srcStride = 0;
            IntPtr data = IntPtr.Zero;
            long size = 0;
            int nodeSize = Marshal.SizeOf(typeof(MpvNode));
            for (int i = 0; i < list.Num; i++)
            {
                string key = MpvNative.FromUtf8(Marshal.ReadIntPtr(list.Keys, i * IntPtr.Size));
                IntPtr valPtr = new IntPtr(list.Values.ToInt64() + i * nodeSize);
                var val = (MpvNode)Marshal.PtrToStructure(valPtr, typeof(MpvNode));
                switch (key)
                {
                    case "w": w = val.U.ToInt64(); break;
                    case "h": h = val.U.ToInt64(); break;
                    case "stride": srcStride = val.U.ToInt64(); break;
                    case "data":
                        if (val.Format == MpvFormat.ByteArray && val.U != IntPtr.Zero)
                        {
                            var ba = (MpvByteArray)Marshal.PtrToStructure(val.U, typeof(MpvByteArray));
                            data = ba.Data;
                            size = (long)ba.Size.ToUInt64();
                        }
                        break;
                }
            }
            if (w <= 0 || h <= 0 || w > 16384 || h > 16384 || srcStride < w * 4 || data == IntPtr.Zero || size < srcStride * h)
                return false;

            int iw = (int)w;
            int ih = (int)h;
            int dstStride = iw * 4;
            int totalBytes = dstStride * ih;
            dst.EnsureCapacity(totalBytes);
            if (srcStride == dstStride)
            {
                Marshal.Copy(data, dst.Pixels, 0, totalBytes);
            }
            else
            {
                long basePtr = data.ToInt64();
                for (int y = 0; y < ih; y++)
                {
                    Marshal.Copy(new IntPtr(basePtr + y * srcStride), dst.Pixels, y * dstStride, dstStride);
                }
            }
            dst.Width = iw;
            dst.Height = ih;
            dst.Stride = dstStride;
            return true;
        }

        private static bool IsCenterRowSymmetric(RawFrameBuffer b)
        {
            if (b == null || !b.IsValid || b.Width < 4) return true;
            int rowOff = (b.Height / 2) * b.Stride;
            int l = rowOff;
            int r = rowOff + (b.Width - 1) * 4;
            byte[] px = b.Pixels;
            while (l < r)
            {
                if (px[l] != px[r] || px[l + 1] != px[r + 1] || px[l + 2] != px[r + 2])
                    return false;
                l += 4;
                r -= 4;
            }
            return true;
        }

        private static bool AreCenterRowsIdentical(RawFrameBuffer a, RawFrameBuffer b)
        {
            if (a == null || b == null || !a.IsValid || !b.IsValid) return true;
            if (a.Width != b.Width || a.Height != b.Height) return true;
            int rowA = (a.Height / 2) * a.Stride;
            int rowB = (b.Height / 2) * b.Stride;
            int bytes = a.Width * 4;
            for (int i = 0; i < bytes; i++)
            {
                if (a.Pixels[rowA + i] != b.Pixels[rowB + i]) return false;
            }
            return true;
        }

        private void CommandSyncOnWorker(params string[] args)
        {
            if (_disposed || _h == IntPtr.Zero) return;
            IntPtr[] a = MpvNative.AllocArgs(args);
            try
            {
                MpvNative.mpv_command(_h, a);
            }
            finally
            {
                MpvNative.FreeArgs(a);
            }
        }

        /// <summary>
        /// 兼容自检与基准测试的单次抓帧接口（返回独立托管数组构建的冻结位图）。
        /// </summary>
        public BitmapSource GrabFrame()
        {
            var tmp = new RawFrameBuffer();
            if (!GrabFrameInto(tmp, _horizontalMirror)) return null;
            var bmp = BitmapSource.Create(tmp.Width, tmp.Height, 96, 96, PixelFormats.Bgr32, null, tmp.Pixels, tmp.Stride);
            bmp.Freeze();
            return bmp;
        }

        public ulong CommandAsync(params string[] args)
        {
            if (_disposed || _h == IntPtr.Zero) return 0;
            ulong id = (ulong)Interlocked.Increment(ref _nextCmdId);
            IntPtr[] a = MpvNative.AllocArgs(args);
            try
            {
                int err = MpvNative.mpv_command_async(_h, id, a);
                if (err < 0)
                {
                    Log.Warn("mpv 命令失败 " + string.Join(" ", args) + ": " + MpvNative.ErrorString(err));
                    return 0;
                }
                return id;
            }
            finally
            {
                MpvNative.FreeArgs(a); // mpv 在调用返回前已复制参数
            }
        }

        public string GetString(string name)
        {
            if (_disposed || _h == IntPtr.Zero) return null;
            IntPtr p = MpvNative.mpv_get_property_string(_h, MpvNative.Utf8(name));
            if (p == IntPtr.Zero) return null;
            try { return MpvNative.FromUtf8(p); }
            finally { MpvNative.mpv_free(p); }
        }

        public double GetDouble(string name, double fallback)
        {
            if (_disposed || _h == IntPtr.Zero) return fallback;
            double v;
            return MpvNative.mpv_get_property(_h, MpvNative.Utf8(name), MpvFormat.Double, out v) >= 0 ? v : fallback;
        }

        private void SetFlagAsync(string name, bool value, ulong replyId = 0)
        {
            if (_disposed || _h == IntPtr.Zero) return;
            int v = value ? 1 : 0;
            MpvNative.mpv_set_property_async(_h, replyId, MpvNative.Utf8(name), MpvFormat.Flag, ref v);
        }

        private void SetDoubleAsync(string name, double value)
        {
            if (_disposed || _h == IntPtr.Zero) return;
            MpvNative.mpv_set_property_async(_h, 0, MpvNative.Utf8(name), MpvFormat.Double, ref value);
        }

        private void RefreshLiveStateFromWorker()
        {
            if (_disposed || _h == IntPtr.Zero) return;
            int pFlag;
            if (MpvNative.mpv_get_property(_h, MpvNative.Utf8("pause"), MpvFormat.Flag, out pFlag) >= 0)
            {
                _corePaused = pFlag != 0;
            }
            int eofFlag;
            if (MpvNative.mpv_get_property(_h, MpvNative.Utf8("eof-reached"), MpvFormat.Flag, out eofFlag) >= 0)
            {
                _coreEof = eofFlag != 0;
            }
            double tp;
            if (MpvNative.mpv_get_property(_h, MpvNative.Utf8("time-pos"), MpvFormat.Double, out tp) >= 0)
            {
                Interlocked.Exchange(ref _liveTimePosBits, BitConverter.DoubleToInt64Bits(tp));
            }
        }

        /// <summary>
        /// 在后台事件线程精确探测 frame-step 是否已完成：
        /// libmpv 执行 frame-step 时会在内部短暂把 pause 从 1 切到 0 再切回 1，因首尾均为 1 常被属性观察器合并而不发 IdPause 事件；
        /// 通过在步进在途期间以 8ms 细粒度唤醒复核内核 pause/eof 状态，彻底根除 StepForward 苦等 5 秒超时兜底的假死 Bug。
        /// </summary>
        private void CheckActiveStepOnWorker()
        {
            long stepId = Interlocked.Read(ref _activeStepCmdId);
            if (stepId <= 0 || _disposed || _h == IntPtr.Zero) return;
            ulong uStepId = (ulong)stepId;
            if (_workerLastAckedCmdId < uStepId) return;

            int pFlag = 0;
            int eofFlag = 0;
            bool gotPause = MpvNative.mpv_get_property(_h, MpvNative.Utf8("pause"), MpvFormat.Flag, out pFlag) >= 0;
            bool gotEof = MpvNative.mpv_get_property(_h, MpvNative.Utf8("eof-reached"), MpvFormat.Flag, out eofFlag) >= 0;
            if (gotPause) _corePaused = pFlag != 0;
            if (gotEof) _coreEof = eofFlag != 0;

            if (_corePaused || _coreEof)
            {
                if (Interlocked.CompareExchange(ref _activeStepCmdId, 0, stepId) == stepId)
                {
                    double tp;
                    if (MpvNative.mpv_get_property(_h, MpvNative.Utf8("time-pos"), MpvFormat.Double, out tp) >= 0)
                    {
                        Interlocked.Exchange(ref _liveTimePosBits, BitConverter.DoubleToInt64Bits(tp));
                    }
                    Post(() =>
                    {
                        TimePos = LiveTimePos;
                        var h = StepCompleted;
                        if (h != null) h(uStepId);
                    });
                }
            }
        }

        // ================= 事件循环（后台线程） =================

        private void EventLoop()
        {
            while (!_disposed)
            {
                bool stepping = Interlocked.Read(ref _activeStepCmdId) != 0;
                IntPtr evPtr = MpvNative.mpv_wait_event(_h, stepping ? 0.008 : -1.0);
                if (evPtr == IntPtr.Zero) continue;
                var ev = (MpvEvent)Marshal.PtrToStructure(evPtr, typeof(MpvEvent));
                try
                {
                    switch (ev.EventId)
                    {
                        case MpvEventId.Shutdown:
                            return;
                        case MpvEventId.None:
                            break;
                        case MpvEventId.SetPropertyReply:
                            if (ev.ReplyUserdata > _workerLastAckedAnyId)
                                _workerLastAckedAnyId = ev.ReplyUserdata;
                            break;
                        case MpvEventId.PropertyChange:
                            HandleProperty(ev);
                            break;
                        case MpvEventId.CommandReply:
                            {
                                ulong cid = ev.ReplyUserdata;
                                int errCode = ev.Error;
                                if (cid > _workerLastAckedCmdId) _workerLastAckedCmdId = cid;
                                if (cid > _workerLastAckedAnyId) _workerLastAckedAnyId = cid;
                                if (errCode < 0)
                                {
                                    Log.Warn("mpv 异步命令错误 #" + cid + ": " + MpvNative.ErrorString(errCode));
                                    long curStep = Interlocked.Read(ref _activeStepCmdId);
                                    if (curStep > 0 && (ulong)curStep == cid)
                                        Interlocked.CompareExchange(ref _activeStepCmdId, 0, curStep);
                                }
                                RefreshLiveStateFromWorker();
                                Post(() =>
                                {
                                    if (cid > LastAckedCmdId) LastAckedCmdId = cid;
                                    var h = CommandReply;
                                    if (h != null) h(cid, errCode);
                                });
                            }
                            break;
                        case MpvEventId.FileLoaded:
                            RefreshLiveStateFromWorker();
                            Post(() => Raise(FileLoaded));
                            break;
                        case MpvEventId.EndFile:
                            {
                                Interlocked.Exchange(ref _activeStepCmdId, 0);
                                var ef = (MpvEventEndFile)Marshal.PtrToStructure(ev.Data, typeof(MpvEventEndFile));
                                int reason = ef.Reason;
                                if (reason == 4) Log.Warn("播放出错: " + MpvNative.ErrorString(ef.Error));
                                Post(() => { var h = EndFile; if (h != null) h(reason); });
                            }
                            break;
                        case MpvEventId.PlaybackRestart:
                            RefreshLiveStateFromWorker();
                            Post(() =>
                            {
                                TimePos = LiveTimePos;
                                Raise(PlaybackRestart);
                            });
                            break;
                        case MpvEventId.QueueOverflow:
                            RefreshLiveStateFromWorker();
                            Post(() =>
                            {
                                TimePos = LiveTimePos;
                                Raise(PlaybackRestart);
                            });
                            break;
                        case MpvEventId.VideoReconfig:
                            Post(() => Raise(VideoReconfig));
                            break;
                        case MpvEventId.LogMessage:
                            {
                                var lm = (MpvEventLogMessage)Marshal.PtrToStructure(ev.Data, typeof(MpvEventLogMessage));
                                Log.Warn("mpv[" + MpvNative.FromUtf8(lm.Prefix) + "] " + (MpvNative.FromUtf8(lm.Text) ?? "").TrimEnd());
                            }
                            break;
                    }
                    if (Interlocked.Read(ref _activeStepCmdId) != 0)
                    {
                        CheckActiveStepOnWorker();
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(ex, "处理 mpv 事件 " + ev.EventId);
                }
            }
        }

        private void HandleProperty(MpvEvent ev)
        {
            var p = (MpvEventProperty)Marshal.PtrToStructure(ev.Data, typeof(MpvEventProperty));
            bool has = p.Format != MpvFormat.None && p.Data != IntPtr.Zero;
            double d = 0;
            long l = 0;
            if (has)
            {
                if (p.Format == MpvFormat.Double) d = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p.Data));
                else if (p.Format == MpvFormat.Int64) l = Marshal.ReadInt64(p.Data);
                else if (p.Format == MpvFormat.Flag) l = Marshal.ReadInt32(p.Data);
            }
            switch (ev.ReplyUserdata)
            {
                case IdTime:
                    if (has) Interlocked.Exchange(ref _liveTimePosBits, BitConverter.DoubleToInt64Bits(d));
                    PostTimeCoalesced();
                    break;
                case IdDuration:
                    Post(() => { Duration = has ? d : 0; Raise(VideoChanged); });
                    break;
                case IdPause:
                    {
                        bool pausedNow = has && l != 0;
                        _corePaused = pausedNow;
                        // frame-step 期间 mpv 内部短暂置 pause=0 绝不污染 UI 的 Paused 状态（防止误判为“正在播放”导致拖动进度条松手后自动播放）；
                        // 仅当无逐帧命令在途且已越过最近一次 SetPause 请求后，才同步 mpv 主动暂停（例如播到片尾 keep-open 自动暂停）。
                        if (Interlocked.Read(ref _activeStepCmdId) == 0 && _workerLastAckedAnyId >= _lastPauseSetId)
                        {
                            _userPaused = pausedNow;
                            Post(() =>
                            {
                                if (Interlocked.Read(ref _activeStepCmdId) == 0 && Paused != pausedNow)
                                {
                                    Paused = pausedNow;
                                    Raise(PauseChanged);
                                }
                            });
                        }
                    }
                    break;
                case IdWidth:
                    Post(() => { VideoWidth = has ? (int)l : 0; Raise(VideoChanged); });
                    break;
                case IdHeight:
                    Post(() => { VideoHeight = has ? (int)l : 0; Raise(VideoChanged); });
                    break;
                case IdFps:
                case IdVfFps:
                    if (has && d > 1 && d < 1000)
                    {
                        // 帧率稳定时避免每秒 60 次向 UI 线程派发冗余委托
                        if (Math.Abs(Fps - d) > 0.005)
                            Post(() => { Fps = d; });
                    }
                    break;
                case IdEof:
                    {
                        bool eofNow = has && l != 0;
                        _coreEof = eofNow;
                        Post(() => { EofReached = eofNow; });
                    }
                    break;
            }
        }

        private void PostTimeCoalesced()
        {
            if (_disposed) return;
            if (Interlocked.CompareExchange(ref _timePostQueued, 1, 0) != 0) return;
            _ui.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                Interlocked.Exchange(ref _timePostQueued, 0);
                if (_disposed) return;
                TimePos = LiveTimePos;
                Raise(TimeChanged);
            }));
        }

        private void Post(Action a)
        {
            if (_disposed) return;
            // 使用 Normal 优先级而非 Send(10)，防止高频 mpv 事件饿死 WPF Input(5) 与 Render(7) 导致界面假死
            _ui.BeginInvoke(DispatcherPriority.Normal, a);
        }

        private static void Raise(Action a)
        {
            if (a != null) a();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            IntPtr h = _h;
            if (h == IntPtr.Zero) return;
            // 异步发出 quit 并唤醒事件线程，绝不在拥有 HWND 的 UI 线程上阻塞调用同步 mpv_command
            IntPtr[] a = MpvNative.AllocArgs(new[] { "quit" });
            try
            {
                MpvNative.mpv_command_async(h, 0, a);
                MpvNative.mpv_wakeup(h);
            }
            finally
            {
                MpvNative.FreeArgs(a);
            }
            if (_eventThread != null && !_eventThread.Join(2500)) Log.Warn("mpv 事件线程未在 2.5 秒内退出");
            lock (_grabGate)
            {
                _h = IntPtr.Zero;
            }
            MpvNative.mpv_terminate_destroy(h);
        }
    }
}
