using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ScreenboxLite.Core;

namespace ScreenboxLite.Ui
{
    internal sealed class ShotHistoryItem
    {
        public readonly SaveSync Sync = new SaveSync();
        public string FilePath;
        public string TrashPath;
        public string FileName;
        public string MetaText;
        public BitmapSource Preview;
        public bool IsDeleted;

        // 按需展开抽屉时物化的控件引用（抽屉关闭时自动回收，避免后台堆积数百个高分卡片与 GPU 纹理）
        public Border CardBorder;
        public Image ThumbImage;
        public Border DeletedBadge;
        public TextBlock TitleText;
        public TextBlock SubText;
        public Button DeleteBtn;
        public Button RestoreBtn;
        public Button LocateBtn;

        public void DetachVisuals()
        {
            if (ThumbImage != null) ThumbImage.Source = null;
            CardBorder = null;
            ThumbImage = null;
            DeletedBadge = null;
            TitleText = null;
            SubText = null;
            DeleteBtn = null;
            RestoreBtn = null;
            LocateBtn = null;
        }
    }

    /// <summary>
    /// 底部「历史截图队列」抽屉面板（v2.0.8 按需物化 + 分页渲染 + 预览内存封顶架构）：
    ///  - 平时截图（抽屉未打开）时仅记录轻量元数据并更新计数，0 个 WPF 控件创建、0 次 WrapPanel 重排，第 5000 张与第 1 张同样瞬时；
    ///  - 仅保留最近 48 张轻量缩略图常驻内存（总计 ≤ 15 MB），更早条目自动卸载内存并在用户滚动查看时按需从磁盘秒级重读；
    ///  - 展开抽屉时每次按页渲染 36 张卡片（滚动到底部自动加载下一页），收起抽屉立即释放全部卡片可视树与纹理句柄。
    /// </summary>
    internal sealed partial class MainWindow
    {
        internal const int MaxInMemoryHistoryPreviews = 48;
        internal const int HistoryPageSize = 36;

        private readonly List<ShotHistoryItem> _historyItems = new List<ShotHistoryItem>();
        private int _activeHistoryCount;
        private int _renderedHistoryCount;
        private readonly string _sessionTrashDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ScreenboxLite_UndoTrash_" + Process.GetCurrentProcess().Id);

        private Button _historyBtn;
        private System.Windows.Shapes.Path _historyIconPath;
        private TextBlock _historyBtnText;
        private Border _historyCountBadge;
        private TextBlock _historyCountText;

        private Popup _historyPopup;
        private Border _historyRootBorder;
        private WrapPanel _historyWrapPanel;
        private Button _historyLoadMoreBtn;
        private TextBlock _historyLoadMoreText;
        private ScrollViewer _historyScroll;
        private TextBlock _historyHeaderSummary;
        private StackPanel _historyEmptyState;
        private bool _historyHookedNoActivate;

        internal bool IsHistoryPopupOpen { get { return _historyPopup != null && _historyPopup.IsOpen; } }
        internal IList<ShotHistoryItem> HistoryItemsForTest { get { return _historyItems; } }
        internal int MaterializedCardCountForTest { get { return _historyWrapPanel != null ? _historyWrapPanel.Children.Count : 0; } }
        internal int ActiveHistoryCount { get { return _activeHistoryCount; } }

        private Button BuildHistoryTriggerButton()
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _historyIconPath = Theme.MakeIcon(Theme.GeoGallery, Theme.TextDim, 13);
            row.Children.Add(_historyIconPath);

