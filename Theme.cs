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

        public static void Init()
        {
            var md = Application.Current.Resources.MergedDictionaries;
            _wpfUiTheme = new ThemesDictionary { Theme = ApplicationTheme.Dark };
            md.Add(_wpfUiTheme);
            md.Add(new ControlsDictionary());
            Apply();

            SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color ||
                    e.Category == UserPreferenceCategory.VisualStyle)
                    Application.Current.Dispatcher.BeginInvoke(new Action(Apply));
            };
        }

        public static void Apply()
        {
            var mode = Library.Data?.Settings.Theme ?? "System";
            bool dark = mode == "Dark" || (mode != "Light" && SystemUsesDark());
            IsDark = dark;
            var appTheme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;

            // WPF-UI control colors (menus, toggles, text boxes)
            var md = Application.Current.Resources.MergedDictionaries;
            int i = md.IndexOf(_wpfUiTheme);
            var nd = new ThemesDictionary { Theme = appTheme };
            if (i >= 0) md[i] = nd; else md.Insert(0, nd);
            _wpfUiTheme = nd;

            var pal = AccentPalette();
            try { ApplicationAccentColorManager.Apply(pal.Base, appTheme, false, true); } catch { }

            // Our own brushes. Windows uses a lighter accent on dark and a darker one on light.
            Set("OL.Accent", dark ? pal.Light2 : pal.Dark1);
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

            Changed?.Invoke();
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

        public struct Palette { public Color Light3, Light2, Light1, Base, Dark1, Dark2, Dark3; }

        // Windows stores the full accent palette (the shades Settings and the taskbar use) in AccentPalette
        static Palette AccentPalette()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
                if (k?.GetValue("AccentPalette") is byte[] b && b.Length >= 28)
                {
                    Color C(int i) => Color.FromRgb(b[i * 4], b[i * 4 + 1], b[i * 4 + 2]);
                    return new Palette { Light3 = C(0), Light2 = C(1), Light1 = C(2), Base = C(3), Dark1 = C(4), Dark2 = C(5), Dark3 = C(6) };
                }
            }
            catch { }
            Color basec;
            try { basec = ApplicationAccentColorManager.GetColorizationColor(); }
            catch { basec = Color.FromRgb(0x00, 0x78, 0xD4); }
            return new Palette
            {
                Base = basec,
                Light1 = Mix(basec, Colors.White, .25), Light2 = Mix(basec, Colors.White, .45), Light3 = Mix(basec, Colors.White, .65),
                Dark1 = Mix(basec, Colors.Black, .2), Dark2 = Mix(basec, Colors.Black, .4), Dark3 = Mix(basec, Colors.Black, .6)
            };
        }

        static Color Mix(Color a, Color b, double t) =>
            Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }
}
