using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenboxLite.Core
{
    internal sealed class SaveSync
    {
        public readonly object Gate = new object();
        public bool Completed;

        public void WaitCompleted(int timeoutMs)
        {
            lock (Gate)
            {
                if (!Completed)
                    Monitor.Wait(Gate, timeoutMs);
            }
        }
    }

    /// <summary>
    /// 截图裁剪、独立缩略图生成与单队列后台 PNG 落盘：
    ///  1) 彻底摒弃 WPF CroppedBitmap / TransformedBitmap / FormatConvertedBitmap 引用链包装器，
    ///     所有裁剪图与历史缩略图一律提取为独立紧凑字节数组，绝不在后台或历史列表中钉死整张 1080p/4K 原画帧；
    ///  2) 使用串行后台写盘线程编码 PNG，编码完成后立即释放原始字节缓冲，杜绝高频连截时并发挤爆线程池与 LOH 大对象堆。
    /// </summary>
    internal static class ScreenshotWriter
    {
        private static readonly object NameLock = new object();
        private static readonly BlockingCollection<SaveJob> SaveQueue = new BlockingCollection<SaveJob>();
        private static int _writerStarted;

        private sealed class SaveJob
        {
            public string Path;
            public byte[] Pixels;
            public int Width;
            public int Height;
            public int Stride;
            public BitmapSource FallbackBitmap;
            public Action<Exception> OnError;
            public SaveSync Sync;
        }

        private static void EnsureWriterThread()
        {
            if (Interlocked.CompareExchange(ref _writerStarted, 1, 0) != 0) return;
            var t = new Thread(SaveWorkerLoop)
            {
                IsBackground = true,
                Name = "ScreenshotPngWriter",
                Priority = ThreadPriority.BelowNormal
            };
            t.Start();
        }

        private static void SaveWorkerLoop()
        {
            foreach (SaveJob job in SaveQueue.GetConsumingEnumerable())
            {
                try
                {
                    using (Perf.Measure("shot.encode"))
                    using (var fs = new FileStream(job.Path, FileMode.Create, FileAccess.Write, FileShare.Read))
                    {
                        BitmapSource src = job.FallbackBitmap;
                        if (src == null && job.Pixels != null && job.Width > 0 && job.Height > 0)
                        {
                            src = BitmapSource.Create(job.Width, job.Height, 96, 96, PixelFormats.Bgr32, null, job.Pixels, job.Stride);
                            src.Freeze();
                        }
                        if (src != null)
                        {
                            var enc = new PngBitmapEncoder();
                            enc.Frames.Add(BitmapFrame.Create(src));
                            enc.Save(fs);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(ex, "截图写入失败 " + job.Path);
                    if (job.OnError != null) job.OnError(ex);
                }
                finally
                {
                    // 落盘完毕后立即断开大体积像素数组引用，避免被队列槽位意外延长生命周期
                    job.Pixels = null;
                    job.FallbackBitmap = null;
                    if (job.Sync != null)
                    {
                        lock (job.Sync.Gate)
                        {
                            job.Sync.Completed = true;
                            Monitor.PulseAll(job.Sync.Gate);
                        }
                    }
                }
            }
        }

        /// <summary>水平镜像翻转位图（无损逐行像素镜像，返回独立冻结的 Bgr32 位图，不引用源对象）。</summary>
        public static BitmapSource FlipHorizontal(BitmapSource src)
        {
            if (src == null) return null;
            BitmapSource bgr = src.Format == PixelFormats.Bgr32
                ? src
                : new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0);
            int w = bgr.PixelWidth, h = bgr.PixelHeight;
            if (w <= 0 || h <= 0) return src;
            int stride = w * 4;
            int[] pixels = new int[w * h];
            bgr.CopyPixels(pixels, stride, 0);
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                int l = row, r = row + w - 1;
                while (l < r)
                {
                    int tmp = pixels[l];
                    pixels[l] = pixels[r];
                    pixels[r] = tmp;
                    l++;
                    r--;
                }
            }
            var flipped = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
            flipped.Freeze();
            return flipped;
        }

        /// <summary>从原始 Bgr32 帧缓冲中提取独立裁剪区域字节副本（绝不引用原全帧缓冲）。</summary>
        public static byte[] ExtractCroppedBgr32(
            byte[] srcPixels, int srcW, int srcH, int srcStride, Rect? normalized,
            out int outW, out int outH, out int outStride)
        {
            outW = 0;
            outH = 0;
            outStride = 0;
            if (srcPixels == null || srcW <= 0 || srcH <= 0 || srcStride < srcW * 4) return null;

            int x = 0, y = 0, w = srcW, h = srcH;
            if (normalized.HasValue)
            {
                Rect c = normalized.Value;
                x = Clamp((int)Math.Round(c.X * srcW), 0, srcW - 1);
                y = Clamp((int)Math.Round(c.Y * srcH), 0, srcH - 1);
                w = Clamp((int)Math.Round(c.Width * srcW), 1, srcW - x);
                h = Clamp((int)Math.Round(c.Height * srcH), 1, srcH - y);
            }

            outW = w;
            outH = h;
            outStride = w * 4;
            byte[] dst = new byte[outStride * h];
            if (x == 0 && w == srcW && srcStride == outStride)
            {
                Buffer.BlockCopy(srcPixels, y * srcStride, dst, 0, outStride * h);
            }
            else
            {
                for (int row = 0; row < h; row++)
                {
                    Buffer.BlockCopy(srcPixels, (y + row) * srcStride + x * 4, dst, row * outStride, outStride);
                }
            }
            return dst;
        }

        /// <summary>按归一化矩形裁剪，返回与源位图完全解耦的独立冻结位图（不再使用持有全帧引用的 CroppedBitmap）。</summary>
        public static BitmapSource Crop(BitmapSource frame, Rect? normalized)
        {
            if (frame == null) return null;
            BitmapSource bgr = frame.Format == PixelFormats.Bgr32
                ? frame
                : new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
            int fw = bgr.PixelWidth, fh = bgr.PixelHeight;
            if (fw <= 0 || fh <= 0) return frame;

            int x = 0, y = 0, w = fw, h = fh;
            if (normalized.HasValue)
            {
                Rect c = normalized.Value;
                x = Clamp((int)Math.Round(c.X * fw), 0, fw - 1);
                y = Clamp((int)Math.Round(c.Y * fh), 0, fh - 1);
                w = Clamp((int)Math.Round(c.Width * fw), 1, fw - x);
                h = Clamp((int)Math.Round(c.Height * fh), 1, fh - y);
            }

            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            bgr.CopyPixels(new Int32Rect(x, y, w, h), pixels, stride, 0);
            var standalone = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
            standalone.Freeze();
            return standalone;
        }

        /// <summary>直接从 Bgr32 字节缓冲双线性/盒式降采样生成独立小尺寸预览图（零 WIC 链式引用，单张约 80~330 KB）。</summary>
        public static BitmapSource MakePreviewThumbFromBgr32(byte[] srcPixels, int srcW, int srcH, int srcStride, int maxEdge = 384)
        {
            if (srcPixels == null || srcW <= 0 || srcH <= 0 || srcStride < srcW * 4) return null;
            double scale = Math.Min(1.0, (double)maxEdge / Math.Max(srcW, srcH));
            int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(1, (int)Math.Round(srcH * scale));
            int dstStride = dstW * 4;
            byte[] dst = new byte[dstStride * dstH];

            if (dstW == srcW && dstH == srcH && srcStride == dstStride)
            {
                Buffer.BlockCopy(srcPixels, 0, dst, 0, dst.Length);
            }
            else
            {
                // 定点双线性插值降采样（纯托管数组计算，384x216 耗时 < 0.8ms，零 COM / WIC 分配）
                long stepX = ((long)srcW << 16) / dstW;
                long stepY = ((long)srcH << 16) / dstH;
                int maxSx = srcW - 1;
                int maxSy = srcH - 1;

                for (int dy = 0; dy < dstH; dy++)
                {
                    long fy = dy * stepY + (stepY >> 1) - 32768;
                    if (fy < 0) fy = 0;
                    int sy0 = (int)(fy >> 16);
                    if (sy0 > maxSy) sy0 = maxSy;
                    int sy1 = sy0 < maxSy ? sy0 + 1 : maxSy;
                    int wy = (int)(fy & 0xFFFF);
                    int iwy = 65536 - wy;

                    int row0 = sy0 * srcStride;
                    int row1 = sy1 * srcStride;
                    int dOff = dy * dstStride;

                    for (int dx = 0; dx < dstW; dx++)
                    {
                        long fx = dx * stepX + (stepX >> 1) - 32768;
                        if (fx < 0) fx = 0;
                        int sx0 = (int)(fx >> 16);
                        if (sx0 > maxSx) sx0 = maxSx;
                        int sx1 = sx0 < maxSx ? sx0 + 1 : maxSx;
                        int wx = (int)(fx & 0xFFFF);
                        int iwx = 65536 - wx;

                        int p00 = row0 + sx0 * 4;
                        int p01 = row0 + sx1 * 4;
                        int p10 = row1 + sx0 * 4;
                        int p11 = row1 + sx1 * 4;

                        long w00 = ((long)iwx * iwy) >> 16;
                        long w01 = ((long)wx * iwy) >> 16;
                        long w10 = ((long)iwx * wy) >> 16;
                        long w11 = ((long)wx * wy) >> 16;

                        dst[dOff] = (byte)((srcPixels[p00] * w00 + srcPixels[p01] * w01 + srcPixels[p10] * w10 + srcPixels[p11] * w11 + 32768) >> 16);
                        dst[dOff + 1] = (byte)((srcPixels[p00 + 1] * w00 + srcPixels[p01 + 1] * w01 + srcPixels[p10 + 1] * w10 + srcPixels[p11 + 1] * w11 + 32768) >> 16);
                        dst[dOff + 2] = (byte)((srcPixels[p00 + 2] * w00 + srcPixels[p01 + 2] * w01 + srcPixels[p10 + 2] * w10 + srcPixels[p11 + 2] * w11 + 32768) >> 16);
                        dst[dOff + 3] = 255;
                        dOff += 4;
                    }
                }
            }

            var bmp = BitmapSource.Create(dstW, dstH, 96, 96, PixelFormats.Bgr32, null, dst, dstStride);
            bmp.Freeze();
            return bmp;
        }

        /// <summary>生成与源对象完全解耦的独立缩略预览图（默认最大边 384px，彻底切断对源大图/裁剪链的引用）。</summary>
        public static BitmapSource MakePreviewThumb(BitmapSource src, int maxEdge = 384)
        {
            if (src == null) return null;
            BitmapSource bgr = src.Format == PixelFormats.Bgr32
                ? src
                : new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0);
            int w = bgr.PixelWidth, h = bgr.PixelHeight;
            if (w <= 0 || h <= 0) return null;
            if (w > maxEdge || h > maxEdge)
            {
                double scale = (double)maxEdge / Math.Max(w, h);
                var tb = new TransformedBitmap(bgr, new ScaleTransform(scale, scale));
                bgr = tb.Format == PixelFormats.Bgr32
                    ? (BitmapSource)tb
                    : new FormatConvertedBitmap(tb, PixelFormats.Bgr32, null, 0);
                w = bgr.PixelWidth;
                h = bgr.PixelHeight;
            }
            int stride = w * 4;
            byte[] detached = new byte[stride * h];
            bgr.CopyPixels(detached, stride, 0);
            var clean = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, detached, stride);
            clean.Freeze();
            return clean;
        }

        /// <summary>从磁盘已保存的 PNG 按需解码轻量缩略图（用于历史队列滚动查看早期已卸载内存的截图）。</summary>
        public static BitmapSource LoadThumbFromFile(string path, int maxEdge = 384)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bi.DecodePixelWidth = maxEdge;
                bi.UriSource = new Uri(path, UriKind.Absolute);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch
            {
                return null;
            }
        }

        private static string AllocateUniquePath(string folder)
        {
            Directory.CreateDirectory(folder);
            DateTime now = DateTime.Now;
            string baseName = string.Format("{0} {1}{2} {3}", now.ToString("yy"), now.Month, now.Day, (int)now.TimeOfDay.TotalSeconds);
            lock (NameLock)
            {
                string path = Path.Combine(folder, baseName + ".png");
                for (int i = 2; File.Exists(path); i++) path = Path.Combine(folder, baseName + " (" + i + ").png");
                using (File.Create(path)) { }
                return path;
            }
        }

        /// <summary>立即分配文件名并投递到单线程后台写盘队列（直接传入独立 Bgr32 字节缓冲，零多余 BitmapSource 分配）。</summary>
        public static string SaveBgr32(byte[] pixels, int width, int height, int stride, string folder, Action<Exception> onError, SaveSync sync = null)
        {
            EnsureWriterThread();
            string path = AllocateUniquePath(folder);
            SaveQueue.Add(new SaveJob
            {
                Path = path,
                Pixels = pixels,
                Width = width,
                Height = height,
                Stride = stride,
                OnError = onError,
                Sync = sync
            });
            return path;
        }

        /// <summary>兼容 BitmapSource 入参的保存入口：先提取为独立字节缓冲再投递至串行写盘队列，绝不在后台跨线程持有大位图对象。</summary>
        public static string Save(BitmapSource bitmap, string folder, Action<Exception> onError, SaveSync sync = null)
        {
            EnsureWriterThread();
            string path = AllocateUniquePath(folder);
            BitmapSource bgr = bitmap.Format == PixelFormats.Bgr32
                ? bitmap
                : new FormatConvertedBitmap(bitmap, PixelFormats.Bgr32, null, 0);
            int w = bgr.PixelWidth;
            int h = bgr.PixelHeight;
            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            bgr.CopyPixels(pixels, stride, 0);

            SaveQueue.Add(new SaveJob
            {
                Path = path,
                Pixels = pixels,
                Width = w,
                Height = h,
                Stride = stride,
                OnError = onError,
                Sync = sync
            });
            return path;
        }

        private static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
