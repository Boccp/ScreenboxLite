using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenboxLite.Core;
using ScreenboxLite.Mpv;

namespace ScreenboxLite.Ui
{
    /// <summary>
    /// ~ 键无损截图模式（v2.0.8 零泄漏、零 UI 阻塞架构）：
    ///  1) 抓帧全程运行在独立后台单线程（_grabWorker），UI 线程 0ms 瞬时响应，彻底杜绝同步 mpv_command_ret 与 VO 窗口互锁导致的“无响应”；
    ///  2) 采用双缓冲 RawFrameBuffer + 单一可复用 WriteableBitmap 原地更新纹理（WritePixels），滚轮换帧与 Tab 镜像实现零位图泄漏、零 LOH 大数组分配；
    ///  3) 准星取色直接 O(1) 读取内存字节数组并复用单一画刷，消除高频鼠标移动下的 WIC COM 拷贝与未冻结画刷风暴；
    ///  4) 裁剪与全帧保存直接提取独立紧凑像素块送入后台单队列写盘，绝不在内存中钉死原始全尺寸帧。
    /// </summary>
    internal sealed partial class MainWindow
    {
        private static readonly DoubleCollection BlueprintDash = CreateFrozenDash(5, 3);

        private bool _shotActive;
        private bool _hasFrozenFrame;
        private bool _videoMirrored;
        private readonly CropSelection _crop = new CropSelection();

        // 双缓冲原始帧像素 + 单一可复用 GPU 纹理表面
        private RawFrameBuffer _uiFrameBuf = new RawFrameBuffer();
        private RawFrameBuffer _workerFrameBuf = new RawFrameBuffer();
        private WriteableBitmap _frozenSurface;

        // 独立单飞后台抓帧工作线程（严格合并连续请求，绝不阻塞 UI 线程）
        private readonly object _grabSync = new object();
        private readonly AutoResetEvent _grabWake = new AutoResetEvent(false);
        private Thread _grabWorker;
        private volatile bool _grabDisposed;
        private int _grabReqId;
        private int _grabHandledId;
        private int _grabEpoch;
        private bool _grabWantMirror;
        private readonly Queue<Rect?> _pendingGrabSaveCrops = new Queue<Rect?>();
        private readonly List<Rect?> _deferredNavSaveCrops = new List<Rect?>();
        private DispatcherTimer _deferredSaveFallbackTimer;
        private volatile bool _grabWorkerBusy;

        private string _lastSavedPath;
        private Rect _lastBounds = Rect.Empty;

        // 放大镜脏检查缓存（消除静止或同像素微移时的重复文本格式化与画刷重设）
        private readonly SolidColorBrush _magnifierSwatchBrush = new SolidColorBrush(Colors.Black);
        private int _lastAimSx = -1;
        private int _lastAimSy = -1;
        private int _lastAimFw = -1;
        private int _lastAimFh = -1;
        private int _lastSwatchRgb = -1;

        internal bool IsShotFlipped { get { return _videoMirrored; } }
        internal bool IsVideoMirrored { get { return _videoMirrored; } }
        internal BitmapSource FrozenFrameForTest { get { return _hasFrozenFrame ? _frozenSurface : null; } }
        internal string TempSaveFolderOverride;

        internal bool HasPendingAsyncCaptures
        {
            get
            {
                if (_deferredNavSaveCrops.Count > 0) return true;
                lock (_grabSync)
                {
                    return _pendingGrabSaveCrops.Count > 0;
                }
            }
        }

        private static DoubleCollection CreateFrozenDash(double a, double b)
        {
            var dc = new DoubleCollection(new double[] { a, b });
            dc.Freeze();
            return dc;
        }

        private void EnsureGrabWorker()
        {
            if (_grabWorker != null || _grabDisposed) return;
            _grabWorker = new Thread(GrabWorkerLoop)
            {
                IsBackground = true,
                Name = "mpv-shot-grab"
            };
            _grabWorker.Start();
        }

