using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Vector = System.Windows.Vector;
using Size = System.Windows.Size;
using Rect = System.Windows.Rect;

namespace GameDeck
{
    // The hovered cover tilted in real 3D by the Windows compositor (DirectComposition, the same engine
    // that animates Windows itself). The app only sends the angles when the mouse moves: the compositor
    // draws every frame on its own, so the app's CPU stays idle. The picture of the cover is made once per hover, the
    // shadow once for all. Each lifted cover is a card of its own: one can come back flat while the next one lifts.
    // The compositor is called directly (a few COM calls), without a graphics library: smaller exe, less memory.
    public sealed unsafe class DCompTilt : IDisposable
    {
        public const double MaxDeg = 4;         // tilt at the edge of the cover
        public const double HoverZoom = 1.05;   // card size under the mouse
        const double Border = 2;                // transparent rim around the cover picture: smooth edges when turned
        const double ShadowMargin = 24;         // room for the blurred shadow around the card (DIPs)

        readonly Window _window;
        readonly FrameworkElement _clipArea;
        IntPtr _d3d, _ctx, _dev, _target;
        IntPtr _container;              // holds the cards
        IntPtr _shadowSurf;             // shadow picture, the same for all the cards
        (double W, double H, double Scale) _shadowFor;

        public sealed class Card
        {
            internal IntPtr Root, Shadow, Cover, Content;     // visuals
            internal IntPtr Root3, Shadow3, Cover3;           // same visuals, 3D interface
            internal IntPtr Picture;
            internal FrameworkElement Tile, Anchor;
            internal double S, W, H;                          // DPI scale, card size in pixels
            internal double Opacity = 1;
        }
        readonly System.Collections.Generic.List<Card> _cards = new();   // on screen, the newest last (in front)

        public bool Broken { get; private set; }

        public DCompTilt(Window window, FrameworkElement clipArea)
        {
            _window = window;
            _clipArea = clipArea;
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) throw new InvalidOperationException("window has no handle yet");
            try { Create(hwnd); }
            catch { Dispose(); throw; }
        }

        void Create(IntPtr hwnd)
        {
            // graphics device (only used to upload the pictures)
            int hr = D3D11CreateDevice(IntPtr.Zero, 1 /* hardware */, IntPtr.Zero, 0x20 /* BGRA support */,
                                       new[] { 0xb100, 0xb000, 0xa100, 0xa000 }, 4, 7, out _d3d, out _, out _ctx);
            if (hr == unchecked((int)0x80070057))   // older runtime without level 11.1
                hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, new[] { 0xb000, 0xa100, 0xa000 }, 3, 7, out _d3d, out _, out _ctx);
            Check(hr);

            var iidDxgi = IID_IDXGIDevice;
            Check(Marshal.QueryInterface(_d3d, in iidDxgi, out IntPtr dxgi));
            try
            {
                var iidDev = IID_IDCompositionDesktopDevice;
                Check(DCompositionCreateDevice3(dxgi, ref iidDev, out _dev));
            }
            finally { Marshal.Release(dxgi); }

