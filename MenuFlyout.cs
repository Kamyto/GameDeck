using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace GameDeck
{
    // One row of a menu; null in a list = separator
    public sealed class MenuEntry
    {
        public string Text;
        public string Glyph;          // Segoe Fluent Icons code point, optional
        public ImageSource Image;     // or a white picture (store logo), drawn in the text colour
        public Action Act;
        public bool Enabled = true;
        public bool Checkable;        // shows a check column (filter menu)
        public bool Checked;
    }

    // Windows 11 style menu: rounded, soft shadow, icons, hover, keyboard (arrows, Enter, Esc)
    public static class MenuFlyout
    {
        static Style _rowStyle;

        static Style RowStyle => _rowStyle ??= (Style)XamlReader.Parse(@"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>
  <Setter Property='Height' Value='34'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
  <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='Button'>
        <Border x:Name='B' Background='Transparent' CornerRadius='4' Padding='10,0,14,0'>
          <ContentPresenter VerticalAlignment='Center'/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource OL.Hover}'/></Trigger>
          <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource OL.Hover}'/></Trigger>
          <Trigger Property='IsPressed' Value='True'><Setter TargetName='B' Property='Background' Value='{DynamicResource OL.Pressed}'/></Trigger>
          <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");

        // Builds the menu content. pick is called with the chosen entry.
        public static FrameworkElement Build(IList<MenuEntry> items, Action<MenuEntry> pick)
        {
            var stack = new StackPanel();
            bool anyIcon = items.Any(i => i != null && (i.Glyph != null || i.Image != null || i.Checkable));
            foreach (var it in items)
            {
                if (it == null)
                {
                    var sep = new Border { Height = 1, Margin = new Thickness(-4, 4, -4, 4) };
                    sep.SetResourceReference(Border.BackgroundProperty, "OL.Divider");
                    stack.Children.Add(sep);
                    continue;
                }
                var row = new Grid();
                if (anyIcon)
                {
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                    if (it.Image != null)
                    {
                        // the logo is used as a mask, so it follows the theme like the glyphs
                        var logo = new Border { Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                                                OpacityMask = new ImageBrush(it.Image) { Stretch = Stretch.Uniform } };
                        logo.SetResourceReference(Border.BackgroundProperty, "OL.Text");
                        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
                        row.Children.Add(logo);
                    }
                    else
                    {
                    var glyph = it.Checkable ? (it.Checked ? "\uE73E" : "") : it.Glyph ?? "";
                    var icon = new TextBlock
                    {
                        Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    icon.SetResourceReference(TextBlock.ForegroundProperty, it.Checkable ? "OL.Accent" : "OL.Text");
                    row.Children.Add(icon);
                    }
                }
                row.ColumnDefinitions.Add(new ColumnDefinition());
                var text = new TextBlock { Text = it.Text, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
                                           TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 240 };
                text.SetResourceReference(TextBlock.ForegroundProperty, "OL.Text");
                Grid.SetColumn(text, anyIcon ? 1 : 0);
                row.Children.Add(text);

                var btn = new Button { Content = row, Style = RowStyle, IsEnabled = it.Enabled };
                var entry = it;
                btn.Click += (s, e) => pick(entry);
                stack.Children.Add(btn);
            }

            var box = new Border
            {
                Child = stack, Padding = new Thickness(4), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                MinWidth = 200, Margin = new Thickness(16, 10, 16, 22), // room for the shadow
                Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = 0.35, RenderingBias = RenderingBias.Performance }
            };
            box.SetResourceReference(Border.BackgroundProperty, "OL.MenuBg");
            box.SetResourceReference(Border.BorderBrushProperty, "OL.MenuStroke");
            TextElement.SetFontFamily(box, new FontFamily("Segoe UI Variable Text, Segoe UI"));
            TextOptions.SetTextRenderingMode(box, TextRenderingMode.Grayscale);

            // keyboard: arrows move between rows, Esc closes (handled by the host)
            box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Down || e.Key == Key.Up)
                {
                    (Keyboard.FocusedElement as UIElement)?.MoveFocus(new TraversalRequest(e.Key == Key.Down ? FocusNavigationDirection.Down : FocusNavigationDirection.Up));
                    e.Handled = true;
                }
            };
            return box;
        }

        // Entrance: fade + short slide
        public static void AnimateIn(FrameworkElement el, bool fromBelow)
        {
            var t = new TranslateTransform(0, fromBelow ? 8 : -8);
            el.RenderTransform = t;
            var d = TimeSpan.FromMilliseconds(150);
            t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, d) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, d));
        }
    }

    // Menu for the tray icon: its own small top-most window, closes when you click elsewhere
    public sealed class TrayMenuWindow : Window
    {
        bool _closing;

        public TrayMenuWindow(IList<MenuEntry> items)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            ShowActivated = true;
            UseLayoutRounding = true;
            // the action runs once this window is gone, so whatever it opens keeps the focus
            Content = MenuFlyout.Build(items, e => { CloseMenu(); if (e.Act != null) Dispatcher.BeginInvoke(e.Act, System.Windows.Threading.DispatcherPriority.Input); });
            Deactivated += (s, e) => CloseMenu();
            PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) CloseMenu(); };
        }

        // Opens above-left of the mouse, like the Windows tray menus, kept inside the work area of the
        // monitor under the mouse. Placed in physical pixels: right size and place with any DPI mix.
        public void ShowAtCursor()
        {
            var m = System.Windows.Forms.Control.MousePosition;              // physical pixels
            var wa = System.Windows.Forms.Screen.FromPoint(m).WorkingArea;  // physical pixels
            double s0 = Native.DpiScaleAt(m.X, m.Y);
            Opacity = 0;
            Left = (wa.Left + wa.Width / 2) / s0;    // first shown on that monitor, so it is laid out at its DPI
            Top = (wa.Top + wa.Height / 2) / s0;
            Show();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            for (int pass = 0; pass < 2; pass++)    // a second pass if moving it changed its DPI
            {
                UpdateLayout();
                double s = VisualTreeHelper.GetDpi(this).DpiScaleX;
                int w = (int)Math.Ceiling(ActualWidth * s), h = (int)Math.Ceiling(ActualHeight * s);
                int x = Math.Max(wa.Left, Math.Min(m.X - w + (int)(16 * s), wa.Right - w));
                int y = Math.Max(wa.Top, Math.Min(m.Y - h + (int)(10 * s), wa.Bottom - h));
                Native.MoveWindow(hwnd, x, y);
            }
            Opacity = 1;
            Activate();
            if (Content is FrameworkElement fe)
            {
                MenuFlyout.AnimateIn(fe, true);
                fe.Focus();
            }
        }

        void CloseMenu()
        {
            if (_closing) return;
            _closing = true;
            Close();
        }
    }
}
