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
        private volatile bool _livePaused = true;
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

        /// <summary>后台事件线程实时维护的暂停状态（无锁读取，不触发同步 libmpv 调用）。</summary>
        public bool LivePaused
        {
            get { return _livePaused; }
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

        private const ulong IdTime = 1, IdDuration = 2, IdPause = 3, IdWidth = 4, IdHeight = 5,
                            IdFps = 6, IdEof = 7, IdVfFps = 8;

        public MpvPlayer(Dispatcher ui)
        {
            _ui = ui;
        }

        public static string LibraryVersion()
        {
            ulong v = MpvNative.mpv_client_api_version();
            return (v >> 16) + "." + (v & 0xFFFF);
        }

        public void Initialize(IntPtr hostHwnd)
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
                Opt("hwdec-extra-frames", "48"),   // 充足的硬解帧池：彻底杜绝频繁回退逐帧/抓帧耗尽 d3d11va 表面导致恢复播放卡顿与花屏乱序
                Opt("audio-pitch-correction", "yes"),
                Opt("hr-seek", "yes"),             // 绝对定位一律精确到帧
                Opt("hr-seek-framedrop", "yes"),   // 实测：精确跳转快约 2 倍、4K 长 GOP 回退 p50 从 1180ms 降至 83ms，落点一致
                Opt("cache", "yes"),               // 本地文件也开 demuxer 缓存：回退/重复定位不再读盘
                Opt("demuxer-max-bytes", "256MiB"),
                Opt("demuxer-max-back-bytes", "256MiB"),
                Opt("screenshot-format", "png")
            };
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

            MpvNative.mpv_request_log_messages(_h, MpvNative.Utf8("warn"));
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
            Duration = 0;
            EofReached = false;
            _dirtyForResume = false;
            EndStepping();
            CommandAsync("loadfile", path, "replace");
        }

        public void SetPause(bool pause)
        {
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
            _livePaused = pause;
            Paused = pause; // 立即反映到 UI，mpv 异步回报后再校正
            SetFlagAsync("pause", pause);
        }

        public void SetSpeed(double speed)
        {
            _userSpeed = speed;
            if (!_turboActive) SetDoubleAsync("speed", speed);
        }

        public void SetVolume(double volume01) { SetDoubleAsync("volume", Math.Round(volume01 * 100.0, 1)); }
        public void SetMute(bool mute) { SetFlagAsync("mute", mute); }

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
            return CommandAsync("seek", seconds.ToString("0.######", CultureInfo.InvariantCulture), exact ? "absolute+exact" : "absolute+keyframes");
        }

        public enum StepMode { Play, Seek, Turbo }

        /// <summary>
        /// 逐帧前进方式：单帧步进由 mpv 原生立即呈现下一帧（不改动 speed，杜绝音频时钟失步）；
        /// 多帧突发连滚（frames > 1）临时提速至 12x 快速跨帧，落定或恢复播放时立即还原用户倍速。
        /// </summary>
        public static StepMode ForwardStepMode = StepMode.Turbo;

        public ulong FrameStep(int frames)
        {
            string n = frames.ToString(CultureInfo.InvariantCulture);
            switch (ForwardStepMode)
            {
                case StepMode.Seek:
                    return CommandAsync("frame-step", n, "seek");
                case StepMode.Turbo:
                    if (frames > 1 && !_turboActive)
                    {
                        _turboActive = true;
                        _dirtyForResume = true;
                        SetDoubleAsync("speed", 12.0);
                    }
                    return CommandAsync("frame-step", n, "mute");
                default:
                    return CommandAsync("frame-step", n);
            }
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

        private void SetFlagAsync(string name, bool value)
        {
            if (_disposed || _h == IntPtr.Zero) return;
            int v = value ? 1 : 0;
            MpvNative.mpv_set_property_async(_h, 0, MpvNative.Utf8(name), MpvFormat.Flag, ref v);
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
                _livePaused = pFlag != 0;
            }
            double tp;
            if (MpvNative.mpv_get_property(_h, MpvNative.Utf8("time-pos"), MpvFormat.Double, out tp) >= 0)
            {
                Interlocked.Exchange(ref _liveTimePosBits, BitConverter.DoubleToInt64Bits(tp));
            }
        }

        // ================= 事件循环（后台线程） =================

        private void EventLoop()
        {
            while (!_disposed)
            {
                IntPtr evPtr = MpvNative.mpv_wait_event(_h, -1);
                if (evPtr == IntPtr.Zero) continue;
                var ev = (MpvEvent)Marshal.PtrToStructure(evPtr, typeof(MpvEvent));
                try
                {
                    switch (ev.EventId)
                    {
                        case MpvEventId.Shutdown:
                            return;
                        case MpvEventId.None:
                        case MpvEventId.SetPropertyReply:
                            break;
                        case MpvEventId.PropertyChange:
                            HandleProperty(ev);
                            break;
                        case MpvEventId.CommandReply:
                            {
                                ulong cid = ev.ReplyUserdata;
                                int errCode = ev.Error;
                                if (errCode < 0) Log.Warn("mpv 异步命令错误 #" + cid + ": " + MpvNative.ErrorString(errCode));
                                RefreshLiveStateFromWorker();
                                Post(() =>
                                {
                                    if (cid > LastAckedCmdId) LastAckedCmdId = cid;
                                    Paused = _livePaused;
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
                                Paused = _livePaused;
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
                        _livePaused = pausedNow;
                        Post(() => { Paused = pausedNow; Raise(PauseChanged); });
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
                    Post(() => { EofReached = has && l != 0; });
                    break;
            }
        }

        private void PostTimeCoalesced()
        {
            if (_disposed) return;
            if (Interlocked.CompareExchange(ref _timePostQueued, 1, 0) != 0) return;
            _ui.BeginInvoke(DispatcherPriority.Background, new Action(() =>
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
