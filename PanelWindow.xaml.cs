using System;
using System.Windows.Threading;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace GameDeck
{
    public partial class PanelWindow : Window
    {
        enum Tab { Library = 0, Favorites = 1 }

        static readonly Duration PageAnim = TimeSpan.FromMilliseconds(280);

        Tab _tab = Tab.Library;
        string _query = "";          // search text (empty = all games)
        bool _searchOpen;
        bool _inCovers;
        DateTime _hiddenAt;
        bool _modal;                 // a Windows dialog is open: don't auto-hide
        bool _inSettings;
        string _keyOnEnter;
        List<Game> _shown = new List<Game>();
        IntPtr _hwnd;

        public PanelWindow()
        {
            InitializeComponent();
            if (Native.SystemBackdropSupported)
            {
                // Windows 11 flyout acrylic needs a framed window: the glass frame is stretched over the
                // whole window and the title bar removed, so it still looks borderless
                WindowStyle = WindowStyle.SingleBorderWindow;
                System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
                {
                    CaptionHeight = 0, GlassFrameThickness = new Thickness(-1), ResizeBorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false
                });
            }
            SourceInitialized += (s, e) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(_hwnd).CompositionTarget.BackgroundColor = Colors.Transparent;
                if (Native.SystemBackdropSupported) Native.RemoveSystemMenu(_hwnd);
                ApplyBackdrop();
                Log.W($"Panel SourceInitialized, window dpi {VisualTreeHelper.GetDpi(this).DpiScaleX:0.00}");
            };
            Deactivated += (s, e) => { Log.W("Panel Deactivated"); if (!_modal && !Log.Enabled) HidePanel(); };
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key != Key.Escape) return;
                if (_menu != null) CloseMenu();
                else if (_inCovers) CloseCovers(true);
                else if (_inSettings) ShowLibrary(true);
                else if (_searchOpen) CloseSearch();
                else HidePanel();
                e.Handled = true;
            };
            // typing anywhere in the library opens the search with that text (no need to click the lens)
            PreviewTextInput += (s, e) =>
            {
                if (_inSettings || _inCovers || _menu != null || SearchText.IsKeyboardFocusWithin) return;
                if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0]) || char.IsWhiteSpace(e.Text[0])) return;
                OpenSearch();
                SearchText.Text = e.Text;
                SearchText.CaretIndex = SearchText.Text.Length;
                Keyboard.Focus(SearchText);
                e.Handled = true;
            };
            Games.PreviewMouseWheel += Games_PreviewMouseWheel;
            // while the grid scrolls, the 3D card follows its tile even if the mouse is still
            Games.Loaded += (s, e) =>
            {
                if (Scroller != null) Scroller.ScrollChanged += (s2, e2) => { if (_t3d?.Active == true) _t3d.Update(_tiltNow, _zoomNow, _alphaNow); };
            };
            SmoothScroll.Attach(SettingsScroller);
            SmoothScroll.Attach(CoverScroller);
            // cards fade out under the "Settings" title instead of being cut, only once the page is scrolled
            var fade = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(0, 18) };
            fade.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
            fade.GradientStops.Add(new GradientStop(Colors.Black, 1));
            fade.Freeze();
            SettingsScroller.ScrollChanged += (s, e) => SettingsScroller.OpacityMask = SettingsScroller.VerticalOffset > 0.5 ? fade : null;

            Library.Changed += () => Dispatcher.BeginInvoke(new Action(() => Refresh(keepScroll: true)));
            Library.ScanStateChanged += () => Dispatcher.BeginInvoke(new Action(UpdateScanState));
            Theme.Changed += ApplyBackdrop;
            WatchTintFile();

            UpdateTabs();
            Refresh(false);
        }

        void ApplyBackdrop()
        {
            if (_hwnd == IntPtr.Zero) return;
            // Windows 11: the system acrylic of the tray flyouts; older Windows: legacy acrylic
            const string material = "Acrylic";   // the panel is a flyout: acrylic, as Windows uses for flyouts
            if (Native.SystemBackdropSupported && Native.EnableSystemAcrylic(_hwnd, Theme.IsDark, material))
            {
                Background = Brushes.Transparent;
                // Apps only get the thin acrylic of menus; the taskbar and Quick Settings use a denser one.
                // Acrylic is made to look like them with a tint over it (matched on screen against the taskbar).
                // Mica and Mica Alt stay exactly as Windows draws them.
                Tint.Background = material == "Acrylic" ? new SolidColorBrush(TaskbarTint(Theme.IsDark)) : null;
            }
            else if (Native.EnableAcrylic(_hwnd, Theme.AcrylicTint, Theme.IsDark) && (Tint.Background = null) == null)
                Background = Brushes.Transparent;
            else
            {
                var t = Theme.AcrylicTint;
                Background = new SolidColorBrush(Color.FromArgb(0xF5, (byte)(t >> 16), (byte)(t >> 8), (byte)t));
            }
        }

        static readonly Color DarkTaskbarTint = Color.FromArgb(0x87, 0x10, 0x10, 0x10);   // matched against the PowerToys Quick Access flyout
        static readonly Color LightTaskbarTint = Color.FromArgb(0xB3, 0xF3, 0xF3, 0xF3);

        static Color TaskbarTint(bool dark)
        {
            // test copies can try other values live from tint.txt next to the exe ("dark=AARRGGBB", "light=AARRGGBB")
            if (Log.Enabled)
                try
                {
                    var f = System.IO.Path.Combine(AppContext.BaseDirectory, "tint.txt");
                    if (System.IO.File.Exists(f))
                        foreach (var line in System.IO.File.ReadAllLines(f))
                        {
                            var kv = line.Split('=', 2);
                            if (kv.Length == 2 && kv[0].Trim() == (dark ? "dark" : "light"))
                            {
                                uint v = Convert.ToUInt32(kv[1].Trim(), 16);
                                return Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
                            }
                        }
                }
                catch { }
            return dark ? DarkTaskbarTint : LightTaskbarTint;
        }

        System.IO.FileSystemWatcher _tintWatch;

        void WatchTintFile()
        {
            if (!Log.Enabled) return;
            _tintWatch = new System.IO.FileSystemWatcher(AppContext.BaseDirectory, "tint.txt");
            System.IO.FileSystemEventHandler h = (s, e) => Dispatcher.BeginInvoke(new Action(ApplyBackdrop));
            _tintWatch.Created += h;
            _tintWatch.Changed += h;
            _tintWatch.EnableRaisingEvents = true;
        }

        // ---------------- show / hide ----------------

        // Tray click; a click right after the panel auto-hid (the click outside was on the icon) just closes it
        public void Toggle()
        {
            if (_hiding || (DateTime.Now - _hiddenAt).TotalMilliseconds < 300) return;
            if (IsVisible) { HidePanel(); return; }
            ShowPanel();
        }

        bool _hiding, _taskbarTop;

        public void ShowPanel()
        {
            App.CancelTrim();
            if (Library.Scanning) Dispatcher.BeginInvoke(new Action(UpdateScanState), DispatcherPriority.Background);
            _hiding = false;
            if (!IsVisible)
            {
                ScrollTop();   // every opening starts from the top of the list
                var wa = SystemParameters.WorkArea;
                Left = wa.Right - Width - 12;
                _taskbarTop = wa.Top > 0;
                Top = _taskbarTop ? wa.Top + 12 : wa.Bottom - Height - 12;
            }
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            Show();
            Activate();
            OpenSlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(_taskbarTop ? -24 : 24, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            Root.BeginAnimation(OpacityProperty, new DoubleAnimation(Root.Opacity < 1 ? Root.Opacity : 0, 1, TimeSpan.FromMilliseconds(160)));
        }

        // Builds the window, templates and first tiles off-screen at startup so the first open is instant
        public void Warmup()
        {
            ShowActivated = false;
            // off-screen just below the primary monitor (where the panel opens): same DPI, no layout redo later
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 12;
            Top = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight + 200;
            Show();
            UpdateLayout();
            Hide();
            ShowActivated = true;
        }

        // Fades and slides back toward the taskbar, then hides
        public void HidePanel(bool animated = true)
        {
            if (!IsVisible || _hiding) return;
            _hiddenAt = DateTime.Now;
            if (!animated) { FinishHide(); return; }
            _hiding = true;
            var d = TimeSpan.FromMilliseconds(130);
            var fade = new DoubleAnimation(0, d);
            fade.Completed += (s, e) => { if (_hiding) FinishHide(); };
            OpenSlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(_taskbarTop ? -12 : 12, d) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
            Root.BeginAnimation(OpacityProperty, fade);
        }

        void FinishHide()
        {
            _hiding = false;
            CloseMenu();
            Hide();
            SpinRotate.BeginAnimation(RotateTransform.AngleProperty, null);   // no animation ticking while hidden
            App.ScheduleTrim();
            Root.BeginAnimation(OpacityProperty, null);
            Root.Opacity = 1;
            OpenSlide.BeginAnimation(TranslateTransform.YProperty, null);
            OpenSlide.Y = 0;
            EndTilt();
            if (_inSettings) ShowLibrary(false);
            if (_inCovers) CloseCovers(false);
            CloseSearch();
        }

        // ---------------- library content ----------------

        List<Game> CurrentList()
        {
            IEnumerable<Game> list = Library.Visible();
            if (_tab == Tab.Favorites) list = list.Where(g => g.IsFavorite);
            if (!string.IsNullOrWhiteSpace(_query)) list = list.Where(g => Matches(g.Name, _query));
            return Library.Ordered(list).ToList();
        }

        // case and accents don't matter: "pokemon" finds "Pokémon"
        static bool Matches(string name, string query) =>
            !string.IsNullOrEmpty(name) && System.Globalization.CultureInfo.InvariantCulture.CompareInfo.IndexOf(
                name, query.Trim(), System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0;

        void Refresh(bool keepScroll)
        {
            var result = CurrentList();
            if (Log.Enabled) Log.W($"Refresh keepScroll={keepScroll} items={result.Count} same={result.Count == _shown.Count && result.SequenceEqual(_shown)}");
            if (result.Count == _shown.Count && result.SequenceEqual(_shown)) { UpdateEmptyText(); return; } // nothing moved: keep tiles as they are
            double offset = keepScroll ? Scroller?.VerticalOffset ?? 0 : 0;
            EndTilt();   // the tiles are about to be replaced: the hovered card goes with them
            _shown = result;
            Games.ItemsSource = result.Chunk(3).ToList();
            if (keepScroll && offset > 0)
            {
                Games.UpdateLayout();
                Scroller?.ScrollToVerticalOffset(Math.Min(offset, Scroller.ScrollableHeight));
                _targetOffset = Scroller?.VerticalOffset ?? 0;
            }
            UpdateEmptyText();
        }

        void UpdateEmptyText()
        {
            if (_shown.Count > 0) { EmptyText.Visibility = Visibility.Collapsed; }
            else
            {
                EmptyText.Visibility = Visibility.Visible;
                EmptyText.Text = Library.Scanning && Library.Data.Games.Count == 0 ? "Scanning stores…" :
                                 !string.IsNullOrWhiteSpace(_query) ? $"No games match \u201C{_query.Trim()}\u201D" :
                                 _tab == Tab.Favorites ? "No favorites yet\nRight-click a game to add it" : "No games found";
            }
        }

        void UpdateTabs()
        {
            LibBtn.SetResourceReference(ForegroundProperty, _tab == Tab.Library ? "OL.Accent" : "OL.Text");
            FavBtn.SetResourceReference(ForegroundProperty, _tab == Tab.Favorites ? "OL.Accent" : "OL.Text");
            LibInd.Visibility = _tab == Tab.Library ? Visibility.Visible : Visibility.Hidden;
            FavInd.Visibility = _tab == Tab.Favorites ? Visibility.Visible : Visibility.Hidden;
        }

        // Tabs slide sideways: the old grid (as a snapshot) leaves, the new one enters from the other side
        void SetTab(Tab t)
        {
            EndTilt();
            if (t == _tab) { AnimateScrollTo(0); return; }
            int dir = Math.Sign((int)t - (int)_tab);
            var snap = IsVisible ? Snapshot(GridHost) : null;
            _tab = t;
            UpdateTabs();
            _shown = new List<Game>(); // force rebuild
            Refresh(false);
            ScrollTop();
            if (snap == null) return;

            Games.UpdateLayout();
            double w = GridHost.ActualWidth;
            Ghost.Source = snap;
            Ghost.Visibility = Visibility.Visible;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(260);
            var outAnim = new DoubleAnimation(0, -dir * w, dur) { EasingFunction = ease };
            outAnim.Completed += (s, e) =>
            {
                Ghost.Visibility = Visibility.Collapsed;
                Ghost.Source = null;
                GhostShift.BeginAnimation(TranslateTransform.XProperty, null);
                GhostShift.X = 0;
            };
            GhostShift.BeginAnimation(TranslateTransform.XProperty, outAnim);
            ListShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dir * w, 0, dur) { EasingFunction = ease });
        }

        static BitmapSource Snapshot(FrameworkElement el)
        {
            double w = el.ActualWidth, h = el.ActualHeight;
            if (w < 1 || h < 1) return null;
            var dpi = VisualTreeHelper.GetDpi(el);
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(w * dpi.DpiScaleX), (int)Math.Ceiling(h * dpi.DpiScaleY),
                                             dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawRectangle(new VisualBrush(el) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, w, h));
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        void UpdateScanState()
        {
            if (Library.Scanning && IsVisible)
            {
                SpinRotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever });
                RescanBtn.ToolTip = "Scanning…";
            }
            else
            {
                SpinRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                SpinRotate.Angle = 0;
                RescanBtn.ToolTip = "Rescan stores";
            }
            Refresh(true);
        }

        // ---------------- library events ----------------

        void LibBtn_Click(object sender, RoutedEventArgs e) => SetTab(Tab.Library);
        void FavBtn_Click(object sender, RoutedEventArgs e) => SetTab(Tab.Favorites);
        async void RescanBtn_Click(object sender, RoutedEventArgs e) => await Library.ScanAsync();
        void SettingsBtn_Click(object sender, RoutedEventArgs e) => ShowSettings(true);

        // ---------------- search: the lens opens into a field, results update while typing ----------------

        void SearchBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_searchOpen) CloseSearch(); else OpenSearch();
        }

        void OpenSearch()
        {
            if (_searchOpen) return;
            _searchOpen = true;
            var d = TimeSpan.FromMilliseconds(200);
            SearchBox.BeginAnimation(WidthProperty, new DoubleAnimation(40, 230, d) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            SearchBox.SetResourceReference(Border.BackgroundProperty, "OL.Card");
            SearchBox.SetResourceReference(Border.BorderBrushProperty, "OL.CardStroke");
            SearchText.Visibility = Visibility.Visible;
            SearchText.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d));
            UpdateSearchHints();
            Dispatcher.BeginInvoke(new Action(() => Keyboard.Focus(SearchText)), DispatcherPriority.Input);
        }

        void CloseSearch()
        {
            if (!_searchOpen) return;
            _searchOpen = false;
            SearchText.Text = "";          // also refreshes the list
            SearchText.Visibility = Visibility.Collapsed;
            SearchHint.Visibility = Visibility.Collapsed;
            SearchClear.Visibility = Visibility.Collapsed;
            SearchBox.BeginAnimation(WidthProperty, new DoubleAnimation(40, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            SearchBox.Background = Brushes.Transparent;
            SearchBox.BorderBrush = Brushes.Transparent;
        }

        void UpdateSearchHints()
        {
            bool empty = string.IsNullOrEmpty(SearchText.Text);
            SearchHint.Visibility = _searchOpen && empty ? Visibility.Visible : Visibility.Collapsed;
            SearchClear.Visibility = _searchOpen && !empty ? Visibility.Visible : Visibility.Collapsed;
        }

        void SearchText_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateSearchHints();
            if (_query == SearchText.Text) return;
            _query = SearchText.Text;
            _shown = new List<Game>();
            Refresh(false);
            ScrollTop();
            if (_query.Length == 0 && _searchOpen) CloseSearch();   // everything deleted: the search folds away
        }

        void SearchText_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Enter starts the first result
            if (e.Key == Key.Enter && _shown.Count > 0) { Play(_shown[0]); e.Handled = true; }
        }

        void SearchText_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(SearchText.Text) && !SearchBtn.IsMouseOver) CloseSearch();
        }

        void SearchClear_Click(object sender, RoutedEventArgs e)
        {
            SearchText.Text = "";
            Keyboard.Focus(SearchText);
        }

        // ---------------- "Set cover": every cover SteamGridDB has for the game, chosen with a click ----------------

        sealed class CoverChoice : INotifyPropertyChanged
        {
            public Covers.Choice Source;
            ImageSource _thumb; bool _busy;
            public ImageSource Thumb { get => _thumb; set { _thumb = value; Changed(nameof(Thumb)); } }
            public bool Official => Source?.Official == true;
            public bool Busy { get => _busy; set { _busy = value; Changed(nameof(Busy)); } }
            public event PropertyChangedEventHandler PropertyChanged;
            void Changed(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
        }

        Game _coverGame;
        CancellationTokenSource _coverCts;
        bool _coverSaving;

        async void ShowCovers(Game g)
        {
            EndTilt();
            CloseMenu();
            _coverGame = g;
            _coverCts?.Cancel();
            _coverCts = new CancellationTokenSource();
            var ct = _coverCts.Token;
            _coverSaving = false;
            CoverGameName.Text = g.Name;
            CoverChoices.ItemsSource = null;
            CoverScroller.ScrollToTop();
            CoverStatus.Visibility = Visibility.Visible;

            if (!_inCovers)
            {
                _inCovers = true;
                CoverLayer.Visibility = Visibility.Visible;
                double w = ActualWidth > 0 ? ActualWidth : Width;
                Slide(LibShift, 0, -w, true);
                Slide(CovShift, w, 0, true);
            }

            var key = Library.Data.Settings.SteamGridDbKey;
            CoverStatus.Text = "Looking for covers…";
            List<Covers.Choice> found;
            try { found = await Covers.ListChoices(g, key, ct); }
            catch (OperationCanceledException) { return; }
            catch { found = null; }
            if (ct.IsCancellationRequested) return;
            if (found == null) { CoverStatus.Text = "Couldn't reach SteamGridDB\nCheck your connection or your key"; return; }
            if (found.Count == 0)
            {
                CoverStatus.Text = string.IsNullOrWhiteSpace(key) ? "Add your SteamGridDB API key in Settings to choose a cover"
                                                                  : "SteamGridDB has no covers for this game";
                return;
            }

            CoverStatus.Visibility = Visibility.Collapsed;
            var items = found.Select(f => new CoverChoice { Source = f }).ToList();
            CoverChoices.ItemsSource = items;

            // thumbnails: a few at a time, in order
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            int px = (int)Math.Ceiling(132 * scale);
            using var gate = new SemaphoreSlim(4);
            var tasks = items.Select(async it =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var bytes = await Covers.Download(it.Source.ThumbUrl, ct);
                    var bmp = await Task.Run(() =>
                    {
                        var b = new BitmapImage();
                        b.BeginInit();
                        b.CacheOption = BitmapCacheOption.OnLoad;
                        b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                        b.DecodePixelWidth = px;
                        b.StreamSource = new MemoryStream(bytes);
                        b.EndInit();
                        b.Freeze();
                        return b;
                    }, ct);
                    if (!ct.IsCancellationRequested) it.Thumb = bmp;
                }
                catch { }
                finally { gate.Release(); }
            }).ToList();
            try { await Task.WhenAll(tasks); } catch { }
        }

        async void CoverChoice_Click(object sender, RoutedEventArgs e)
        {
            if (_coverSaving || (sender as FrameworkElement)?.DataContext is not CoverChoice choice || _coverGame == null) return;
            _coverSaving = true;
            choice.Busy = true;
            var g = _coverGame;
            var ct = _coverCts?.Token ?? CancellationToken.None;
            try
            {
                var path = await Covers.SaveChoice(g, choice.Source.Url, ct);
                var old = g.CustomCover ? g.CoverPath : null;
                g.NoCoverFound = false;
                g.CustomCover = true;
                g.CoverPath = path;
                Library.Save();
                if (old != null && !string.Equals(old, path, StringComparison.OrdinalIgnoreCase))
                    try { File.Delete(old); } catch { }
                CloseCovers(true);
            }
            catch (OperationCanceledException) { }
            catch
            {
                choice.Busy = false;
                CoverStatus.Text = "Download failed, try another cover";
            }
            finally { _coverSaving = false; }
        }

        void CoverBack_Click(object sender, RoutedEventArgs e) => CloseCovers(true);

        void CloseCovers(bool animated)
        {
            if (!_inCovers) return;
            _inCovers = false;
            _coverCts?.Cancel();
            double w = ActualWidth > 0 ? ActualWidth : Width;
            Slide(LibShift, -w, 0, animated);
            Slide(CovShift, 0, w, animated, () =>
            {
                if (_inCovers) return;
                CoverLayer.Visibility = Visibility.Collapsed;
                CoverChoices.ItemsSource = null;   // frees the thumbnails
            });
        }

        // ---------------- in-panel menus (Popup: the panel stays active, a click outside closes it) ----------------

        Popup _menu;
        DateTime _menuClosedAt;

        // Menus are placed by hand inside the panel (popup relative to the window):
        // above a bar button, right-aligned to it, or at the mouse, flipped left/up when it would leave the panel.
        void ShowMenu(List<MenuEntry> items, FrameworkElement anchor, Point? mouse = null)
        {
            CloseMenu();
            var content = MenuFlyout.Build(items, entry => { CloseMenu(); entry.Act?.Invoke(); });
            var popup = new Popup
            {
                Child = content, AllowsTransparency = true, StaysOpen = false, PopupAnimation = PopupAnimation.None,
                PlacementTarget = this, Placement = PlacementMode.Relative
            };
            bool above = mouse == null;
            void Place()
            {
                var m = content.Margin;                       // transparent room for the shadow
                double w = content.ActualWidth > 0 ? content.ActualWidth : content.DesiredSize.Width - m.Left - m.Right;
                double h = content.ActualHeight > 0 ? content.ActualHeight : content.DesiredSize.Height - m.Top - m.Bottom;
                double x, y;                                  // top-left of the visible menu, in panel coordinates
                if (mouse is Point pt)
                {
                    x = pt.X + 2; y = pt.Y + 2;
                    if (x + w > ActualWidth - 6) x = pt.X - 2 - w;
                    if (y + h > ActualHeight - 6) { y = pt.Y - 2 - h; above = true; }
                }
                else
                {
                    var r = anchor.TransformToVisual(this).TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
                    x = r.Right - w;
                    y = r.Top - 4 - h;
                }
                x = Math.Max(6, Math.Min(x, ActualWidth - 6 - w));
                y = Math.Max(6, y);
                popup.HorizontalOffset = x - m.Left;
                popup.VerticalOffset = y - m.Top;
            }
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Place();
            popup.Opened += (s, e) => { Log.W("Menu opened"); content.UpdateLayout(); Place(); };
            popup.Closed += (s, e) => { Log.W("Menu closed"); if (_menu == popup) _menu = null; _menuClosedAt = DateTime.Now; };
            _menu = popup;
            popup.IsOpen = true;
            MenuFlyout.AnimateIn(content, above);
        }

        void CloseMenu()
        {
            if (_menu == null) return;
            var m = _menu;
            _menu = null;
            m.IsOpen = false;
        }

        void Tile_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is Game g) Play(g);
        }

        void Play(Game g)
        {
            try
            {
                HidePanel();
                Library.Launch(g);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not start \"{g.Name}\".\n\n{ex.Message}", "Game Deck", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        void Tile_RightClick(object sender, MouseButtonEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is not Game g) return;
            e.Handled = true;
            var hidden = Library.Data.Hidden.Contains(g.Id);
            var items = new List<MenuEntry>
            {
                new MenuEntry { Text = "Play", Glyph = "\uE768", Act = () => Play(g) },
                new MenuEntry { Text = g.IsFavorite ? "Remove from favorites" : "Add to favorites", Glyph = g.IsFavorite ? "\uE735" : "\uE734", Act = () => Library.ToggleFavorite(g) },
                new MenuEntry { Text = "Open install folder", Glyph = "\uE838",
                                Enabled = !string.IsNullOrEmpty(g.InstallDir) && Directory.Exists(g.InstallDir),
                                Act = () => { HidePanel(); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{g.InstallDir}\"")); } },
                new MenuEntry { Text = "Set cover", Glyph = "\uE8B9", Act = () => ShowCovers(g) },
                null,
                new MenuEntry { Text = hidden ? "Show in library" : "Hide from library", Glyph = hidden ? "\uE7B3" : "\uED1A", Act = () => Library.ToggleHidden(g) }
            };
            if (g.Manual) items.Add(new MenuEntry { Text = "Remove", Glyph = "\uE74D", Act = () => Library.Remove(g) });
            ShowMenu(items, null, e.GetPosition(this));
        }

        // ---------------- hover: the cover tilts in 3D toward the mouse (see DCompTilt) ----------------

        Button _tiltTile;          // tile under the mouse, or just left and easing back
        bool _tiltOver;            // the mouse is on it
        Vector _tiltTarget, _tiltNow;
        double _zoomNow = 1, _alphaNow;
        bool _tiltHooked;
        TimeSpan _tiltLast;
        DCompTilt _t3d;
        bool _dcompFailed;
        int _dcompErrors;

        // Made by the Windows compositor (no CPU per frame). If it can't be used here, the cover only zooms.
        DCompTilt TiltRenderer()
        {
            if (_t3d != null && !_t3d.Broken) return _t3d;
            // after an error (e.g. the graphics driver restarted) it is made again, at most 3 times
            if (_t3d != null) { _t3d.Dispose(); _t3d = null; if (++_dcompErrors >= 3) _dcompFailed = true; }
            if (_dcompFailed) return null;
            try
            {
                var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                _t3d = new DCompTilt(this, GridHost);
                if (Log.Enabled) Log.W($"Tilt: compositor ready in {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0} ms");
                Log.Mem("after compositor start");
            }
            catch (Exception ex) { Log.W("DirectComposition not available: " + ex.Message); _dcompFailed = true; }
            return _t3d;
        }

        // The compositor's graphics device holds memory: it is let go a while after the panel closes
        // and made again at the next hover
        public void ReleaseTilt()
        {
            if (_t3d == null || IsVisible) return;
            EndTilt();
            _t3d.Dispose();
            _t3d = null;
        }

        // A cover that arrives after its tile is on screen fades in instead of popping.
        // Recycled tiles showing another (already cached) game are not animated.
        void Cover_TargetUpdated(object sender, DataTransferEventArgs e)
        {
            if (sender is not Image img) return;
            bool sameGame = ReferenceEquals(img.Tag, img.DataContext);
            if (Log.Enabled) Log.W($"Cover updated {(img.DataContext as Game)?.Name} source={(img.Source != null)} sameGame={sameGame}");
            img.Tag = img.DataContext;
            if (sameGame && img.Source != null && IsVisible)
                img.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            else
            {
                img.BeginAnimation(OpacityProperty, null);
                img.Opacity = 1;
            }
        }

        void Tile_MouseEnter(object sender, MouseEventArgs e)
        {
            if (sender is not Button b || b.Content is not FrameworkElement content) return;
            var r = TiltRenderer();
            if (Log.Enabled) Log.W($"Hover enter {(b.DataContext as Game)?.Name} renderer={(r != null)} same={_tiltTile == b}");
            if (r == null) return;   // no 3D here: the template zoom alone
            if (_tiltTile != b)
            {
                r.End();
                _tiltTile = b;
                _tiltNow = new Vector();
                _zoomNow = 1;
                _alphaNow = 0;
                r.Begin(content, content);
            }
            _tiltOver = true;
            _tiltTarget = TiltVector(b, e);
            HookTilt();
        }

        // the per-frame loop runs only while something is moving: a still mouse costs nothing
        void HookTilt()
        {
            if (_tiltHooked) return;
            _tiltLast = TimeSpan.Zero;
            CompositionTarget.Rendering += TiltFrame;
            _tiltHooked = true;
        }

        void UnhookTilt()
        {
            if (!_tiltHooked) return;
            CompositionTarget.Rendering -= TiltFrame;
            _tiltHooked = false;
        }

        void Tile_MouseMove(object sender, MouseEventArgs e)
        {
            if (sender != _tiltTile || !_tiltOver) return;
            var t = TiltVector((Button)sender, e);
            if ((t - _tiltTarget).Length < 0.002) return;
            _tiltTarget = t;
            HookTilt();
        }

        void Tile_MouseLeave(object sender, MouseEventArgs e)
        {
            if (sender != _tiltTile) return;
            _tiltOver = false;   // eases back flat, then the tile shows again
            HookTilt();
        }

        // Mouse position on the tile mapped to -1..1 on both axes
        static Vector TiltVector(Button b, MouseEventArgs e)
        {
            var pt = e.GetPosition(b);
            double w = Math.Max(1, b.ActualWidth), h = Math.Max(1, b.ActualHeight);
            return new Vector(Math.Clamp(pt.X / w * 2 - 1, -1, 1), Math.Clamp(pt.Y / h * 2 - 1, -1, 1));
        }

        // Eases toward the mouse every frame, only while a tile is hovered or settling back
        void TiltFrame(object sender, EventArgs e)
        {
            if (_tiltTile == null || _t3d == null || !_t3d.Active) { UnhookTilt(); return; }
            // time-based easing: same feel at 60, 120 or 144 Hz
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (now == _tiltLast) return;
            double dt = _tiltLast == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((now - _tiltLast).TotalSeconds, 0, 0.05);
            _tiltLast = now;
            var target = _tiltOver ? _tiltTarget : new Vector();
            double zoomTarget = _tiltOver ? DCompTilt.HoverZoom : 1, alphaTarget = _tiltOver ? 1 : 0;
            _tiltNow += (target - _tiltNow) * (1 - Math.Exp(-dt * 13));
            _zoomNow += (zoomTarget - _zoomNow) * (1 - Math.Exp(-dt * 16));
            _alphaNow += (alphaTarget - _alphaNow) * (1 - Math.Exp(-dt * 14));
            bool settled = (target - _tiltNow).Length < 0.003 && Math.Abs(zoomTarget - _zoomNow) < 0.0005 && Math.Abs(alphaTarget - _alphaNow) < 0.003;
            if (settled) { _tiltNow = target; _zoomNow = zoomTarget; _alphaNow = alphaTarget; }
            _t3d.Update(_tiltNow, _zoomNow, _alphaNow);
            if (!settled) return;
            if (_tiltOver) UnhookTilt();   // at rest under a still mouse: no more frames until it moves
            else EndTilt();
        }

        void EndTilt()
        {
            UnhookTilt();
            _t3d?.End();
            _tiltTile = null;
            _tiltOver = false;
        }

        // ---------------- smooth row-snapped scrolling ----------------

        const double RowHeight = 228;
        ScrollViewer _scrollerCache;
        double _targetOffset;
        int _wheelAccum;

        ScrollViewer Scroller
        {
            get
            {
                if (_scrollerCache == null)
                {
                    Games.ApplyTemplate();
                    _scrollerCache = Games.Template.FindName("PART_Scroller", Games) as ScrollViewer;
                }
                return _scrollerCache;
            }
        }

        public static readonly DependencyProperty AnimatedOffsetProperty = DependencyProperty.Register(
            nameof(AnimatedOffset), typeof(double), typeof(PanelWindow),
            new PropertyMetadata(0.0, (d, e) => ((PanelWindow)d).Scroller?.ScrollToVerticalOffset((double)e.NewValue)));

        public double AnimatedOffset
        {
            get => (double)GetValue(AnimatedOffsetProperty);
            set => SetValue(AnimatedOffsetProperty, value);
        }

        void ScrollTop()
        {
            BeginAnimation(AnimatedOffsetProperty, null);
            _targetOffset = 0;
            _wheelAccum = 0;
            Scroller?.ScrollToVerticalOffset(0);
        }

        void AnimateScrollTo(double target)
        {
            var sv = Scroller;
            if (sv == null) return;
            target = Math.Max(0, Math.Min(sv.ScrollableHeight, target));
            _targetOffset = target;
            BeginAnimation(AnimatedOffsetProperty, new DoubleAnimation(sv.VerticalOffset, target, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        void Games_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var sv = Scroller;
            if (sv == null) return;
            e.Handled = true;
            _wheelAccum += e.Delta;
            int steps = _wheelAccum / 120;
            if (steps == 0) return;
            _wheelAccum -= steps * 120;
            bool animating = Math.Abs(sv.VerticalOffset - _targetOffset) > 0.5;
            double baseRow = Math.Round((animating ? _targetOffset : sv.VerticalOffset) / RowHeight);
            AnimateScrollTo((baseRow - steps) * RowHeight);
        }

        // ---------------- settings page ----------------

        public void ShowSettings(bool animated)
        {
            EndTilt();
            if (_inSettings) return;
            _inSettings = true;
            LoadSettingsUi();
            SettingsScroller.ScrollToTop();
            SettingsLayer.Visibility = Visibility.Visible;
            double w = ActualWidth > 0 ? ActualWidth : Width;
            Slide(LibShift, 0, -w, animated);
            Slide(SetShift, w, 0, animated);
        }

        void ShowLibrary(bool animated)
        {
            if (!_inSettings) return;
            _inSettings = false;
            if (_keyOnEnter != Library.Data.Settings.SteamGridDbKey) _ = Library.FetchCoversAsync();
            Library.Save();
            double w = ActualWidth > 0 ? ActualWidth : Width;
            Slide(LibShift, -w, 0, animated);
            Slide(SetShift, 0, w, animated, () => { if (!_inSettings) SettingsLayer.Visibility = Visibility.Collapsed; });
        }

        static void Slide(TranslateTransform t, double from, double to, bool animated, Action done = null)
        {
            if (!animated)
            {
                t.BeginAnimation(TranslateTransform.XProperty, null);
                t.X = to;
                done?.Invoke();
                return;
            }
            var a = new DoubleAnimation(from, to, PageAnim) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            if (done != null) a.Completed += (s, e) => done();
            t.BeginAnimation(TranslateTransform.XProperty, a);
        }

        bool _loadingSettings;

        void LoadSettingsUi()
        {
            _loadingSettings = true;
            FillAbout();
            var st = Library.Data.Settings;
            _keyOnEnter = st.SteamGridDbKey;
            foreach (ComboBoxItem it in ThemeBox.Items)
                if ((string)it.Tag == (st.Theme ?? "System")) ThemeBox.SelectedItem = it;
            KeyBox.Password = st.SteamGridDbKey ?? "";
            KeyStatus.Text = "";
            HiddenToggle.IsChecked = st.ShowHidden;
            AddStatus.Text = "";
            _loadingSettings = false;
        }

        void Back_Click(object sender, RoutedEventArgs e) => ShowLibrary(true);

        // Windows 11 style expandable group: the body opens with a height animation, the chevron turns
        // About: version from the exe, build date written into it at compile time
        void FillAbout()
        {
            var asm = typeof(PanelWindow).Assembly;
            var v = asm.GetName().Version;
            AboutVersion.Text = $"Game Deck {v?.Major}.{v?.Minor}";
            var built = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                           .OfType<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildDate")?.Value;
            AboutBuild.Text = built != null ? "Built " + built : "";
        }

        void Expander_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button header || FindName((string)header.Tag) is not Border body) return;
            var chevron = (header.Content as DockPanel)?.Children.OfType<TextBlock>().FirstOrDefault(t => t.RenderTransform is RotateTransform);
            bool open = body.Visibility != Visibility.Visible || body.Tag as string == "closing";
            var d = TimeSpan.FromMilliseconds(220);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            chevron?.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(open ? 180 : 0, d) { EasingFunction = ease });
            double from = body.Visibility == Visibility.Visible ? body.ActualHeight : 0;
            body.Visibility = Visibility.Visible;
            body.Child.Measure(new Size(body.ActualWidth > 0 ? body.ActualWidth : SettingsScroller.ActualWidth - 32, double.PositiveInfinity));
            double full = body.Child.DesiredSize.Height;
            body.Tag = open ? "opening" : "closing";
            var anim = new DoubleAnimation(from, open ? full : 0, d) { EasingFunction = ease };
            anim.Completed += (s2, e2) =>
            {
                if (body.Tag as string == "closing") { body.Visibility = Visibility.Collapsed; body.Tag = null; }
                else if (body.Tag as string == "opening") { body.Tag = null; body.BeginAnimation(HeightProperty, null); body.Height = double.NaN; }
            };
            body.BeginAnimation(HeightProperty, anim);
            body.Child.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 1 : 0, d));
        }

        void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingSettings || ThemeBox.SelectedItem is not ComboBoxItem it) return;
            Library.Data.Settings.Theme = (string)it.Tag;
            Library.Save();
            Theme.Apply();
        }

        void KeyBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            Library.Data.Settings.SteamGridDbKey = (KeyBox.Password ?? "").Trim();
            KeyStatus.Text = "";
        }

        async void TestKey_Click(object sender, RoutedEventArgs e)
        {
            KeyStatus.Text = "Checking…";
            KeyStatus.Text = await Covers.TestKey(KeyBox.Password ?? "") ? "✓ Key is valid" : "✗ Invalid key or no connection";
        }

        async void RetryCovers_Click(object sender, RoutedEventArgs e)
        {
            foreach (var g in Library.Data.Games) g.NoCoverFound = false;
            _keyOnEnter = Library.Data.Settings.SteamGridDbKey;
            if (string.IsNullOrWhiteSpace(_keyOnEnter)) { KeyStatus.Text = "Add a key first"; return; }
            KeyStatus.Text = "Downloading covers…";
            await Library.FetchCoversAsync();
            KeyStatus.Text = "Done";
        }

        void KeyLink_Click(object sender, RoutedEventArgs e)
        {
            HidePanel();
            Process.Start(new ProcessStartInfo("https://www.steamgriddb.com/profile/preferences/api") { UseShellExecute = true });
        }

        void HiddenToggle_Click(object sender, RoutedEventArgs e)
        {
            Library.Data.Settings.ShowHidden = HiddenToggle.IsChecked == true;
            Library.Save();
            Library.NotifyChanged();
        }

        void Browse_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Programs and shortcuts|*.exe;*.lnk;*.url;*.bat;*.cmd|All files|*.*", DereferenceLinks = false };
            _modal = true;
            bool ok;
            try { ok = dlg.ShowDialog(this) == true; }
            finally { _modal = false; Activate(); }
            if (!ok) return;
            AddPath.Text = dlg.FileName;
            if (string.IsNullOrWhiteSpace(AddName.Text)) AddName.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
        }

        void AddGame_Click(object sender, RoutedEventArgs e)
        {
            var p = AddPath.Text.Trim().Trim('"');
            var name = AddName.Text.Trim();
            if (p.Length == 0 || name.Length == 0) { AddStatus.Text = "Enter a path and a name"; return; }
            Library.AddManual(new Game
            {
                Id = "manual:" + Guid.NewGuid().ToString("N"),
                Name = name,
                Store = "Manual",
                Launch = p,
                Args = string.IsNullOrWhiteSpace(AddArgs.Text) ? null : AddArgs.Text.Trim(),
                InstallDir = File.Exists(p) ? Path.GetDirectoryName(p) : null,
                Manual = true
            });
            AddPath.Text = AddName.Text = AddArgs.Text = "";
            AddStatus.Text = $"✓ {name} added";
        }


    }

    // Muted placeholder color for games without a cover, stable per name
    public class TileColorConverter : IValueConverter
    {
        static readonly Color[] Palette =
        {
            Color.FromRgb(0x6B,0x4E,0x3D), Color.FromRgb(0x2F,0x4F,0x6F), Color.FromRgb(0x5A,0x5F,0x3A), Color.FromRgb(0x3E,0x5C,0x66),
            Color.FromRgb(0x6A,0x3F,0x4E), Color.FromRgb(0x4B,0x44,0x70), Color.FromRgb(0x2E,0x5A,0x4C), Color.FromRgb(0x5C,0x4A,0x2E),
            Color.FromRgb(0x3D,0x4A,0x66), Color.FromRgb(0x55,0x3A,0x5E)
        };
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var s = value as string ?? "";
            int h = 17;
            foreach (var c in s) h = unchecked(h * 31 + c);
            var col = Palette[Math.Abs(h % Palette.Length)];
            var b = new LinearGradientBrush(col, Color.FromRgb((byte)(col.R * .6), (byte)(col.G * .6), (byte)(col.B * .6)), 90);
            b.Freeze();
            return b;
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
