using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameDeck
{
    // White store badges embedded in the exe (logos/*.png)
    public static class StoreIcons
    {
        static readonly Dictionary<string, ImageSource> Icons = new Dictionary<string, ImageSource>();

        static readonly Dictionary<string, string> Files = new Dictionary<string, string>
        {
            ["Steam"] = "steam", ["Xbox"] = "xbox", ["Epic"] = "epic", ["GOG"] = "gog",
            ["Ubisoft"] = "ubisoft", ["EA"] = "ea", ["Battle.net"] = "battlenet"
        };

        public static void Load()
        {
            foreach (var kv in Files)
            {
                try
                {
                    using var st = typeof(StoreIcons).Assembly.GetManifestResourceStream($"GameDeck.logos.{kv.Value}.png");
                    if (st == null) continue;
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = st;
                    bmp.EndInit();
                    bmp.Freeze();
                    Icons[kv.Key] = bmp;
                }
                catch { }
            }
            // Games added by hand: Windows "game" icon
            var manual = GlyphImage("\uE7FC");
            if (manual != null) Icons["Manual"] = manual;
        }

        public static ImageSource Get(string store) =>
            store != null && Icons.TryGetValue(store, out var i) ? i : null;

        // White glyph centred in a 24 px box, like the PNG logos
        static ImageSource GlyphImage(string glyph)
        {
            try
            {
                var ft = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                    16, Brushes.White, 1.0);
                var geo = ft.BuildGeometry(new Point(0, 0));
                if (geo.Bounds.IsEmpty) return null;
                var b = geo.Bounds;
                var centred = Geometry.Combine(geo, Geometry.Empty, GeometryCombineMode.Union,
                    new TranslateTransform(12 - (b.X + b.Width / 2), 12 - (b.Y + b.Height / 2)));
                var group = new DrawingGroup();
                group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
                group.Children.Add(new GeometryDrawing(Brushes.White, null, centred));
                var img = new DrawingImage(group);
                img.Freeze();
                return img;
            }
            catch { return null; }
        }
    }

    public class StoreIconConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => StoreIcons.Get(value as string);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
