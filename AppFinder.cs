using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GameDeck
{
    // One app, as shown in the "Installed apps" page
    public sealed class FoundApp : INotifyPropertyChanged
    {
        public string Name { get; init; }
        public string AppId { get; init; }     // what Windows starts it by, or its path
        public string Target { get; init; }    // the program behind it; null for Microsoft Store apps
        public bool Extra { get; init; }       // only in "Show all"

        ImageSource _icon; bool _added, _fixed;
        public ImageSource Icon { get => _icon; set { _icon = value; Changed(nameof(Icon)); } }
        public bool Added { get => _added; set { _added = value; Changed(nameof(Added)); Changed(nameof(Tip)); } }
        public bool Fixed { get => _fixed; set { _fixed = value; Changed(nameof(Fixed)); Changed(nameof(Tip)); } }   // found by a store scan: can't be taken off
        public string Tip => Fixed ? "Found by the store scan" : Added ? "Remove from library" : "Add to library";

        public bool Busy, IconAsked;
        public event PropertyChangedEventHandler PropertyChanged;
        void Changed(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    // The programs of this PC that can be added to the library. Names, icons and starting go through the Windows shell,
    // on a thread of its own (the shell wants an STA thread). Which ones to show is decided by AppPicker.
    public static class AppFinder
    {
        const string AppsFolder = "shell:AppsFolder\\";

        // A program by its path, or an app by the name Windows gives it
        public static string LaunchFor(string appId) => appId.Length > 2 && appId[1] == ':' ? appId : AppsFolder + appId;

        // All the apps, without their icons
        public static Task<List<FoundApp>> Scan(CancellationToken ct) => OnShellThread(() =>
        {
            var start = Entries(FOLDERID_AppsFolder, ct);
            var desktop = Entries(FOLDERID_Desktop, ct).Concat(Entries(FOLDERID_PublicDesktop, ct)).Select(e => e.Target).Where(t => t != null);
            ct.ThrowIfCancellationRequested();
            return AppPicker.Choose(WindowsFacts.Read(start, desktop))
                            .Select(p => new FoundApp { Name = p.Name, AppId = p.Id, Target = p.Target, Extra = !p.Main }).ToList();
        });

        // Their icons, one by one (onIcon is called on the shell thread)
        public static Task LoadIcons(List<FoundApp> apps, int pixels, Action<FoundApp, ImageSource> onIcon, CancellationToken ct) => OnShellThread(() =>
        {
            foreach (var app in apps)
            {
                if (ct.IsCancellationRequested) break;
                if (IconOf(LaunchFor(app.AppId), pixels) is { } icon) onIcon(app, icon);
            }
            return true;
        });

        // Keeps the large icon of an app as a PNG: it is what the library shows until there is a cover
        public static Task<string> SaveIcon(string appId) => OnShellThread(() =>
        {
            try
            {
                var icon = IconOf(LaunchFor(appId), 256);
                if (icon == null) return null;
                Directory.CreateDirectory(Storage.IconDir);
                var file = Path.Combine(Storage.IconDir, Guid.NewGuid().ToString("N") + ".png");
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(icon));
                using (var s = File.Create(file)) png.Save(s);
                return file;
            }
            catch { return null; }
        });

        // What is in a folder of the shell. "Apps" is a virtual one, with all that is in the Start menu
        static List<AppPicker.Entry> Entries(Guid folderId, CancellationToken ct)
        {
            var list = new List<AppPicker.Entry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var iid = typeof(IShellItem).GUID;
            if (SHGetKnownFolderItem(ref folderId, 0, IntPtr.Zero, ref iid, out IShellItem folder) < 0) return list;
            try
            {
                var bhid = BHID_EnumItems; iid = typeof(IEnumShellItems).GUID;
                folder.BindToHandler(IntPtr.Zero, ref bhid, ref iid, out object o);
                var items = (IEnumShellItems)o;
                while (!ct.IsCancellationRequested && items.Next(1, out IShellItem item, out uint n) == 0 && n == 1)
                {
                    try
                    {
                        var name = item.GetDisplayName(SIGDN_NORMALDISPLAY)?.Trim();
                        var id = item.GetDisplayName(SIGDN_PARENTRELATIVEPARSING);
                        if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(id) && seen.Add(id)) list.Add(new AppPicker.Entry(name, id, TargetOf(item)));
                    }
                    catch { /* an entry that can't be read: skip it */ }
                    finally { Marshal.ReleaseComObject(item); }
                }
                Marshal.ReleaseComObject(items);
            }
            catch (Exception ex) { Log.W("Shell folder: " + ex.Message); }   // the installed programs are still found without it
            finally { Marshal.ReleaseComObject(folder); }
            return list;
        }

        static string TargetOf(IShellItem item)
        {
            var key = PKEY_Link_TargetParsingPath;
            return item is IShellItem2 i2 && i2.GetString(ref key, out string s) >= 0 && !string.IsNullOrEmpty(s) ? s : null;
        }

        static BitmapSource IconOf(string path, int size)
        {
            var iid = typeof(IShellItem).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out IShellItem item) < 0) return null;
            IntPtr hbm = IntPtr.Zero;
            try
            {
                if (item is not IShellItemImageFactory f) return null;
                if (f.GetImage(new SIZE { Width = size, Height = size }, SIIGBF_ICONONLY, out hbm) < 0 || hbm == IntPtr.Zero) return null;
                return Trim(FromHBitmap(hbm));
            }
            catch { return null; }
            finally
            {
                if (hbm != IntPtr.Zero) DeleteObject(hbm);
                Marshal.ReleaseComObject(item);
            }
        }

        // WPF's own conversion drops the transparency: the pixels are read directly
        static BitmapSource FromHBitmap(IntPtr hbm)
        {
            if (GetObject(hbm, Marshal.SizeOf<BITMAP>(), out BITMAP bm) == 0) return null;
            int w = bm.Width, h = Math.Abs(bm.Height);
            var head = new BITMAPINFOHEADER { Size = Marshal.SizeOf<BITMAPINFOHEADER>(), Width = w, Height = -h, Planes = 1, BitCount = 32 };
            var px = new byte[w * h * 4];
            var dc = CreateCompatibleDC(IntPtr.Zero);
            try { if (GetDIBits(dc, hbm, 0, (uint)h, px, ref head, 0) == 0) return null; }
            finally { DeleteDC(dc); }
            bool alpha = false;
            for (int i = 3; i < px.Length && !alpha; i += 4) alpha = px[i] != 0;
            var bmp = BitmapSource.Create(w, h, 96, 96, alpha ? PixelFormats.Pbgra32 : PixelFormats.Bgr32, null, px, w * 4);
            bmp.Freeze();
            return bmp;
        }

        // Old programs only have a small icon, which Windows puts in the middle (or in a corner) of an empty square:
        // the empty part is cut off, so it is as large as the others
        static BitmapSource Trim(BitmapSource b)
        {
            if (b == null || b.Format != PixelFormats.Pbgra32) return b;
            int w = b.PixelWidth, h = b.PixelHeight, x0 = w, y0 = h, x1 = -1, y1 = -1;
            var px = new byte[w * h * 4];
            b.CopyPixels(px, w * 4, 0);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (px[(y * w + x) * 4 + 3] > 8) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
            int side = Math.Max(x1 - x0, y1 - y0) + 1;
            if (x1 < 0 || side > Math.Min(w, h) * 0.6) return b;
            int cx = Math.Clamp((x0 + x1 + 1 - side) / 2, 0, w - side), cy = Math.Clamp((y0 + y1 + 1 - side) / 2, 0, h - side);
            var cut = new CroppedBitmap(b, new Int32Rect(cx, cy, side, side));
            cut.Freeze();
            return cut;
        }

        static Task<T> OnShellThread<T>(Func<T> work)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var t = new Thread(() =>
            {
                try { done.SetResult(work()); }
                catch (Exception ex) { done.SetException(ex); }
            }) { IsBackground = true, Name = "Shell" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            return done.Task;
        }

        // ---------------- Windows shell ----------------

        const uint SIGDN_NORMALDISPLAY = 0, SIGDN_PARENTRELATIVEPARSING = 0x80018001;
        const int SIIGBF_ICONONLY = 4;
        static readonly Guid FOLDERID_AppsFolder = new("1e87508d-89c2-42f0-8a7e-645a0f50ca58");
        static readonly Guid FOLDERID_Desktop = new("b4bfcc3a-db2c-424c-b029-7fe99a87c641"), FOLDERID_PublicDesktop = new("c4aa340d-f20f-4863-afef-f87ef2e6ba25");
        static readonly Guid BHID_EnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");
        static readonly PROPERTYKEY PKEY_Link_TargetParsingPath = new() { Format = new("b9b4b3fc-2b51-4a42-b5d8-324146afcf25"), Id = 2 };

        [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid Format; public uint Id; }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int Width, Height; }
        [StructLayout(LayoutKind.Sequential)] struct BITMAP { public int Type, Width, Height, WidthBytes; public ushort Planes, BitsPixel; public IntPtr Bits; }
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            void GetParent(out IShellItem parent);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetDisplayName(uint sigdn);
            uint GetAttributes(uint mask);
            int Compare(IShellItem other, uint hint);
        }

        // (the methods of IShellItem come first in the table, so they are repeated here)
        [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem2
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem parent);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetDisplayName(uint sigdn);
            uint GetAttributes(uint mask);
            int Compare(IShellItem other, uint hint);
            void GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
            void GetPropertyStoreWithCreateObject(int flags, IntPtr create, ref Guid riid, out IntPtr ppv);
            void GetPropertyStoreForKeys(IntPtr keys, uint count, int flags, ref Guid riid, out IntPtr ppv);
            void GetPropertyDescriptionList(ref PROPERTYKEY key, ref Guid riid, out IntPtr ppv);
            void Update(IntPtr pbc);
            void GetProperty(ref PROPERTYKEY key, IntPtr propvar);
            void GetCLSID(ref PROPERTYKEY key, out Guid clsid);
            void GetFileTime(ref PROPERTYKEY key, out long time);
            void GetInt32(ref PROPERTYKEY key, out int value);
            [PreserveSig] int GetString(ref PROPERTYKEY key, [MarshalAs(UnmanagedType.LPWStr)] out string value);
        }

        [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IEnumShellItems
        {
            [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched);
            [PreserveSig] int Skip(uint count);
            [PreserveSig] int Reset();
            void Clone(out IEnumShellItems copy);
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbm);
        }

        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderItem(ref Guid id, uint flags, IntPtr token, ref Guid riid, out IShellItem item);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, out IShellItem item);
        [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] static extern int GetObject(IntPtr h, int size, out BITMAP bm);
        [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr hbm, uint start, uint lines, [Out] byte[] bits, ref BITMAPINFOHEADER info, uint usage);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    }
}
