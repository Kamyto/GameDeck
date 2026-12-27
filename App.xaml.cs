using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Windows;

namespace GameDeck
{
    // Tray-only app: left click opens the panel, right click shows a Windows 11 style menu
    public partial class App : Application
    {
        Mutex _mutex;                     // held as long as the app runs
        EventWaitHandle _showEvent;
        static System.Windows.Forms.NotifyIcon _tray;
        static PanelWindow _panel;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // An unexpected error is written to crash.log in the data folder; the app keeps running
            DispatcherUnhandledException += (s, ev) =>
            {
                WriteCrash(ev.Exception);
                ev.Handled = true;
                if (_tray == null) Shutdown(1);   // failed while starting: with no icon it would stay open, invisible and out of reach
            };
            AppDomain.CurrentDomain.UnhandledException += (s, ev) => WriteCrash(ev.ExceptionObject as Exception);
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, ev) => { WriteCrash(ev.Exception); ev.SetObserved(); };

            Log.Init(e.Args);

            // Single instance: launching it again opens the panel of the running one
            // (a debug copy is a separate instance, so it can be tested beside the normal app)
            var folder = new string(AppContext.BaseDirectory.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            var tag = Log.Enabled ? "_Debug_" + folder[Math.Max(0, folder.Length - 80)..] : "";
            _mutex = new Mutex(true, "GameDeck_SingleInstance" + tag, out bool first);
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "GameDeck_Show" + tag);
            if (!first) { _showEvent.Set(); Shutdown(); return; }
            Log.Start();