            IntPtr t;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr*, int>)Slot(_dev, 24))(_dev, hwnd, 1, &t));   // drawn above the window's content
            _target = t;

            _container = CreateVisual();
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(_target, 3))(_target, _container));
            Commit();
        }

        // Puts a card over the tile and hides the tile under it. Null if it can't be done.
        public Card Begin(FrameworkElement tile, FrameworkElement anchor)
        {
            if (Broken) return null;
            try { return BeginCore(tile, anchor); }
            catch (Exception ex) { Fail(ex); return null; }
        }

        // Takes effect at the next Show(). False: the tile left the panel (list rebuilt) and the card with it.
        public bool Update(Card c, Vector v, double zoom, double alpha, double opacity)
        {
            if (Broken || !_cards.Contains(c)) return false;
            if (!c.Anchor.IsDescendantOf(_window)) { End(c); return false; }
            try
            {
                UpdateCore(c, v, zoom, alpha);
                opacity = Math.Clamp(opacity, 0, 1);
                if (opacity != c.Opacity) SetOpacity(c.Root3, (float)(c.Opacity = opacity));
                return true;
            }
            catch (Exception ex) { Fail(ex); return false; }
        }

        // Sends the changes to the compositor: all the cards move in the same frame
        public void Show()
        {
            if (Broken || _dev == IntPtr.Zero) return;
            try { Commit(); }
            catch (Exception ex) { Fail(ex); }
        }

        // The tile under the card. The compositor and WPF don't draw in the same frame: whoever takes the card away
        // shows the tile first and waits until it is really on screen, or for an instant neither of them is there.
        public static void ShowTile(Card c, bool visible) => c.Tile.Opacity = visible ? 1 : 0;

        // Takes the card away (at the next Show)
        public void End(Card c)
        {
            if (!_cards.Remove(c)) return;
            c.Tile.Opacity = 1;
            try { Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(_container, 17))(_container, c.Root)); } catch { }   // RemoveVisual
            Free(c);
        }

        // Takes them all away at once
        public void End()
        {
            if (_cards.Count == 0) return;
            while (_cards.Count > 0) End(_cards[^1]);
            if (_dev != IntPtr.Zero) try { Commit(); } catch { }
        }

        static void Free(Card c)
        {
            Release(ref c.Root3); Release(ref c.Shadow3); Release(ref c.Cover3);
            Release(ref c.Content); Release(ref c.Cover); Release(ref c.Shadow); Release(ref c.Root);
            Release(ref c.Picture);
        }

        void Fail(Exception ex)
        {
            Log.W("DCompTilt disabled: " + ex);
            End();
            Broken = true;
        }

        Card BeginCore(FrameworkElement tile, FrameworkElement anchor)
        {
            double wd = tile.ActualWidth, hd = tile.ActualHeight;
            if (wd < 1 || hd < 1) { if (Log.Enabled) Log.W($"Tilt begin skipped: size {wd}x{hd}"); return null; }
            double s = VisualTreeHelper.GetDpi(_window).DpiScaleX;
            double pwD = wd + Border * 2, phD = hd + Border * 2;
            var c = new Card { Tile = tile, Anchor = anchor, S = s, W = pwD * s, H = phD * s };
            try
            {
                // cover picture, with a transparent rim
                var cover = Render(pwD, phD, s * HoverZoom, dc =>   // picture resolution: sharp at the hover zoom
                    dc.DrawRectangle(new VisualBrush(tile) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                                     null, new Rect(Border, Border, wd, hd)));
                c.Picture = Upload(cover);
                MakeShadow(wd, hd, s);

                c.Root = CreateVisual();
                c.Shadow = CreateVisual();
                c.Cover = CreateVisual();
                c.Content = CreateVisual();
                c.Root3 = Visual3(c.Root);
                c.Shadow3 = Visual3(c.Shadow);
                c.Cover3 = Visual3(c.Cover);
                foreach (var v in new[] { c.Content, c.Shadow })
                {
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(v, 11))(v, 1));   // linear interpolation
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(v, 12))(v, 0));   // soft (antialiased) edges
                }
                SetContent(c.Content, c.Picture);
                SetTransform2D(c.Content, Matrix3x2.CreateScale((float)(1 / HoverZoom)));   // picture drawn at card size
                SetContent(c.Shadow, _shadowSurf);
                AddVisual(c.Root, c.Shadow, false, IntPtr.Zero);
                AddVisual(c.Root, c.Cover, true, c.Shadow);
                AddVisual(c.Cover, c.Content, false, IntPtr.Zero);

                // only inside the grid area, like the tiles
                var area = _clipArea.TransformToVisual(_window).TransformBounds(new Rect(0, 0, _clipArea.ActualWidth, _clipArea.ActualHeight));
                var rc = new RectF { Left = (float)(area.Left * s), Top = (float)(area.Top * s), Right = (float)(area.Right * s), Bottom = (float)(area.Bottom * s) };
                Check(((delegate* unmanaged[Stdcall]<IntPtr, RectF*, int>)Slot(_container, 14))(_container, &rc));

                UpdateCore(c, new Vector(), 1, 0);
                if (_cards.Count == 0) AddVisual(_container, c.Root, false, IntPtr.Zero);
                else AddVisual(_container, c.Root, true, _cards[^1].Root);
                _cards.Add(c);
            }
            catch { if (!_cards.Contains(c)) Free(c); throw; }
            Commit();
            tile.Opacity = 0;
            if (Log.Enabled) Log.W($"Tilt begin {wd}x{hd} dip, card {c.W:0}x{c.H:0} px, cards {_cards.Count}");
            return c;
        }

        // The card shape blurred: made at the first hover, then used for every card of that size
        void MakeShadow(double wd, double hd, double s)
        {
            if (_shadowSurf != IntPtr.Zero && _shadowFor == (wd, hd, s)) return;
            double swD = wd + ShadowMargin * 2, shD = hd + ShadowMargin * 2;
            var shadowBox = new System.Windows.Controls.Grid { Width = swD, Height = shD };
            shadowBox.Children.Add(new Rectangle
            {
                Width = wd, Height = hd, RadiusX = 8, RadiusY = 8, Fill = Brushes.Black,
                Effect = new BlurEffect { Radius = 14, RenderingBias = RenderingBias.Quality }
            });
            shadowBox.Measure(new Size(swD, shD));
            shadowBox.Arrange(new Rect(0, 0, swD, shD));
            var shadowPic = new RenderTargetBitmap((int)Math.Ceiling(swD * s), (int)Math.Ceiling(shD * s), 96 * s, 96 * s, PixelFormats.Pbgra32);
            shadowPic.Render(shadowBox);   // renders the blur too
            Release(ref _shadowSurf);      // (cards that still show the old one keep it alive)
            _shadowSurf = Upload(shadowPic);
            _shadowFor = (wd, hd, s);
        }

        void UpdateCore(Card c, Vector v, double zoom, double alpha)
        {
            // card position: centred on its tile (follows scrolling)
            var r = c.Anchor.TransformToVisual(_window).TransformBounds(new Rect(0, 0, c.Anchor.ActualWidth, c.Anchor.ActualHeight));
            SetOffset(c.Root, (float)Math.Round((r.X + r.Width / 2) * c.S - c.W / 2), (float)Math.Round((r.Y + r.Height / 2) * c.S - c.H / 2));

            // zoom, tilt (the side under the mouse goes down) and perspective like a camera ~370 px away (at 100 %),
            // all around the card centre
            var centre = new Vector3((float)(c.W / 2), (float)(c.H / 2), 0);
            var p = Matrix4x4.Identity;
            p.M34 = (float)(-1 / (370 * c.S));
            const float Rad = (float)(Math.PI / 180);
            var m = Matrix4x4.CreateTranslation(-centre)
                  * Matrix4x4.CreateScale((float)zoom, (float)zoom, 1)
                  * Matrix4x4.CreateRotationX((float)(-v.Y * MaxDeg) * Rad)
                  * Matrix4x4.CreateRotationY((float)(v.X * MaxDeg) * Rad)
                  * p
                  * Matrix4x4.CreateTranslation(centre);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, Matrix4x4*, int>)Slot(c.Cover3, 32))(c.Cover3, &m));

            // shadow: below the card, moves away from the mouse, grows with the zoom
            double sx = -v.X * 2.5, sy = 4 - v.Y * 1.5;
            double mg = (ShadowMargin - Border) * c.S;
            SetOffset(c.Shadow, (float)(-mg + sx * c.S), (float)(-mg + sy * c.S));
            SetTransform2D(c.Shadow, Matrix3x2.CreateScale((float)zoom, new Vector2((float)(c.W / 2 + mg), (float)(c.H / 2 + mg))));
            SetOpacity(c.Shadow3, (float)(0.5 * alpha));
        }

        // WPF drawing -> premultiplied BGRA pixels
        static BitmapSource Render(double wDip, double hDip, double scale, Action<DrawingContext> draw)
        {
            int pw = Math.Max(1, (int)Math.Ceiling(wDip * scale)), ph = Math.Max(1, (int)Math.Ceiling(hDip * scale));
            var rtb = new RenderTargetBitmap(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) draw(dc);
            rtb.Render(dv);
            return rtb;
        }

        // pixels -> compositor surface (through a native buffer: nothing left for the garbage collector)
        IntPtr Upload(BitmapSource bmp)
        {
            int w = bmp.PixelWidth, h = bmp.PixelHeight, stride = w * 4, size = stride * h;
            IntPtr surf;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int, int, IntPtr*, int>)Slot(_dev, 8))(
                _dev, (uint)w, (uint)h, 87 /* B8G8R8A8_UNORM */, 1 /* premultiplied */, &surf));
            void* px = NativeMemory.Alloc((nuint)size);
            try
            {
                bmp.CopyPixels(Int32Rect.Empty, (IntPtr)px, size, stride);
                var iid = IID_ID3D11Texture2D;
                IntPtr tex;
                Point32 off;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, void*, Guid*, IntPtr*, Point32*, int>)Slot(surf, 3))(surf, null, &iid, &tex, &off));   // BeginDraw
                try
                {
                    var box = new Box3 { Left = (uint)off.X, Top = (uint)off.Y, Front = 0, Right = (uint)(off.X + w), Bottom = (uint)(off.Y + h), Back = 1 };
                    ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, Box3*, void*, uint, uint, void>)Slot(_ctx, 48))(_ctx, tex, 0, &box, px, (uint)stride, 0);   // UpdateSubresource
                }
                finally
                {
                    Marshal.Release(tex);
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(surf, 4))(surf));   // EndDraw
                }
            }
            catch { Marshal.Release(surf); throw; }
            finally { NativeMemory.Free(px); }
            return surf;
        }

        public void Dispose()
        {
            End();
            Release(ref _shadowSurf);
            Release(ref _container);
            Release(ref _target); Release(ref _dev); Release(ref _ctx); Release(ref _d3d);
        }

        // ---------------- COM plumbing (slot numbers from dcomp.h / d3d11.h vtables) ----------------

        static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        static readonly Guid IID_IDCompositionDesktopDevice = new("5f4633fe-1e08-4cb8-8c75-ce24333f5602");
        static readonly Guid IID_IDCompositionVisual3 = new("2775f462-b6c1-4015-b0be-b3e7d6a4976d");
        static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        [StructLayout(LayoutKind.Sequential)] struct RectF { public float Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct Point32 { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct Box3 { public uint Left, Top, Front, Right, Bottom, Back; }

        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, int[] featureLevels,
                                            uint featureLevelCount, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr context);

        [DllImport("dcomp.dll")]
        static extern int DCompositionCreateDevice3(IntPtr renderingDevice, ref Guid iid, out IntPtr device);

        static void* Slot(IntPtr obj, int index) => (*(void***)obj)[index];
        static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
        static void Release(ref IntPtr p) { if (p != IntPtr.Zero) { try { Marshal.Release(p); } catch { } p = IntPtr.Zero; } }

        void Commit() => Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(_dev, 3))(_dev));

        IntPtr CreateVisual()
        {
            IntPtr v;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(_dev, 6))(_dev, &v));
            return v;
        }

        static IntPtr Visual3(IntPtr visual)
        {
            var iid = IID_IDCompositionVisual3;
            Check(Marshal.QueryInterface(visual, in iid, out IntPtr v3));
            return v3;
        }

        static void AddVisual(IntPtr parent, IntPtr child, bool insertAbove, IntPtr reference) =>
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr, int>)Slot(parent, 16))(parent, child, insertAbove ? 1 : 0, reference));

        static void SetContent(IntPtr visual, IntPtr content) =>
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(visual, 15))(visual, content));

        static void SetOffset(IntPtr visual, float x, float y)
        {
            Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Slot(visual, 4))(visual, x));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Slot(visual, 6))(visual, y));
        }

        static void SetTransform2D(IntPtr visual, Matrix3x2 m) =>
            Check(((delegate* unmanaged[Stdcall]<IntPtr, Matrix3x2*, int>)Slot(visual, 8))(visual, &m));

        static void SetOpacity(IntPtr visual3, float opacity) =>
            Check(((delegate* unmanaged[Stdcall]<IntPtr, float, int>)Slot(visual3, 30))(visual3, opacity));
    }
}
