using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;

namespace GameDeck
{
    // Follows the Windows accent color and light/dark mode (or the mode chosen in Settings)
    public static class Theme
    {
        public static bool IsDark { get; private set; } = true;
        public static event Action Changed;

        static ThemesDictionary _wpfUiTheme;
        static bool _wpfUiDark;                                     // the theme loaded in _wpfUiTheme
        static (bool Dark, Palette Accent, Color System)? _look;    // what the resources were last made for

        public static void Init()
        {
            var md = Application.Current.Resources.MergedDictionaries;
            _wpfUiDark = WantsDark();
            _wpfUiTheme = new ThemesDictionary { Theme = _wpfUiDark ? ApplicationTheme.Dark : ApplicationTheme.Light };
            md.Add(_wpfUiTheme);
            LoadControls(md);
            Apply();

            SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color ||
                    e.Category == UserPreferenceCategory.VisualStyle)
                    Application.Current?.Dispatcher.BeginInvoke(new Action(Apply));
            };
        }

        // The styles of the controls this app shows, in the order WPF-UI gives them. Its complete dictionary has some hundred
        // files more (calendars, grids, navigation…), all read at every start and searched for every element drawn.
        static readonly string[] Used =
        {
            "Resources/Variables", "Resources/Fonts", "Resources/Typography", "Resources/StaticColors", "Resources/Accent", "Resources/Palette",
            "Resources/DefaultContextMenu", "Resources/DefaultFocusVisualStyle", "Resources/DefaultTextBoxScrollViewerStyle",
            "Controls/Button/Button", "Controls/ComboBox/ComboBox", "Controls/ContextMenu/ContextMenu", "Controls/Menu/MenuItem",
            "Controls/PasswordBox/PasswordBox", "Controls/ProgressRing/ProgressRing", "Controls/ScrollBar/ScrollBar", "Controls/ScrollViewer/ScrollViewer",
            "Controls/Separator/Separator", "Controls/TextBlock/TextBlock", "Controls/TextBox/TextBox", "Controls/ToggleButton/ToggleButton",
            "Controls/ToggleSwitch/ToggleSwitch", "Controls/ToolTip/ToolTip"
        };

        static void LoadControls(System.Collections.ObjectModel.Collection<ResourceDictionary> to)
        {
            try
            {
                foreach (var d in Array.ConvertAll(Used, name => new ResourceDictionary { Source = new Uri($"pack://application:,,,/Wpf.Ui;component/{name}.xaml") }))
                    to.Add(d);
            }
            catch (Exception ex)      // another version of WPF-UI with other names: all of them
            {
                Log.W("WPF-UI styles: " + ex.Message);
                to.Add(new ControlsDictionary());
            }
        }

        static bool WantsDark()
        {
            var mode = Library.Data?.Settings.Theme ?? "System";
            return mode == "Dark" || (mode != "Light" && SystemUsesDark());
        }

        public static void Apply()
        {
            IsDark = WantsDark();
            var pal = AccentPalette();
            // Windows sends the same notification for many settings that have nothing to do with colors:
            // the resources are made again, and everything redrawn, only when the look is really different
            var look = (IsDark, pal, SystemAccent());
            if (!look.Equals(_look))
            {
                _look = look;
                ApplyResources(IsDark, pal);
            }
            Changed?.Invoke();
        }

        static Color SystemAccent()
        {
            try { return ApplicationAccentColorManager.GetColorizationColor(); }
            catch { return default; }
        }

        static void ApplyResources(bool dark, Palette pal)
        {
            var appTheme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;

            // WPF-UI control colors (menus, toggles, text boxes)
            if (dark != _wpfUiDark)
            {
                var md = Application.Current.Resources.MergedDictionaries;
                int i = md.IndexOf(_wpfUiTheme);
                var nd = new ThemesDictionary { Theme = appTheme };
                if (i >= 0) md[i] = nd; else md.Insert(0, nd);
                _wpfUiTheme = nd;
                _wpfUiDark = dark;
            }

            try { ApplicationAccentColorManager.Apply(pal.Base, appTheme, false, true); } catch { }

            // Our own brushes. Windows uses a lighter accent on dark and a darker one on light.
            Set("OL.Accent", dark ? pal.Light : pal.Dark);
            Set("OL.Text", dark ? Color.FromRgb(0xFF, 0xFF, 0xFF) : Color.FromRgb(0x1A, 0x1A, 0x1A));
            Set("OL.TextDim", dark ? Color.FromRgb(0xC5, 0xC5, 0xCB) : Color.FromRgb(0x5C, 0x5C, 0x63));
            Set("OL.Hover", dark ? Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
            Set("OL.Pressed", dark ? Color.FromArgb(0x0B, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x08, 0x00, 0x00, 0x00));
            Set("OL.Bar", dark ? Color.FromArgb(0x14, 0x00, 0x00, 0x00) : Color.FromArgb(0x08, 0x00, 0x00, 0x00));   // bottom bar: just a touch darker than the panel
            Set("OL.Divider", dark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x14, 0x00, 0x00, 0x00));
            Set("OL.Card", dark ? Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
            Set("OL.CardStroke", dark ? Color.FromArgb(0x19, 0x00, 0x00, 0x00) : Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
            Set("OL.MenuBg", dark ? Color.FromArgb(0xF7, 0x2C, 0x2C, 0x2C) : Color.FromArgb(0xFA, 0xF9, 0xF9, 0xF9));
            Set("OL.MenuStroke", dark ? Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x17, 0x00, 0x00, 0x00));
        }

        // Acrylic tint of the panel (ARGB)
        public static uint AcrylicTint => IsDark ? 0xA62C2C2Eu : 0xA6F3F3F3u;

        static void Set(string key, Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            Application.Current.Resources[key] = b;
        }

        static bool SystemUsesDark()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("AppsUseLightTheme") is int v ? v == 0 : true;
            }
            catch { return true; }
        }

        record struct Palette(Color Light, Color Base, Color Dark);

        // Windows keeps the shades of the accent color that Settings and the taskbar use in AccentPalette, from the lightest
        static Palette AccentPalette()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
                if (k?.GetValue("AccentPalette") is byte[] b && b.Length >= 28)
                {
                    Color C(int i) => Color.FromRgb(b[i * 4], b[i * 4 + 1], b[i * 4 + 2]);
                    return new Palette(C(1), C(3), C(4));
                }
            }
            catch { }
            Color basec;
            try { basec = ApplicationAccentColorManager.GetColorizationColor(); }
            catch { basec = Color.FromRgb(0x00, 0x78, 0xD4); }
            return new Palette(Mix(basec, Colors.White, .45), basec, Mix(basec, Colors.Black, .2));
        }

        static Color Mix(Color a, Color b, double t) =>
            Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }
}
