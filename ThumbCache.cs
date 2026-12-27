using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GameDeck
{
    // Decodes covers off the UI thread at the exact pixel size of a tile, and prepares the
    // frosted-glass disc behind the store logo from the same pixels (blur + saturation + dark tint).
    // Nothing is blurred at render time, so scrolling stays light.
    public static class ThumbCache
    {
        public static double DeviceScale = 1.5;                       // device pixels per DIP
        static int PixelWidth => (int)Math.Ceiling(TileW * DeviceScale);   // exact on-screen size: less memory per cover
        public const int MaxEntries = 150;                            // ~30 MB at 150 %

        // Tile geometry in DIP (must match PanelWindow.xaml)
        const double TileW = 140, TileH = 210;
        const double DiscSize = 34, DiscCenterX = TileW - 22, DiscCenterY = TileH - 22;
        const double BlurDip = 8, Saturation = 1.3, Tint = 0.38, RimAlpha = 0.10;

        sealed class Entry { public BitmapSource Thumb, Chip; public LinkedListNode<string> Node; }   // Node: its place in Order

        static readonly Dictionary<string, Entry> Cache = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        static readonly LinkedList<string> Order = new LinkedList<string>();   // least recently used first, for eviction
        static readonly HashSet<string> Pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Covers the grid needs now go first; preloading fills the cache in the background
        static readonly LinkedList<string> HighQ = new LinkedList<string>(), LowQ = new LinkedList<string>();
        static int _workers;
        const int MaxWorkers = 2;
        static Dispatcher _ui;

        public static void Init(Dispatcher ui) => _ui = ui;

        public static BitmapSource TryGet(string path) => Get(path)?.Thumb;
        public static BitmapSource TryGetChip(string path) => Get(path)?.Chip;

        static Entry Get(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            lock (Cache)
            {
                if (!Cache.TryGetValue(path, out var e)) { if (Log.Enabled) Log.W($"Thumb MISS {Path.GetFileName(path)}"); return null; }
                // most recently used goes to the end, so eviction drops covers not seen for a while
                if (e.Node != Order.Last) { Order.Remove(e.Node); Order.AddLast(e.Node); }
                return e;
            }
        }

        public static void Invalidate(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            lock (Cache) { if (Cache.Remove(path, out var e)) Order.Remove(e.Node); }
        }

        // New covers are decoded for the new scale; covers already in memory are kept (no reload, no flash)
        public static void SetDpiScale(double scale)
        {
            if (Math.Abs(scale - DeviceScale) < 0.01) return;
            if (Log.Enabled) Log.W($"ThumbCache: DPI scale {DeviceScale:0.00} -> {scale:0.00}");
            DeviceScale = scale;
        }

        // The icon on the tile of an app without a cover (72 px): small and only a few, so read at once
        public static BitmapSource LoadIcon(string path)
        {
            try { return string.IsNullOrEmpty(path) || !File.Exists(path) ? null : Decode(path, (int)Math.Ceiling(72 * DeviceScale)); }
            catch { return null; }
        }

        public static void Preload(IEnumerable<string> paths)
        {
            foreach (var p in paths) Request(p, urgent: false);
        }

        public static void Request(string path) => Request(path, urgent: true);

        static void Request(string path, bool urgent)
        {
            if (string.IsNullOrEmpty(path) || _ui == null) return;
            lock (Cache)
            {
                if (Cache.ContainsKey(path)) return;
                if (Pending.Contains(path))
                {
                    // already queued for preloading: move it to the front
                    if (urgent && LowQ.Remove(path)) HighQ.AddLast(path);
                    return;
                }
                Pending.Add(path);
                (urgent ? HighQ : LowQ).AddLast(path);
                if (Log.Enabled) Log.W($"Thumb queue {(urgent ? "HIGH" : "low ")} {Path.GetFileName(path)} (high {HighQ.Count}, low {LowQ.Count})");
                if (_workers >= MaxWorkers) return;
                _workers++;
            }
            Task.Run(Work);
        }

        // The file is read while decoding and closed right after. BitmapImage holds on to its source stream for as long
        // as it lives: with the file loaded in memory, every cover also kept its whole compressed file there.
        static BitmapImage Decode(string path, int width)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Decode(file, width);
        }

        // The same for a picture already in memory. (A closed BufferedStream lets go of what it reads, a MemoryStream doesn't)
        public static BitmapImage Decode(byte[] picture, int width)
        {
            using var data = new BufferedStream(new MemoryStream(picture));
            return Decode(data, width);
        }

        public static BitmapImage Decode(Stream data, int width = 0)       // 0: its own size
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bi.StreamSource = data;
            bi.DecodePixelWidth = width;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }

        static void Work()
        {
            while (true)
            {
                string path;
                bool preload;
                lock (Cache)
                {
                    var q = HighQ.First != null ? HighQ : LowQ.First != null ? LowQ : null;
                    if (q == null) { _workers--; return; }
                    preload = q == LowQ;
                    path = q.First.Value;
                    q.RemoveFirst();
                }

                Entry entry = null;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var t = Thread.CurrentThread;
                var prio = t.Priority;
                try
                {
                    if (preload) t.Priority = ThreadPriority.BelowNormal;   // covers nobody is waiting for give way to everything else
                    if (File.Exists(path))
                    {
                        var bi = Decode(path, PixelWidth);
                        entry = new Entry { Thumb = bi };
                        try { entry.Chip = MakeChip(bi); } catch { }
                    }
                }
                catch { }
                finally { if (preload) t.Priority = prio; }

                lock (Cache)
                {
                    Pending.Remove(path);
                    if (entry != null)
                    {
                        if (Cache.Remove(path, out var previous)) Order.Remove(previous.Node);
                        // drop the least recently used covers when the cache is full
                        while (Cache.Count >= MaxEntries && Order.First != null)
                        {
                            if (Log.Enabled) Log.W($"Thumb evict {Path.GetFileName(Order.First.Value)}");
                            Cache.Remove(Order.First.Value);
                            Order.RemoveFirst();
                        }
                        entry.Node = Order.AddLast(path);
                        Cache[path] = entry;
                    }
                }
                if (Log.Enabled) Log.W($"Thumb decoded {Path.GetFileName(path)} in {sw.ElapsedMilliseconds} ms ok={entry != null}");
                if (entry != null)
                {
                    var p = path;
                    // Normal priority: delivered even while the grid is scrolling
                    _ = _ui.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                    {
                        foreach (var g in Library.Data.Games.Where(x => string.Equals(x.CoverPath, p, StringComparison.OrdinalIgnoreCase)))
                            g.RaiseThumbChanged();
                    }));
                }
            }
        }

        // ---------- frosted disc ----------

        static BitmapSource MakeChip(BitmapSource thumb)
        {
            var src = thumb.Format == PixelFormats.Bgra32 ? thumb : new FormatConvertedBitmap(thumb, PixelFormats.Bgra32, null, 0);
            int tw = src.PixelWidth, th = src.PixelHeight;

            double scale = DeviceScale;                        // device pixels per DIP

            // Part of the thumb that is visible in the tile (UniformToFill, centred)
            double visW = tw, visH = th;
            if (tw / (double)th > TileW / TileH) visW = th * TileW / TileH; else visH = tw * TileH / TileW;
            double x0 = (tw - visW) / 2, y0 = (th - visH) / 2;
            double k = visW / TileW;                           // thumb pixels per DIP

            // Output: the disc in device pixels
            int size = (int)Math.Round(DiscSize * scale);
            double r = size / 2.0;
            double sigma = BlurDip * k;                        // blur radius in thumb pixels
            int pad = (int)Math.Ceiling(sigma * 2);

            // Region of the thumb under the disc (+ padding for the blur)
            double cx = x0 + DiscCenterX * k, cy = y0 + DiscCenterY * k;
            double half = DiscSize / 2 * k;
            int rx0 = (int)Math.Floor(cx - half) - pad, ry0 = (int)Math.Floor(cy - half) - pad;
            int rw = (int)Math.Ceiling(half * 2) + pad * 2, rh = rw;

            // Only the pixels of that region are read, into buffers that are used again for the next cover
            var box = new Int32Rect(Math.Clamp(rx0, 0, tw - 1), Math.Clamp(ry0, 0, th - 1), 0, 0);
            box.Width = Math.Clamp(rx0 + rw - 1, 0, tw - 1) - box.X + 1;
            box.Height = Math.Clamp(ry0 + rh - 1, 0, th - 1) - box.Y + 1;
            var px = ArrayPool<byte>.Shared.Rent(box.Width * box.Height * 4);
            var reg = ArrayPool<float>.Shared.Rent(rw * rh * 3);
            try
            {
                src.CopyPixels(box, px, box.Width * 4, 0);
                for (int y = 0; y < rh; y++)
                    for (int x = 0; x < rw; x++)
                    {
                        int sx = Math.Clamp(rx0 + x, 0, tw - 1) - box.X, sy = Math.Clamp(ry0 + y, 0, th - 1) - box.Y;
                        int si = (sy * box.Width + sx) * 4, di = (y * rw + x) * 3;
                        reg[di] = px[si]; reg[di + 1] = px[si + 1]; reg[di + 2] = px[si + 2];
                    }

                int br = Math.Max(1, (int)Math.Round(sigma));
                for (int pass = 0; pass < 3; pass++) { BoxH(reg, rw, rh, br); BoxV(reg, rw, rh, br); }

                var outPx = new byte[size * size * 4];
                double rimWidth = Math.Max(1, scale);
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        double dx = x + 0.5 - r, dy = y + 0.5 - r;
                        double d = Math.Sqrt(dx * dx + dy * dy);
                        double a = Math.Clamp(r - d + 0.5, 0, 1);
                        if (a <= 0) continue;

                        // sample the blurred region (bilinear)
                        double fx = pad + (x + 0.5) / size * (rw - pad * 2) - 0.5;
                        double fy = pad + (y + 0.5) / size * (rh - pad * 2) - 0.5;
                        Sample(reg, rw, rh, fx, fy, out double b, out double g, out double rr);

                        // saturate
                        double gray = 0.0722 * b + 0.7152 * g + 0.2126 * rr;
                        b = gray + (b - gray) * Saturation; g = gray + (g - gray) * Saturation; rr = gray + (rr - gray) * Saturation;
                        // dark tint
                        b *= 1 - Tint; g *= 1 - Tint; rr *= 1 - Tint;
                        // thin light rim
                        if (d > r - rimWidth) { b += (255 - b) * RimAlpha; g += (255 - g) * RimAlpha; rr += (255 - rr) * RimAlpha; }

                        int oi = (y * size + x) * 4;
                        outPx[oi] = (byte)Math.Clamp(b * a, 0, 255);
                        outPx[oi + 1] = (byte)Math.Clamp(g * a, 0, 255);
                        outPx[oi + 2] = (byte)Math.Clamp(rr * a, 0, 255);
                        outPx[oi + 3] = (byte)Math.Round(a * 255);
                    }

                var bmp = BitmapSource.Create(size, size, 96 * scale, 96 * scale, PixelFormats.Pbgra32, null, outPx, size * 4);
                bmp.Freeze();
                return bmp;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(px);
                ArrayPool<float>.Shared.Return(reg);
            }
        }

        static void Sample(float[] img, int w, int h, double fx, double fy, out double b, out double g, out double r)
        {
            int x0 = Math.Clamp((int)Math.Floor(fx), 0, w - 1), y0 = Math.Clamp((int)Math.Floor(fy), 0, h - 1);
            int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
            double tx = Math.Clamp(fx - x0, 0, 1), ty = Math.Clamp(fy - y0, 0, 1);
            double C(int x, int y, int c) => img[(y * w + x) * 3 + c];
            double L(int c) => (C(x0, y0, c) * (1 - tx) + C(x1, y0, c) * tx) * (1 - ty) + (C(x0, y1, c) * (1 - tx) + C(x1, y1, c) * tx) * ty;
            b = L(0); g = L(1); r = L(2);
        }

        static void BoxH(float[] img, int w, int h, int r)
        {
            var line = new float[w * 3];
            for (int y = 0; y < h; y++)
            {
                for (int c = 0; c < 3; c++)
                {
                    double acc = 0;
                    for (int i = -r; i <= r; i++) acc += img[(y * w + Math.Clamp(i, 0, w - 1)) * 3 + c];
                    for (int x = 0; x < w; x++)
                    {
                        line[x * 3 + c] = (float)(acc / (2 * r + 1));
                        acc += img[(y * w + Math.Min(x + r + 1, w - 1)) * 3 + c] - img[(y * w + Math.Max(x - r, 0)) * 3 + c];
                    }
                }
                Array.Copy(line, 0, img, y * w * 3, w * 3);
            }
        }

        static void BoxV(float[] img, int w, int h, int r)
        {
            var col = new float[h * 3];
            for (int x = 0; x < w; x++)
            {
                for (int c = 0; c < 3; c++)
                {
                    double acc = 0;
                    for (int i = -r; i <= r; i++) acc += img[(Math.Clamp(i, 0, h - 1) * w + x) * 3 + c];
                    for (int y = 0; y < h; y++)
                    {
                        col[y * 3 + c] = (float)(acc / (2 * r + 1));
                        acc += img[(Math.Min(y + r + 1, h - 1) * w + x) * 3 + c] - img[(Math.Max(y - r, 0) * w + x) * 3 + c];
                    }
                }
                for (int y = 0; y < h; y++)
                {
                    int i = (y * w + x) * 3;
                    img[i] = col[y * 3]; img[i + 1] = col[y * 3 + 1]; img[i + 2] = col[y * 3 + 2];
                }
            }
        }
    }
}