            // Animations run at the monitor's refresh rate (WPF defaults to 60 fps)
            try
            {
                int hz = Native.RefreshRate();
                if (hz > 60)
                    System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                        typeof(System.Windows.Media.Animation.Timeline), new FrameworkPropertyMetadata { DefaultValue = (int?)Math.Min(hz, 240) });
            }
            catch { /* keep WPF's default */ }

            ThumbCache.DeviceScale = Native.PrimaryDpiScale();
            Log.W($"Startup: primary DPI scale {ThumbCache.DeviceScale:0.00}");
            ThumbCache.Init(Dispatcher);
            Library.Load();
            Theme.Init();
            StoreIcons.Load();
            _panel = new PanelWindow();
            SetupTray();
            _panel.Warmup();
            Log.Mem("after warmup");
            ScheduleTrim();   // once the start-up work is done, unused memory goes back to Windows
            Library.PreloadThumbs();

            Library.ScanStateChanged += UpdateTrayText;
            Library.Changed += UpdateTrayText;
            // a scan that ends with the panel closed (like the one after startup) leaves memory to give back too
            Library.ScanStateChanged += () => { if (!Library.Scanning && !_panel.IsVisible) ScheduleTrim(); };
            UpdateTrayText();
            Library.WatchSteam();
            // The saved library is shown at once; the full store scan runs
            // a minute after startup so it doesn't compete with Windows starting up.
            // First run (nothing saved yet): scan right away.
            if (Library.Data.Games.Count == 0) _ = Library.ScanAsync();
            else
            {
                var delay = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
                delay.Tick += async (s, a) =>
                {
                    delay.Stop();
                    if ((DateTime.Now - Library.LastScan).TotalMinutes > 5) await Library.ScanAsync(); // skip if you already rescanned
                };
                delay.Start();
            }

            if (Log.Enabled) _panel.ShowPanel();   // test build: open the panel at once

            new Thread(() =>
            {
                while (true)
                {
                    _showEvent.WaitOne();
                    Dispatcher.BeginInvoke(new Action(() => _panel.ShowPanel()));
                }
            }) { IsBackground = true }.Start();
        }

        void SetupTray()
        {
            _tray = new System.Windows.Forms.NotifyIcon { Text = "Game Deck", Visible = true, Icon = LoadTrayIcon() };
            Theme.Changed += RefreshTrayIcon;   // the Windows light/dark switch also changes the taskbar
            _tray.MouseUp += (s, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Left) _panel.Toggle();
                else if (e.Button == System.Windows.Forms.MouseButtons.Right) ShowTrayMenu();
            };
        }

        // ---- memory: after the panel has been closed for a while, unused memory goes back to Windows ----
        static System.Windows.Threading.DispatcherTimer _trim;

        public static void ScheduleTrim()
        {
            _trim ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(20), System.Windows.Threading.DispatcherPriority.Background, TrimNow, Current.Dispatcher);
            _trim.Stop();
            _trim.Start();
        }

        public static void CancelTrim() => _trim?.Stop();

        static void TrimNow(object sender, EventArgs e)
        {
            _trim.Stop();
            if (Library.Scanning) { _trim.Start(); return; }
            Log.Mem("before trim");
            _panel?.ReleaseTilt();
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Native.TrimWorkingSet();
            Log.Mem("after trim");
        }

        static void WriteCrash(Exception ex)
        {
            if (ex == null) return;
            Log.W("CRASH " + ex);
            try
            {
                // an error that repeats (it could be at every frame) is written once a minute, and the file doesn't grow forever
                var text = ex.ToString();
                if (text == _lastCrash && Environment.TickCount64 - _lastCrashAt < 60000) return;
                _lastCrash = text;
                _lastCrashAt = Environment.TickCount64;
                var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameDeck");
                System.IO.Directory.CreateDirectory(dir);
                var file = new System.IO.FileInfo(System.IO.Path.Combine(dir, "crash.log"));
                if (file.Exists && file.Length > 1000000) System.IO.File.Move(file.FullName, System.IO.Path.Combine(dir, "crash.old.log"), true);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "crash.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}\n\n");
            }
            catch { }
        }
        static string _lastCrash;
        static long _lastCrashAt;

        static async void LaunchFromTray(Game g)
        {
            try { await Library.LaunchAsync(g); }
            catch (Exception ex) { MessageBox.Show($"Could not start \"{g.Name}\".\n\n{ex.Message}", "Game Deck", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        static TrayMenuWindow _trayMenu;

        // Windows 11 style menu in its own small window: it closes when you click elsewhere
        static void ShowTrayMenu()
        {
            _panel.HidePanel(false);
            _trayMenu?.Close();
            // the 5 most recent games (same order as the library), then Quit
            var items = new List<MenuEntry>();
            foreach (var g in Library.Ordered(Library.Visible()).Take(5))
            {
                var game = g;
                items.Add(new MenuEntry { Text = game.Name, Image = StoreIcons.Get(game.Store), Act = () => LaunchFromTray(game) });
            }
            if (items.Count == 0) items.Add(new MenuEntry { Text = "No games yet", Enabled = false });
            items.Add(null);
            items.Add(new MenuEntry { Text = "Quit", Glyph = "\uE8BB", Act = ExitApp });
            _trayMenu = new TrayMenuWindow(items);
            _trayMenu.Closed += (s, e) => { if (_trayMenu == s) _trayMenu = null; };
            _trayMenu.ShowAtCursor();
        }

        // White symbol on a dark taskbar, black on a light one (the blue dot stays)
        static System.Drawing.Icon LoadTrayIcon()
        {
            try
            {
                _trayLook = TrayLook();
                string name = _trayLook.Light ? "GameDeck.tray-light.ico" : "GameDeck.tray-dark.ico";
                using var st = typeof(App).Assembly.GetManifestResourceStream(name);
                return new System.Drawing.Icon(st, _trayLook.Size);
            }
            catch { return System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath); }
        }

        static bool TaskbarIsLight()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("SystemUsesLightTheme") is int v && v == 1;
            }
            catch { return false; }
        }

        static (bool Light, System.Drawing.Size Size) _trayLook;   // what the icon on the taskbar was loaded for
        static (bool Light, System.Drawing.Size Size) TrayLook() => (TaskbarIsLight(), System.Windows.Forms.SystemInformation.SmallIconSize);

        static void RefreshTrayIcon()
        {
            if (_tray == null || _trayLook == TrayLook()) return;
            var old = _tray.Icon;
            _tray.Icon = LoadTrayIcon();
            old?.Dispose();
        }

        static void UpdateTrayText()
        {
            if (_tray == null) return;
            int n = 0;
            foreach (var _ in Library.Visible()) n++;
            var t = Library.Scanning ? "Game Deck – scanning…" : $"Game Deck – {n} games";
            _tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
        }

        public static void ExitApp()
        {
            Library.Save();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            Current.Shutdown();
        }
    }
}