        private void DisposeGrabWorker()
        {
            _grabDisposed = true;
            _grabWake.Set();
            if (_grabWorker != null)
            {
                _grabWorker.Join(1000);
                _grabWorker = null;
            }
            ReleaseFrozenBuffers();
        }

        internal void CancelPendingExitCapture()
        {
            _deferredNavSaveCrops.Clear();
            if (_deferredSaveFallbackTimer != null) _deferredSaveFallbackTimer.Stop();
            lock (_grabSync)
            {
                _pendingGrabSaveCrops.Clear();
            }
        }

        internal void FlushDeferredExitCapturesOnNavSettled()
        {
            if (_deferredNavSaveCrops.Count == 0) return;
            if (_deferredSaveFallbackTimer != null) _deferredSaveFallbackTimer.Stop();
            var list = new List<Rect?>(_deferredNavSaveCrops);
            _deferredNavSaveCrops.Clear();
            for (int i = 0; i < list.Count; i++)
            {
                EnqueueAsyncCropCapture(list[i]);
            }
        }

        internal void ReleaseFrozenBuffers()
        {
            _hasFrozenFrame = false;
            if (_frozenImage != null) _frozenImage.Source = null;
            if (_magnifierBrush != null) _magnifierBrush.ImageSource = null;
            _frozenSurface = null;
            lock (_grabSync)
            {
                _grabEpoch++;
                _grabHandledId = _grabReqId;
                _pendingGrabSaveCrops.Clear();
                if (_uiFrameBuf != null) _uiFrameBuf.Clear();
                if (_workerFrameBuf != null) _workerFrameBuf.Clear();
            }
        }

        private void HandleTilde()
        {
            if (_player.CurrentPath == null)
            {
                ShowToast("请先打开视频");
                return;
            }
            if (!_player.HasVideo)
            {
                ShowToast("视频加载中，请稍候");
                return;
            }
            if (!_shotActive)
            {
                EnterScreenshotMode();
                return;
            }

            // 模式内再按 ~：始终 0ms 立即退出截图模式（彻底杜绝因后台寻帧或抓帧未完导致界面卡死在截图模式无法交互）；
            // 若当前帧已就绪且无导航在途则当场裁剪落队，否则锁定当前选框并在后台帧落定瞬间自动完成抓帧裁剪。
            if (!_nav.Busy && _hasFrozenFrame && _uiFrameBuf.IsValid && !IsGrabPendingOrBusy())
            {
                SaveCurrentSelection();
                return;
            }

            Rect? norm = CaptureNormalizedSelectionAndPersist();
            ExitScreenshotMode();

            if (_nav.Busy)
            {
                _deferredNavSaveCrops.Add(norm);
                EnsureDeferredSaveFallbackTimer();
            }
            else
            {
                EnqueueAsyncCropCapture(norm);
            }
        }

        private void EnsureDeferredSaveFallbackTimer()
        {
            if (_deferredSaveFallbackTimer == null)
            {
                _deferredSaveFallbackTimer = new DispatcherTimer(DispatcherPriority.Normal)
                {
                    Interval = TimeSpan.FromMilliseconds(650)
                };
                _deferredSaveFallbackTimer.Tick += (s, e) =>
                {
                    _deferredSaveFallbackTimer.Stop();
                    FlushDeferredExitCapturesOnNavSettled();
                };
            }
            _deferredSaveFallbackTimer.Stop();
            _deferredSaveFallbackTimer.Start();
        }

        private Rect? CaptureNormalizedSelectionAndPersist()
        {
            Rect? norm = _crop.Normalized(VideoRect());
            if (norm.HasValue && !SameNormalizedRect(_settings.LastCrop, norm.Value))
            {
                _settings.LastCrop = norm.Value;
                _settings.Save();
            }
            return norm;
        }

        private bool IsGrabPendingOrBusy()
        {
            lock (_grabSync)
            {
                return _grabWorkerBusy || _grabReqId != _grabHandledId;
            }
        }