            _historyBtnText = new TextBlock
            {
                Text = "历史截图",
                FontSize = 12,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(_historyBtnText);

            _historyCountBadge = new Border
            {
                Background = Theme.CapsuleBg,
                BorderBrush = Theme.CapsuleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                MinWidth = 20,
                Height = 17,
                Padding = new Thickness(5, 0, 5, 0),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _historyCountText = new TextBlock
            {
                Text = "0",
                FontFamily = Theme.Mono,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.TextDim,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _historyCountBadge.Child = _historyCountText;
            row.Children.Add(_historyCountBadge);

            var btn = Theme.MakeFlexButton(row, 32, 10, false);
            btn.ToolTip = "展开 / 收起本次历史截图队列（大图检视、单点删除、原位恢复误删）";
            btn.Click += (s, e) => ToggleHistoryPopup();
            return btn;
        }

        private void BuildHistoryPopup()
        {
            _historyRootBorder = new Border
            {
                Width = 1140,
                Height = 600,
                Background = Theme.PopupBg,
                BorderBrush = Theme.PopupBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12, 14, 14)
            };

            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 顶部标题栏（统一名称「历史截图」，去除混用分隔符与「收起队列」异名）
            var header = new Grid { Margin = new Thickness(2, 0, 2, 10) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(Theme.MakeIcon(Theme.GeoGallery, Theme.TextDim, 14));
            titleStack.Children.Add(new TextBlock
            {
                Text = "历史截图",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.TextMain,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            _historyHeaderSummary = new TextBlock
            {
                Text = "0 张",
                FontSize = 12,
                Foreground = Theme.TextDim,
                Margin = new Thickness(12, 1, 12, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            titleStack.Children.Add(_historyHeaderSummary);
            header.Children.Add(titleStack);

            var headerBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var openDirBtn = Theme.MakeFlexButton(Theme.IconLabel(Theme.GeoFolder, "打开保存目录", Theme.TextDim, 12.5, 12), 28, 10, false);
            openDirBtn.Click += (s, e) => OpenSaveFolder();
            headerBtns.Children.Add(openDirBtn);

            var closeBtn = Theme.MakeFlexButton(Theme.IconLabel(Theme.GeoClose, "关闭", Theme.TextDim, 10.5, 12), 28, 10, false);
            closeBtn.Margin = new Thickness(8, 0, 0, 0);
            closeBtn.ToolTip = "关闭 (Esc)";
            closeBtn.Click += (s, e) => CloseHistoryPopup();
            headerBtns.Children.Add(closeBtn);
            Grid.SetColumn(headerBtns, 1);
            header.Children.Add(headerBtns);

            Grid.SetRow(header, 0);
            layout.Children.Add(header);

            // 主体内容区（同心圆角：外 R=10, Padding=14 -> 内容器 R=6）
            var bodyGrid = new Grid();
            var innerBorder = new Border
            {
                Background = Theme.Frozen(Color.FromRgb(11, 14, 20)),
                BorderBrush = Theme.Divider,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8)
            };

            var scrollStack = new StackPanel { Orientation = Orientation.Vertical };
            _historyWrapPanel = new WrapPanel { Orientation = Orientation.Horizontal };
            scrollStack.Children.Add(_historyWrapPanel);

            _historyLoadMoreText = new TextBlock
            {
                Text = "加载更早的截图",
                FontSize = 12,
                Foreground = Theme.Accent,
                VerticalAlignment = VerticalAlignment.Center
            };
            _historyLoadMoreBtn = Theme.MakeFlexButton(_historyLoadMoreText, 34, 18, false);
            _historyLoadMoreBtn.HorizontalAlignment = HorizontalAlignment.Center;
            _historyLoadMoreBtn.Margin = new Thickness(0, 10, 0, 12);
            _historyLoadMoreBtn.Visibility = Visibility.Collapsed;
            _historyLoadMoreBtn.Click += (s, e) =>
            {
                AppendNextHistoryPage();
                FocusMain();
            };
            scrollStack.Children.Add(_historyLoadMoreBtn);

            _historyScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                Content = scrollStack
            };
            Theme.StyleDarkScrollViewer(_historyScroll);
            _historyScroll.ScrollChanged += (s, e) =>
            {
                if (!IsHistoryPopupOpen || _renderedHistoryCount >= _historyItems.Count) return;
                if (e.VerticalChange > 0 && _historyScroll.ScrollableHeight > 0 &&
                    _historyScroll.VerticalOffset >= _historyScroll.ScrollableHeight - 160)
                {
                    AppendNextHistoryPage();
                }
            };
            innerBorder.Child = _historyScroll;
            bodyGrid.Children.Add(innerBorder);

            _historyEmptyState = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            _historyEmptyState.Children.Add(new TextBlock
            {
                Text = "还没有截图",
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.TextDim,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            _historyEmptyState.Children.Add(new TextBlock
            {
                Text = "播放时按 ~ 截取当前画面",
                FontSize = 12,
                Foreground = Theme.TextFaint,
                Margin = new Thickness(0, 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            bodyGrid.Children.Add(_historyEmptyState);

            Grid.SetRow(bodyGrid, 1);
            layout.Children.Add(bodyGrid);

            _historyRootBorder.Child = layout;
            _historyPopup = new Popup
            {
                AllowsTransparency = true,
                Placement = PlacementMode.Relative,
                PlacementTarget = _bottomBar,
                StaysOpen = true,
                Focusable = false,
                Child = _historyRootBorder
            };
            _historyPopup.Opened += (s, e) =>
            {
                EnsureHistoryPopupNoActivate();
                FocusMain();
            };
            _historyPopup.Closed += (s, e) =>
            {
                ReleaseHistoryPopupVisuals();
                UpdateHistoryButtonUi();
            };
        }

        private void EnsureHistoryPopupNoActivate()
        {
            if (_historyHookedNoActivate) return;
            var src = PresentationSource.FromVisual(_historyRootBorder) as HwndSource;
            if (src == null) return;
            _historyHookedNoActivate = true;
            src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == 0x0021 /* WM_MOUSEACTIVATE */)
                {
                    handled = true;
                    return new IntPtr(3 /* MA_NOACTIVATE */);
                }
                if (msg == 0x0120 /* WM_MENUCHAR */)
                {
                    handled = true;
                    return new IntPtr(1 << 16);
                }
                if (msg == 0x0106 /* WM_SYSCHAR */ && !IsTypingInJumpBox())
                {
                    handled = true;
                    return IntPtr.Zero;
                }
                if (msg == 0x0100 || msg == 0x0104 || msg == 0x0101 || msg == 0x0105)
                {
                    if (ProcessRawKeyMessage(_mainHwnd, msg, wParam, lParam))
                        handled = true;
                }
                return IntPtr.Zero;
            });
        }

        internal void ToggleHistoryPopup()
        {
            if (_historyPopup == null) return;
            if (_historyPopup.IsOpen)
            {
                CloseHistoryPopup();
            }
            else
            {
                if (_shotActive) ExitScreenshotMode();
                RepositionHistoryPopup();
                RebuildHistoryPopupInitialPage();
                _historyPopup.IsOpen = true;
                UpdateHistoryButtonUi();
                FocusMain();
            }
        }

        internal void CloseHistoryPopup()
        {
            if (_historyPopup != null && _historyPopup.IsOpen)
            {
                _historyPopup.IsOpen = false;
                ReleaseHistoryPopupVisuals();
                UpdateHistoryButtonUi();
            }
        }

        private void RebuildHistoryPopupInitialPage()
        {
            if (_historyWrapPanel == null) return;
            ReleaseHistoryPopupVisuals();
            int count = Math.Min(_historyItems.Count, HistoryPageSize);
            for (int i = 0; i < count; i++)
            {
                _historyWrapPanel.Children.Add(BuildHistoryCard(_historyItems[i]));
            }
            _renderedHistoryCount = count;
            UpdateHistoryLoadMoreUi();
            if (_historyScroll != null) _historyScroll.ScrollToTop();
        }

        private void AppendNextHistoryPage()
        {
            if (_historyWrapPanel == null || _renderedHistoryCount >= _historyItems.Count) return;
            int target = Math.Min(_historyItems.Count, _renderedHistoryCount + HistoryPageSize);
            for (int i = _renderedHistoryCount; i < target; i++)
            {
                _historyWrapPanel.Children.Add(BuildHistoryCard(_historyItems[i]));
            }
            _renderedHistoryCount = target;
            UpdateHistoryLoadMoreUi();
        }

        private void UpdateHistoryLoadMoreUi()
        {
            if (_historyLoadMoreBtn == null) return;
            int remain = _historyItems.Count - _renderedHistoryCount;
            if (remain > 0)
            {
                _historyLoadMoreText.Text = string.Format("继续加载更早的截图（剩余 {0} 张）", remain);
                _historyLoadMoreBtn.Visibility = Visibility.Visible;
            }
            else
            {
                _historyLoadMoreBtn.Visibility = Visibility.Collapsed;
            }
        }

        private void ReleaseHistoryPopupVisuals()
        {
            if (_historyWrapPanel != null && _historyWrapPanel.Children.Count > 0)
            {
                for (int i = 0; i < _renderedHistoryCount && i < _historyItems.Count; i++)
                {
                    _historyItems[i].DetachVisuals();
                }
                _historyWrapPanel.Children.Clear();
            }
            _renderedHistoryCount = 0;
            if (_historyLoadMoreBtn != null) _historyLoadMoreBtn.Visibility = Visibility.Collapsed;
            TrimOldHistoryPreviews();
        }

        private void TrimOldHistoryPreviews()
        {
            for (int i = MaxInMemoryHistoryPreviews; i < _historyItems.Count; i++)
            {
                if (_historyItems[i].CardBorder == null && _historyItems[i].Preview != null)
                {
                    _historyItems[i].Preview = null;
                }
            }
        }

        private static BitmapSource EnsureItemPreview(ShotHistoryItem item)
        {
            if (item == null) return null;
            if (item.Preview != null) return item.Preview;

            item.Sync.WaitCompleted(800);
            string diskPath = item.IsDeleted ? item.TrashPath : item.FilePath;
            if (!string.IsNullOrEmpty(diskPath) && File.Exists(diskPath))
            {
                item.Preview = ScreenshotWriter.LoadThumbFromFile(diskPath, 384);
            }
            return item.Preview;
        }

        internal void RepositionHistoryPopup()
        {
            if (_historyPopup == null || _historyRootBorder == null) return;
            double availW = Math.Max(740, ActualWidth - 36);
            double availH = Math.Max(400, ActualHeight - 166);
            double pw = Clamp(availW, 740, 1480);
            double ph = Clamp(availH, 400, 820);
            _historyRootBorder.Width = pw;
            _historyRootBorder.Height = ph;
            double barW = _bottomBar.ActualWidth > 0 ? _bottomBar.ActualWidth : ActualWidth;
            _historyPopup.HorizontalOffset = Math.Max(8, (barW - pw) / 2.0);
            _historyPopup.VerticalOffset = -ph - 6;
        }

        internal ShotHistoryItem CreateAndSaveHistoryItemFromBgr32(byte[] pixels, int width, int height, int stride, string saveFolder)
        {
            var item = new ShotHistoryItem
            {
                MetaText = string.Format("{0} × {1}  ·  {2:HH:mm:ss}", width, height, DateTime.Now),
                Preview = ScreenshotWriter.MakePreviewThumbFromBgr32(pixels, width, height, stride, 384),
                IsDeleted = false
            };
            string path = ScreenshotWriter.SaveBgr32(pixels, width, height, stride, saveFolder, ex =>
                Dispatcher.BeginInvoke(new Action(() => ShowToast("截图写入失败: " + ex.Message))), item.Sync);
            item.FilePath = path;
            item.FileName = System.IO.Path.GetFileName(path);

            RegisterNewHistoryItem(item);
            return item;
        }

        internal ShotHistoryItem CreateAndSaveHistoryItem(BitmapSource bmp, string saveFolder)
        {
            var item = new ShotHistoryItem
            {
                MetaText = string.Format("{0} × {1}  ·  {2:HH:mm:ss}", bmp.PixelWidth, bmp.PixelHeight, DateTime.Now),
                Preview = ScreenshotWriter.MakePreviewThumb(bmp, 384),
                IsDeleted = false
            };
            string path = ScreenshotWriter.Save(bmp, saveFolder, ex =>
                Dispatcher.BeginInvoke(new Action(() => ShowToast("截图写入失败: " + ex.Message))), item.Sync);
            item.FilePath = path;
            item.FileName = System.IO.Path.GetFileName(path);

            RegisterNewHistoryItem(item);
            return item;
        }

        private void RegisterNewHistoryItem(ShotHistoryItem item)
        {
            _historyItems.Insert(0, item);
            _activeHistoryCount++;

            // 超出常驻上限的旧条目立即卸载内存预览图（磁盘文件完整保留，滚动查看时按需秒级重读）
            if (_historyItems.Count > MaxInMemoryHistoryPreviews)
            {
                ShotHistoryItem evicted = _historyItems[MaxInMemoryHistoryPreviews];
                if (evicted.CardBorder == null)
                {
                    evicted.Preview = null;
                }
            }

            // 仅在抽屉当前已打开时才向 WrapPanel 插入可视卡片；平时连截 0 控件分配、0 布局开销
            if (IsHistoryPopupOpen && _historyWrapPanel != null)
            {
                _historyWrapPanel.Children.Insert(0, BuildHistoryCard(item));
                _renderedHistoryCount++;
                UpdateHistoryLoadMoreUi();
                if (_historyScroll != null) _historyScroll.ScrollToTop();
            }

            RefreshHistoryCounters();
        }

        private static readonly Brush StageBorderIdle = Theme.Frozen(Color.FromArgb(32, 255, 255, 255));
        private static readonly Brush StageBorderHover = Theme.Frozen(Color.FromArgb(88, 255, 255, 255));
        private static readonly Brush CardHoverBg = Theme.Frozen(Color.FromRgb(30, 37, 50));

        private UIElement BuildHistoryCard(ShotHistoryItem item)
        {
            // 同心圆角几何：外 R=10, Padding=6 -> 内缩略图舞台 R=4 (10 - 6 = 4)
            var card = new Border
            {
                Width = 368,
                Height = 272,
                Margin = new Thickness(6),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                SnapsToDevicePixels = true
            };
            item.CardBorder = card;

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(204) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 高清缩略图舞台
            var stageBorder = new Border
            {
                Background = Theme.Frozen(Color.FromRgb(8, 10, 15)),
                BorderBrush = StageBorderIdle,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = "在文件夹中显示"
            };
            var stageGrid = new Grid();
            var img = new Image
            {
                Source = EnsureItemPreview(item),
                Stretch = Stretch.Uniform
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            item.ThumbImage = img;
            stageGrid.Children.Add(img);

            var deletedBadge = new Border
            {
                Background = Theme.Frozen(Color.FromArgb(236, 22, 19, 16)),
                BorderBrush = Theme.FlipActiveBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            deletedBadge.Child = new TextBlock
            {
                Text = "已移出",
                Foreground = Theme.FlipActiveText,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold
            };
            item.DeletedBadge = deletedBadge;
            stageGrid.Children.Add(deletedBadge);

            stageBorder.Child = stageGrid;
            stageBorder.MouseEnter += (s, e) =>
            {
                if (!item.IsDeleted)
                {
                    stageBorder.BorderBrush = StageBorderHover;
                    card.Background = CardHoverBg;
                }
            };
            stageBorder.MouseLeave += (s, e) =>
            {
                stageBorder.BorderBrush = StageBorderIdle;
                if (!item.IsDeleted) card.Background = Theme.CapsuleBg;
            };
            stageBorder.MouseLeftButtonUp += (s, e) =>
            {
                if (!item.IsDeleted) RevealScreenshotFile(item.FilePath);
                FocusMain();
            };
            Grid.SetRow(stageBorder, 0);
            grid.Children.Add(stageBorder);

            // 卡片底栏：文件名 + 单点删除 / 恢复按钮
            var footer = new Grid { Margin = new Thickness(4, 7, 4, 2), VerticalAlignment = VerticalAlignment.Center };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var titleText = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var subText = new TextBlock
            {
                FontSize = 11,
                FontFamily = Theme.Mono,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            item.TitleText = titleText;
            item.SubText = subText;
            infoStack.Children.Add(titleText);
            infoStack.Children.Add(subText);
            footer.Children.Add(infoStack);

            var actionStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var locateBtn = Theme.MakeButton("定位", 48, 28);
            locateBtn.FontSize = 11.5;
            locateBtn.ToolTip = "在文件夹中选中该截图";
            locateBtn.Click += (s, e) =>
            {
                RevealScreenshotFile(item.FilePath);
                FocusMain();
            };
            item.LocateBtn = locateBtn;
            actionStack.Children.Add(locateBtn);

            var delBtn = Theme.MakeFlexButton(Theme.IconLabel(Theme.GeoTrash, "删除", Theme.DangerText, 11.5, 11.5), 28, 9, false);
            delBtn.Margin = new Thickness(6, 0, 0, 0);
            delBtn.FontWeight = FontWeights.SemiBold;
            delBtn.Background = Theme.DangerBg;
            delBtn.Foreground = Theme.DangerText;
            delBtn.BorderBrush = Theme.DangerBorder;
            delBtn.ToolTip = "删除此截图（可在当前位置恢复）";
            delBtn.Click += (s, e) =>
            {
                DeleteHistoryItem(item);
                FocusMain();
            };
            item.DeleteBtn = delBtn;
            actionStack.Children.Add(delBtn);

            var restoreBtn = Theme.MakeFlexButton(Theme.IconLabel(Theme.GeoRestore, "恢复", Theme.SuccessText, 12, 11.5), 28, 10, false);
            restoreBtn.FontWeight = FontWeights.Bold;
            restoreBtn.Background = Theme.SuccessBg;
            restoreBtn.Foreground = Theme.SuccessText;
            restoreBtn.BorderBrush = Theme.SuccessBorder;
            restoreBtn.Visibility = Visibility.Collapsed;
            restoreBtn.ToolTip = "恢复到原路径";
            restoreBtn.Click += (s, e) =>
            {
                RestoreHistoryItem(item);
                FocusMain();
            };
            item.RestoreBtn = restoreBtn;
            actionStack.Children.Add(restoreBtn);

            Grid.SetColumn(actionStack, 1);
            footer.Children.Add(actionStack);
            Grid.SetRow(footer, 1);
            grid.Children.Add(footer);

            card.Child = grid;
            ApplyHistoryCardVisualState(item);
            return card;
        }

        private void ApplyHistoryCardVisualState(ShotHistoryItem item)
        {
            if (item.CardBorder == null) return;
            if (!item.IsDeleted)
            {
                item.CardBorder.Background = Theme.CapsuleBg;
                item.CardBorder.BorderBrush = Theme.CapsuleBorder;
                item.ThumbImage.Opacity = 1.0;
                item.DeletedBadge.Visibility = Visibility.Collapsed;
                item.TitleText.Text = item.FileName;
                item.TitleText.Foreground = Theme.TextMain;
                item.SubText.Text = item.MetaText;
                item.SubText.Foreground = Theme.TextDim;
                item.LocateBtn.Visibility = Visibility.Visible;
                item.DeleteBtn.Visibility = Visibility.Visible;
                item.RestoreBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                item.CardBorder.Background = Theme.Frozen(Color.FromRgb(20, 20, 24));
                item.CardBorder.BorderBrush = Theme.Frozen(Color.FromRgb(120, 90, 40));
                item.ThumbImage.Opacity = 0.24;
                item.DeletedBadge.Visibility = Visibility.Visible;
                item.TitleText.Text = "已删除 · " + item.FileName;
                item.TitleText.Foreground = Theme.TextFaint;
                item.SubText.Text = "文件已移出";
                item.SubText.Foreground = Theme.FlipActiveText;
                item.LocateBtn.Visibility = Visibility.Collapsed;
                item.DeleteBtn.Visibility = Visibility.Collapsed;
                item.RestoreBtn.Visibility = Visibility.Visible;
            }
        }

        internal bool DeleteHistoryItem(ShotHistoryItem item)
        {
            if (item == null || item.IsDeleted) return false;
            try
            {
                item.Sync.WaitCompleted(3000);
                lock (item.Sync.Gate)
                {
                    if (File.Exists(item.FilePath))
                    {
                        Directory.CreateDirectory(_sessionTrashDir);
                        string trashFile = System.IO.Path.Combine(_sessionTrashDir, Guid.NewGuid().ToString("N") + "_" + item.FileName);
                        File.Copy(item.FilePath, trashFile, true);
                        File.Delete(item.FilePath);
                        item.TrashPath = trashFile;
                    }
                    item.IsDeleted = true;
                }
                if (_activeHistoryCount > 0) _activeHistoryCount--;
                ApplyHistoryCardVisualState(item);
                RefreshHistoryCounters();
                ShowToast("已删除 " + item.FileName);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "删除截图失败 " + item.FilePath);
                ShowToast("删除失败：" + ex.Message);
                return false;
            }
        }

        internal bool RestoreHistoryItem(ShotHistoryItem item)
        {
            if (item == null || !item.IsDeleted) return false;
            try
            {
                lock (item.Sync.Gate)
                {
                    if (string.IsNullOrEmpty(item.TrashPath) || !File.Exists(item.TrashPath))
                    {
                        ShowToast("恢复文件不存在");
                        return false;
                    }
                    string targetDir = System.IO.Path.GetDirectoryName(item.FilePath);
                    if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);
                    File.Copy(item.TrashPath, item.FilePath, true);
                    File.Delete(item.TrashPath);
                    item.TrashPath = null;
                    item.IsDeleted = false;
                }
                _activeHistoryCount++;
                ApplyHistoryCardVisualState(item);
                RefreshHistoryCounters();
                ShowToast("已恢复 " + item.FileName);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "恢复截图失败 " + item.FilePath);
                ShowToast("恢复失败：" + ex.Message);
                return false;
            }
        }

        private void RevealScreenshotFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                ShowToast("文件不存在");
                return;
            }
            try
            {
                CloseHistoryPopup();
                Process.Start("explorer.exe", "/select,\"" + path + "\"");
            }
            catch (Exception ex)
            {
                ShowToast("定位失败：" + ex.Message);
            }
        }

        private void RefreshHistoryCounters()
        {
            int active = _activeHistoryCount;
            int deleted = _historyItems.Count - active;
            if (_historyEmptyState != null)
            {
                _historyEmptyState.Visibility = _historyItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            if (_historyHeaderSummary != null)
            {
                _historyHeaderSummary.Text = deleted > 0
                    ? string.Format("{0} 张  ·  已删 {1} 张  ·  {2}", active, deleted, _settings.SaveFolderPath)
                    : string.Format("{0} 张  ·  {1}", active, _settings.SaveFolderPath);
            }
            UpdateHistoryButtonUi();
        }

        private void UpdateHistoryButtonUi()
        {
            if (_historyBtn == null) return;
            int active = _activeHistoryCount;
            bool open = IsHistoryPopupOpen;

            if (_historyCountText != null) _historyCountText.Text = active.ToString();

            if (open)
            {
                _historyBtn.Background = Theme.AccentBtnBg;
                _historyBtn.BorderBrush = Theme.Accent;
                _historyBtn.Foreground = Theme.Accent;
                if (_historyIconPath != null) _historyIconPath.Fill = Theme.Accent;
                if (_historyCountBadge != null)
                {
                    _historyCountBadge.Background = Theme.ActiveBadgeBg;
                    _historyCountBadge.BorderBrush = Theme.Accent;
                }
                if (_historyCountText != null) _historyCountText.Foreground = Theme.ActiveBadgeFg;
            }
            else if (active > 0)
            {
                _historyBtn.Background = Theme.Frozen(Color.FromRgb(20, 42, 54));
                _historyBtn.BorderBrush = Theme.AccentBtnBorder;
                _historyBtn.Foreground = Theme.TextMain;
                if (_historyIconPath != null) _historyIconPath.Fill = Theme.Accent;
                if (_historyCountBadge != null)
                {
                    _historyCountBadge.Background = Theme.ActiveBadgeBg;
                    _historyCountBadge.BorderBrush = Theme.Accent;
                }
                if (_historyCountText != null) _historyCountText.Foreground = Theme.ActiveBadgeFg;
            }
            else
            {
                _historyBtn.Background = Theme.ButtonBg;
                _historyBtn.BorderBrush = Theme.ButtonBorder;
                _historyBtn.Foreground = Theme.TextMain;
                if (_historyIconPath != null) _historyIconPath.Fill = Theme.TextDim;
                if (_historyCountBadge != null)
                {
                    _historyCountBadge.Background = Theme.InputBg;
                    _historyCountBadge.BorderBrush = Theme.CapsuleBorder;
                }
                if (_historyCountText != null) _historyCountText.Foreground = Theme.TextDim;
            }
        }

        private void CleanupHistoryTrash()
        {
            try
            {
                if (Directory.Exists(_sessionTrashDir))
                    Directory.Delete(_sessionTrashDir, true);
            }
            catch
            {
            }
        }
    }
}
