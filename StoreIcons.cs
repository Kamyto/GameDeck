using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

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
                    Icons[kv.Key] = ThumbCache.Decode(st);
                }
                catch { }
            }
            // Games added by hand
            Icons["Manual"] = PlusImage();
        }

        public static ImageSource Get(string store) =>
            store != null && Icons.TryGetValue(store, out var i) ? i : null;

        // White disc with a plus cut out of it, in a 24 px box like the PNG logos
        static ImageSource PlusImage()
        {
            var disc = Geometry.Parse("F0 M12,1 A11,11 0 1 0 12,23 A11,11 0 1 0 12,1 Z " +
                                      "M10.5,6.2 H13.5 V10.5 H17.8 V13.5 H13.5 V17.8 H10.5 V13.5 H6.2 V10.5 H10.5 Z");
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));
            group.Children.Add(new GeometryDrawing(Brushes.White, null, disc));
            var img = new DrawingImage(group);
            img.Freeze();
            return img;
        }
    }

    public class StoreIconConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => StoreIcons.Get(value as string);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