        private void EnterScreenshotMode()
        {
            if (!_player.Paused) _player.SetPause(true);

            _shotActive = true;
            _hasFrozenFrame = false;
            _lastAimSx = -1;
            _lastAimSy = -1;
            _crop.Reset();
            CloseHistoryPopup();
            HideHoverPopup();

            _overlayRoot.Visibility = Visibility.Visible;
            _topScreenshotBar.Visibility = Visibility.Visible;
            _bottomBar.IsHitTestVisible = false;
            _bottomBar.Opacity = 0.52;
            UpdateShotFlipUi();
            // 首帧抓取完成前（约 3~10ms）暂不隐藏原生暂停画面，彻底消除进模式瞬间的黑闪与 UI 卡顿
            UpdateVideoVisibility();
            _lastBounds = VideoRect();
            RenderSelection();
            FocusMain();
            UpdateShotShield();
            StartOutsideMouseTracking();
            UpdateAim(Mouse.GetPosition(_overlayRoot));

            RequestAsyncGrab();
        }

        private void ExitScreenshotMode()
        {
            StopOutsideMouseTracking();
            if (_overlayRoot.IsMouseCaptured) _overlayRoot.ReleaseMouseCapture();
            _shotActive = false;
            _hasFrozenFrame = false;
            lock (_grabSync)
            {
                // 若无待落盘的异步裁剪请求，取消尚未完成的普通预览抓帧请求
                if (_pendingGrabSaveCrops.Count == 0) _grabHandledId = _grabReqId;
            }
            HideShotShield();
            _crop.Reset();
            HideSelectionVisuals();
            _overlayRoot.Visibility = Visibility.Collapsed;
            _topScreenshotBar.Visibility = Visibility.Collapsed;
            _bottomBar.IsHitTestVisible = true;
            _bottomBar.Opacity = 1.0;
            UpdateShotFlipUi();
            _frozenImage.Visibility = Visibility.Collapsed;
            UpdateVideoVisibility();
            FocusMain();
        }

        /// <summary>请求后台单飞线程抓取最新视频帧用于截图模式冻结预览（多次连发自动合并为最新一次）。</summary>
        private void RequestAsyncGrab()
        {
            if (_grabDisposed || _player == null) return;
            EnsureGrabWorker();
            lock (_grabSync)
            {
                _grabReqId++;
                _grabWantMirror = _videoMirrored;
            }
            _grabWake.Set();
        }

        /// <summary>将指定归一化选框（null 为全帧）排入后台单飞抓帧保存队列，抓帧完成立即自动裁剪落盘。</summary>
        private void EnqueueAsyncCropCapture(Rect? normalizedCrop)
        {
            if (_grabDisposed || _player == null) return;
            EnsureGrabWorker();
            lock (_grabSync)
            {
                _pendingGrabSaveCrops.Enqueue(normalizedCrop);
                _grabReqId++;
                _grabWantMirror = _videoMirrored;
            }
            _grabWake.Set();
        }

        private void GrabWorkerLoop()
        {
            while (!_grabDisposed)
            {
                _grabWake.WaitOne(250);
                if (_grabDisposed) break;

                int reqId;
                int epoch;
                bool wantMirror;
                List<Rect?> saveCrops = null;
                RawFrameBuffer targetBuf;
                lock (_grabSync)
                {
                    if (_grabReqId == _grabHandledId && _pendingGrabSaveCrops.Count == 0)
                        continue;
                    reqId = _grabReqId;
                    _grabHandledId = reqId;
                    epoch = _grabEpoch;
                    wantMirror = _grabWantMirror;
                    if (_pendingGrabSaveCrops.Count > 0)
                    {
                        saveCrops = new List<Rect?>(_pendingGrabSaveCrops.Count);
                        while (_pendingGrabSaveCrops.Count > 0)
                            saveCrops.Add(_pendingGrabSaveCrops.Dequeue());
                    }
                    _grabWorkerBusy = true;
                    targetBuf = _workerFrameBuf;
                }

                var sw = Stopwatch.StartNew();
                bool ok = false;
                try
                {
                    if (_player != null && !_grabDisposed)
                    {
                        ok = _player.GrabFrameInto(targetBuf, wantMirror);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(ex, "后台抓帧异常");
                }
                double elapsedMs = sw.Elapsed.TotalMilliseconds;

                if (_grabDisposed) break;

                Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    bool hasNewer;
                    bool staleEpoch;
                    RawFrameBuffer readyBuf = null;
                    lock (_grabSync)
                    {
                        _grabWorkerBusy = false;
                        staleEpoch = (epoch != _grabEpoch);
                        hasNewer = (_grabReqId != reqId) || (_pendingGrabSaveCrops.Count > 0);
                        if (!staleEpoch && ok && targetBuf.IsValid)
                        {
                            // O(1) 交换前后缓冲区指针，全程零大数组重分配
                            readyBuf = _workerFrameBuf;
                            _workerFrameBuf = _uiFrameBuf;
                            _uiFrameBuf = readyBuf;
                        }
                    }
                    if (hasNewer) _grabWake.Set();
                    if (staleEpoch) return;

                    Perf.Record("shot.grab.async", elapsedMs);
                    OnGrabCompletedOnUi(ok && readyBuf != null, saveCrops, hasNewer);
                }));
            }
        }

        private void OnGrabCompletedOnUi(bool ok, List<Rect?> saveCrops, bool hasNewer)
        {
            if (saveCrops != null && saveCrops.Count > 0)
            {
                // 若本次实时抓帧因损坏包暂未拿到新帧，但 _uiFrameBuf 已有同文件最近有效冻结帧，仍优先完成保存，绝不吞掉用户截图
                if (!_uiFrameBuf.IsValid)
                {
                    ShowToast("截取画面失败");
                }
                else
                {
                    if (_uiFrameBuf.IsMirrored != _videoMirrored)
                        _uiFrameBuf.FlipHorizontalInPlace();
                    for (int i = 0; i < saveCrops.Count; i++)
                    {
                        int cw, ch, cStride;
                        byte[] cropped = ScreenshotWriter.ExtractCroppedBgr32(
                            _uiFrameBuf.Pixels, _uiFrameBuf.Width, _uiFrameBuf.Height, _uiFrameBuf.Stride, saveCrops[i],
                            out cw, out ch, out cStride);
                        SaveCroppedBytes(cropped, cw, ch, cStride);
                    }
                }
            }

            if (!_shotActive) return;

            if (!ok || !_uiFrameBuf.IsValid)
            {
                if (!hasNewer && !_hasFrozenFrame)
                {
                    ExitScreenshotMode();
                    ShowToast("截取画面失败，请稍后重试");
                }
                return;
            }

            // 若抓帧在途期间用户刚按过 Tab 切换镜像，原位翻转对齐最新方向
            if (_uiFrameBuf.IsMirrored != _videoMirrored)
            {
                _uiFrameBuf.FlipHorizontalInPlace();
            }

            Rect before = VideoRect();
            UploadUiBufferToFrozenSurface();
            _hasFrozenFrame = true;
            _frozenImage.Visibility = Visibility.Visible;
            UpdateVideoVisibility(); // 冻结帧已就绪，无缝隐藏原生视频窗口

            Rect after = VideoRect();
            if (_lastBounds.IsEmpty) _lastBounds = after;
            else if (before != after) _crop.Rescale(before, after);
            _lastBounds = after;

            RenderSelection();
            _lastAimSx = -1; // 新帧像素已更新，强制刷新放大镜光标点色值
            UpdateAim(Mouse.GetPosition(_overlayRoot));
        }

        private void UploadUiBufferToFrozenSurface()
        {
            if (!_uiFrameBuf.IsValid) return;
            int w = _uiFrameBuf.Width;
            int h = _uiFrameBuf.Height;
            if (_frozenSurface == null || _frozenSurface.PixelWidth != w || _frozenSurface.PixelHeight != h)
            {
                _frozenSurface = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            }
            _frozenSurface.WritePixels(new Int32Rect(0, 0, w, h), _uiFrameBuf.Pixels, _uiFrameBuf.Stride, 0);
            if (!ReferenceEquals(_frozenImage.Source, _frozenSurface))
                _frozenImage.Source = _frozenSurface;
            if (!ReferenceEquals(_magnifierBrush.ImageSource, _frozenSurface))
                _magnifierBrush.ImageSource = _frozenSurface;
        }

        /// <summary>切换视频文件时重置水平翻转状态（保存截图与退出截图模式不重置）。</summary>
        private void ResetMirrorOnFileChange()
        {
            if (!_videoMirrored && (_player == null || !_player.IsHorizontalMirrored)) return;
            _videoMirrored = false;
            if (_player != null) _player.SetHorizontalMirror(false);
            UpdateShotFlipUi();
        }

        /// <summary>全局 Tab 水平镜像切换：无论处于普通播放/暂停态还是 ~截图模式均可即时启用，且截图后保持不复原。</summary>
        internal void ToggleHorizontalMirror()
        {
            if (_player == null || _player.CurrentPath == null || !_player.HasVideo)
            {
                ShowToast("请先打开视频");
                return;
            }
            _videoMirrored = !_videoMirrored;
            _player.SetHorizontalMirror(_videoMirrored);
            lock (_grabSync)
            {
                _grabWantMirror = _videoMirrored;
            }
            UpdateShotFlipUi();

            if (_shotActive && _hasFrozenFrame && _uiFrameBuf.IsValid)
            {
                if (_uiFrameBuf.IsMirrored != _videoMirrored)
                {
                    _uiFrameBuf.FlipHorizontalInPlace();
                    UploadUiBufferToFrozenSurface();
                }
                _crop.MirrorHorizontal(VideoRect());
                RenderSelection();
                _lastAimSx = -1;
                UpdateAim(Mouse.GetPosition(_overlayRoot));
            }
            ShowToast(_videoMirrored ? "已开启水平镜像" : "已关闭水平镜像");
        }

        private void UpdateShotFlipUi()
        {
            bool compact = (ActualWidth > 0 ? ActualWidth : Width) < 930;
            if (_shotFlipBtn != null)
            {
                _shotFlipBtn.Background = _videoMirrored ? Theme.FlipActiveBg : Theme.ButtonBg;
                _shotFlipBtn.BorderBrush = _videoMirrored ? Theme.FlipActiveBorder : Theme.ButtonBorder;
                _shotFlipBtn.Foreground = _videoMirrored ? Theme.FlipActiveText : Theme.TextMain;
                if (_shotFlipIcon != null) _shotFlipIcon.Fill = _videoMirrored ? Theme.FlipActiveText : Theme.TextMain;
                if (_shotFlipText != null) _shotFlipText.Text = _videoMirrored ? "已镜像 (Tab)" : "镜像 (Tab)";
            }
            if (_normalFlipBtn != null)
            {
                _normalFlipBtn.Background = _videoMirrored ? Theme.FlipActiveBg : Theme.ButtonBg;
                _normalFlipBtn.BorderBrush = _videoMirrored ? Theme.FlipActiveBorder : Theme.ButtonBorder;
                _normalFlipBtn.Foreground = _videoMirrored ? Theme.FlipActiveText : Theme.TextMain;
                if (_normalFlipIcon != null) _normalFlipIcon.Fill = _videoMirrored ? Theme.FlipActiveText : Theme.TextDim;
                if (_normalFlipText != null)
                    _normalFlipText.Text = compact ? (_videoMirrored ? "已镜像" : "镜像") : (_videoMirrored ? "已镜像 (Tab)" : "镜像 (Tab)");
            }
        }

        /// <summary>模式内帧落定后，通知后台单飞抓帧线程刷新当前冻结帧。</summary>
        private void RefreshFrozenFrameAsync()
        {
            if (!_shotActive) return;
            RequestAsyncGrab();
        }

        private static bool SameNormalizedRect(Rect? a, Rect b)
        {
            if (!a.HasValue) return false;
            Rect r = a.Value;
            return Math.Abs(r.X - b.X) < 1e-6 &&
                   Math.Abs(r.Y - b.Y) < 1e-6 &&
                   Math.Abs(r.Width - b.Width) < 1e-6 &&
                   Math.Abs(r.Height - b.Height) < 1e-6;
        }

        private void SaveCurrentSelection()
        {
            if (!_hasFrozenFrame || !_uiFrameBuf.IsValid) return;
            Rect? norm = CaptureNormalizedSelectionAndPersist();

            int cw, ch, cStride;
            byte[] croppedBytes = ScreenshotWriter.ExtractCroppedBgr32(
                _uiFrameBuf.Pixels, _uiFrameBuf.Width, _uiFrameBuf.Height, _uiFrameBuf.Stride, norm,
                out cw, out ch, out cStride);

            ExitScreenshotMode();
            SaveCroppedBytes(croppedBytes, cw, ch, cStride);
        }

        /// <summary>“跳转并全屏截图”：异步抓帧并直接保存整帧（自动遵循当前水平镜像状态），绝不阻塞 UI 线程。</summary>
        private void CaptureFullFrameNow()
        {
            EnqueueAsyncCropCapture(null);
        }

        private void SaveCroppedBytes(byte[] pixels, int width, int height, int stride)
        {
            if (pixels == null || width <= 0 || height <= 0) return;
            try
            {
                string folder = !string.IsNullOrEmpty(TempSaveFolderOverride) ? TempSaveFolderOverride : _settings.SaveFolderPath;
                ShotHistoryItem item = CreateAndSaveHistoryItemFromBgr32(pixels, width, height, stride, folder);
                _lastSavedPath = item.FilePath;
                ShowToast("已保存 " + item.FileName);
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "截图保存失败");
                ShowToast("保存失败：" + ex.Message);
            }
        }

        // ======================= 选框交互 =======================

        /// <summary>冻结帧在舞台中的实际显示区域（等比居中）。</summary>
        private Rect VideoRect()
        {
            double cw = _stage.ActualWidth, ch = _stage.ActualHeight;
            int fw = (_hasFrozenFrame && _uiFrameBuf.IsValid) ? _uiFrameBuf.Width : _player.VideoWidth;
            int fh = (_hasFrozenFrame && _uiFrameBuf.IsValid) ? _uiFrameBuf.Height : _player.VideoHeight;
            if (cw <= 0 || ch <= 0 || fw <= 0 || fh <= 0) return new Rect(0, 0, Math.Max(1, cw), Math.Max(1, ch));
            double s = Math.Min(cw / fw, ch / fh);
            double w = fw * s, h = fh * s;
            return new Rect((cw - w) / 2, (ch - h) / 2, w, h);
        }

        private void ShotMouseDown(Point overlayPos)
        {
            string msg = _crop.MouseDown(overlayPos, VideoRect());
            if (_crop.WantsCapture) _overlayRoot.CaptureMouse();
            else if (_overlayRoot.IsMouseCaptured) _overlayRoot.ReleaseMouseCapture();
            if (msg != null) ShowToast(msg);
            RenderSelection();
            UpdateAim(overlayPos);
        }

        private void ShotMouseMove(Point overlayPos, bool leftPressed)
        {
            UpdateAim(overlayPos);
            Rect b = VideoRect();
            _crop.MouseMove(overlayPos, leftPressed, b);
            if (_crop.Mode != CropMode.None) RenderSelection();
            else UpdateOverlayCursor(_crop.HitTest(CropSelection.ClampPoint(overlayPos, b)));
        }

        private void ShotMouseUp(Point overlayPos)
        {
            string msg = _crop.MouseUp(overlayPos, VideoRect());
            if (!_crop.WantsCapture && _overlayRoot.IsMouseCaptured) _overlayRoot.ReleaseMouseCapture();
            if (msg != null) ShowToast(msg);
            RenderSelection();
        }

        private void ShotBack()
        {
            if (_overlayRoot.IsMouseCaptured) _overlayRoot.ReleaseMouseCapture();
            switch (_crop.Back())
            {
                case CropBackResult.RevertedAdjust:
                    ShowToast("已撤销选框调整");
                    break;
                case CropBackResult.Cleared:
                    break;
                default:
                    ExitScreenshotMode();
                    return;
            }
            _overlayRoot.Cursor = Cursors.None;
            RenderSelection();
        }

        private void RestoreLastCrop()
        {
            if (!_shotActive) return;
            if (!_settings.LastCrop.HasValue)
            {
                ShowToast("暂无上次选框记录");
                return;
            }
            if (_crop.Restore(_settings.LastCrop.Value, VideoRect()))
            {
                RenderSelection();
            }
        }

        private void HideSelectionVisuals()
        {
            _selectionShape.Visibility = Visibility.Collapsed;
            _sizeTag.Visibility = Visibility.Collapsed;
            foreach (var h in _handles) h.Visibility = Visibility.Collapsed;
        }

        private void RenderSelection()
        {
            if (!_shotActive || !_crop.HasBox)
            {
                HideSelectionVisuals();
                return;
            }
            Rect b = VideoRect();
            Rect r = CropSelection.ClampRect(_crop.Current, b);
            bool bp = _crop.IsBlueprint;

            Canvas.SetLeft(_selectionShape, r.Left);
            Canvas.SetTop(_selectionShape, r.Top);
            _selectionShape.Width = r.Width;
            _selectionShape.Height = r.Height;
            _selectionShape.Stroke = bp ? Theme.Blueprint : Theme.Accent;
            _selectionShape.Fill = bp ? Theme.BlueprintFill : Theme.SelectionFill;
            _selectionShape.StrokeDashArray = bp ? BlueprintDash : null;
            _selectionShape.Visibility = Visibility.Visible;

            int fw = (_hasFrozenFrame && _uiFrameBuf.IsValid) ? _uiFrameBuf.Width : _player.VideoWidth;
            int fh = (_hasFrozenFrame && _uiFrameBuf.IsValid) ? _uiFrameBuf.Height : _player.VideoHeight;
            int pw = b.Width > 0 ? (int)Math.Round(r.Width / b.Width * fw) : 0;
            int ph = b.Height > 0 ? (int)Math.Round(r.Height / b.Height * fh) : 0;
            _sizeText.Text = bp ? string.Format("蓝图: {0} × {1} px (再点左键落地)", pw, ph) : string.Format("{0} × {1} px (按 ~ 确认裁剪)", pw, ph);
            Canvas.SetLeft(_sizeTag, Clamp(r.Left, b.Left, Math.Max(b.Left, b.Right - 190)));
            Canvas.SetTop(_sizeTag, r.Top >= 28 ? r.Top - 26 : Math.Min(b.Bottom - 24, r.Bottom + 4));
            _sizeTag.Visibility = Visibility.Visible;

            bool handles = _crop.ShowHandles;
            double cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
            double hx0 = r.Left - 4, hxc = cx - 4, hx1 = r.Right - 4;
            double hy0 = r.Top - 4, hyc = cy - 4, hy1 = r.Bottom - 4;

            SetHandle(0, hx0, hy0, handles);
            SetHandle(1, hxc, hy0, handles);
            SetHandle(2, hx1, hy0, handles);
            SetHandle(3, hx1, hyc, handles);
            SetHandle(4, hx1, hy1, handles);
            SetHandle(5, hxc, hy1, handles);
            SetHandle(6, hx0, hy1, handles);
            SetHandle(7, hx0, hyc, handles);
        }

        private void SetHandle(int idx, double left, double top, bool visible)
        {
            var h = _handles[idx];
            h.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible)
            {
                Canvas.SetLeft(h, left);
                Canvas.SetTop(h, top);
            }
        }

        private void UpdateOverlayCursor(CropHitZone z)
        {
            Cursor c = Cursors.None;
            if (z == (CropHitZone.Left | CropHitZone.Top) || z == (CropHitZone.Right | CropHitZone.Bottom)) c = Cursors.SizeNWSE;
            else if (z == (CropHitZone.Right | CropHitZone.Top) || z == (CropHitZone.Left | CropHitZone.Bottom)) c = Cursors.SizeNESW;
            else if ((z & (CropHitZone.Left | CropHitZone.Right)) != 0) c = Cursors.SizeWE;
            else if ((z & (CropHitZone.Top | CropHitZone.Bottom)) != 0) c = Cursors.SizeNS;
            else if (z == CropHitZone.Inside) c = Cursors.SizeAll;
            if (_overlayRoot.Cursor != c) _overlayRoot.Cursor = c;
        }

        /// <summary>准星、十字线与像素放大镜（O(1) 内存数组直读色值，零 WIC 拷贝、零画刷重分配）。</summary>
        private void UpdateAim(Point pos)
        {
            double ow = _overlayRoot.ActualWidth, oh = _overlayRoot.ActualHeight;
            if (!_shotActive || ow <= 0 || oh <= 0) return;
            Rect b = VideoRect();
            if (b.Width <= 0 || b.Height <= 0) return;
            double x = Clamp(pos.X, b.Left, b.Right), y = Clamp(pos.Y, b.Top, b.Bottom);

            _aimH.X1 = b.Left; _aimH.X2 = b.Right; _aimH.Y1 = y; _aimH.Y2 = y;
            _aimV.X1 = x; _aimV.X2 = x; _aimV.Y1 = b.Top; _aimV.Y2 = b.Bottom;
            Canvas.SetLeft(_reticle, x - 13);
            Canvas.SetTop(_reticle, y - 13);

            const double lw = 158, lh = 198, off = 20;
            Canvas.SetLeft(_magnifier, x + off + lw > ow ? Math.Max(4, x - off - lw) : x + off);
            Canvas.SetTop(_magnifier, y + off + lh > oh ? Math.Max(4, y - off - lh) : y + off);

            if (!_hasFrozenFrame || !_uiFrameBuf.IsValid)
            {
                _magnifier.Visibility = Visibility.Hidden;
                return;
            }
            if (_magnifier.Visibility != Visibility.Visible)
                _magnifier.Visibility = Visibility.Visible;

            int fw = _uiFrameBuf.Width, fh = _uiFrameBuf.Height;
            int sx = (int)Clamp(Math.Floor((x - b.X) / b.Width * fw), 0, fw - 1);
            int sy = (int)Clamp(Math.Floor((y - b.Y) / b.Height * fh), 0, fh - 1);
            if (sx == _lastAimSx && sy == _lastAimSy && fw == _lastAimFw && fh == _lastAimFh)
                return;

            _lastAimSx = sx;
            _lastAimSy = sy;
            _lastAimFw = fw;
            _lastAimFh = fh;

            // 放大 5 倍：取以光标像素为中心的 28×28 像素区域（冻结帧 96dpi，DIP = 像素）
            _magnifierBrush.Viewbox = new Rect(sx + 0.5 - 14, sy + 0.5 - 14, 28, 28);
            _magnifierCoord.Text = string.Format("X: {0}, Y: {1}  ({2}×{3})", sx, sy, fw, fh);

            int pOff = sy * _uiFrameBuf.Stride + sx * 4;
            if (pOff >= 0 && pOff + 2 < _uiFrameBuf.Pixels.Length)
            {
                byte blue = _uiFrameBuf.Pixels[pOff];
                byte green = _uiFrameBuf.Pixels[pOff + 1];
                byte red = _uiFrameBuf.Pixels[pOff + 2];
                int rgb = (red << 16) | (green << 8) | blue;
                if (rgb != _lastSwatchRgb)
                {
                    _lastSwatchRgb = rgb;
                    _magnifierSwatchBrush.Color = Color.FromRgb(red, green, blue);
                    _magnifierColor.Text = string.Format("#{0:X2}{1:X2}{2:X2}", red, green, blue);
                }
            }
        }

        private void OnStageSizeChanged()
        {
            if (!_shotActive) return;
            Rect now = VideoRect();
            if (!_lastBounds.IsEmpty && now != _lastBounds) _crop.Rescale(_lastBounds, now);
            _lastBounds = now;
            RenderSelection();
        }
    }
}
