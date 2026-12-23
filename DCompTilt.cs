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
using Color = System.Windows.Media.Color;

namespace GameDeck
{
    // The hovered cover tilted in real 3D by the Windows compositor (DirectComposition, the same engine
    // that animates Windows itself). The app only sends the angles when the mouse moves: the compositor
    // draws every frame on its own, so the app's CPU stays idle. Pictures (cover, shadow) are made once per hover.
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
        IntPtr _container, _root, _shadow, _card, _content;   // visuals
        IntPtr _root3, _card3, _shadow3;                      // same visuals, 3D interface
        IntPtr _cardSurf, _shadowSurf;

        FrameworkElement _tile, _anchor;
        double _s, _w, _h;              // DPI scale, card size in pixels

        public bool Active => _tile != null;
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
            _root = CreateVisual();
            _shadow = CreateVisual();
            _card = CreateVisual();
            _content = CreateVisual();
            _root3 = Visual3(_root);
            _card3 = Visual3(_card);
            _shadow3 = Visual3(_shadow);

            foreach (var v in new[] { _content, _shadow })
            {
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(v, 11))(v, 1));   // linear interpolation
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(v, 12))(v, 0));   // soft (antialiased) edges
            }
            AddVisual(_container, _root, true, IntPtr.Zero);
            AddVisual(_root, _shadow, false, IntPtr.Zero);
            AddVisual(_root, _card, true, _shadow);
            AddVisual(_card, _content, false, IntPtr.Zero);

            SetVisible(_root3, false);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(_target, 3))(_target, _container));
            Commit();
        }

        public void Begin(FrameworkElement tile, FrameworkElement anchor)
        {
            if (Broken) return;
            try { BeginCore(tile, anchor); }
            catch (Exception ex) { Fail(ex); }
        }

        public void Update(Vector v, double zoom, double alpha)
        {
            if (_anchor == null || Broken) return;
            if (!_anchor.IsDescendantOf(_window)) { End(); return; }   // its tile left the panel (list rebuilt)
            try { UpdateCore(v, zoom, alpha); Commit(); }
            catch (Exception ex) { Fail(ex); }
        }

        public void End()
        {
            if (_tile != null) _tile.Opacity = 1;
            _tile = null;
            _anchor = null;
            if (Broken || _dev == IntPtr.Zero) return;
            try
            {
                SetVisible(_root3, false);
                SetContent(_content, IntPtr.Zero);
                SetContent(_shadow, IntPtr.Zero);
                Commit();
            }
            catch { }
            Release(ref _cardSurf);
            Release(ref _shadowSurf);
        }

        void Fail(Exception ex)
        {
            Log.W("DCompTilt disabled: " + ex);
            End();
            Broken = true;
            try { SetVisible(_root3, false); Commit(); } catch { }
        }

        void BeginCore(FrameworkElement tile, FrameworkElement anchor)
        {
            End();
            double wd = tile.ActualWidth, hd = tile.ActualHeight;
            if (wd < 1 || hd < 1) { if (Log.Enabled) Log.W($"Tilt begin skipped: size {wd}x{hd}"); return; }
            _s = VisualTreeHelper.GetDpi(_window).DpiScaleX;
            double pic = _s * HoverZoom;   // picture resolution: sharp at the hover zoom

            // cover picture, with a transparent rim
            double pwD = wd + Border * 2, phD = hd + Border * 2;
            var cover = Render(pwD, phD, pic, dc =>
                dc.DrawRectangle(new VisualBrush(tile) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top },
                                 null, new Rect(Border, Border, wd, hd)));
            _cardSurf = Upload(cover);
            SetContent(_content, _cardSurf);
            SetTransform2D(_content, Matrix3x2.CreateScale((float)(1 / HoverZoom)));   // picture drawn at card size

            _w = pwD * _s; _h = phD * _s;

            // shadow: the card shape blurred, made once
            double swD = wd + ShadowMargin * 2, shD = hd + ShadowMargin * 2;
            var shadowBox = new System.Windows.Controls.Grid { Width = swD, Height = shD };
            shadowBox.Children.Add(new Rectangle
            {
                Width = wd, Height = hd, RadiusX = 8, RadiusY = 8, Fill = Brushes.Black,
                Effect = new BlurEffect { Radius = 14, RenderingBias = RenderingBias.Quality }
            });
            shadowBox.Measure(new Size(swD, shD));
            shadowBox.Arrange(new Rect(0, 0, swD, shD));
            var shadowPic = new RenderTargetBitmap((int)Math.Ceiling(swD * _s), (int)Math.Ceiling(shD * _s), 96 * _s, 96 * _s, PixelFormats.Pbgra32);
            shadowPic.Render(shadowBox);   // renders the blur too
            _shadowSurf = Upload(shadowPic);
            SetContent(_shadow, _shadowSurf);

            // only inside the grid area, like the tiles
            var area = _clipArea.TransformToVisual(_window).TransformBounds(new Rect(0, 0, _clipArea.ActualWidth, _clipArea.ActualHeight));
            var rc = new RectF { Left = (float)(area.Left * _s), Top = (float)(area.Top * _s), Right = (float)(area.Right * _s), Bottom = (float)(area.Bottom * _s) };
            Check(((delegate* unmanaged[Stdcall]<IntPtr, RectF*, int>)Slot(_container, 14))(_container, &rc));

            _tile = tile;
            _anchor = anchor;
            UpdateCore(new Vector(), 1, 0);
            SetVisible(_root3, true);
            Commit();
            tile.Opacity = 0;
            if (Log.Enabled) Log.W($"Tilt begin {wd}x{hd} dip, card {_w:0}x{_h:0} px");
        }

        void UpdateCore(Vector v, double zoom, double alpha)
        {
            // card position: centred on its tile (follows scrolling)
            var r = _anchor.TransformToVisual(_window).TransformBounds(new Rect(0, 0, _anchor.ActualWidth, _anchor.ActualHeight));
            SetOffset(_root, (float)Math.Round((r.X + r.Width / 2) * _s - _w / 2), (float)Math.Round((r.Y + r.Height / 2) * _s - _h / 2));

            // zoom, tilt (the side under the mouse goes down) and perspective like a camera ~370 px away (at 100 %),
            // all around the card centre
            var c = new Vector3((float)(_w / 2), (float)(_h / 2), 0);
            var p = Matrix4x4.Identity;
            p.M34 = (float)(-1 / (370 * _s));
            const float Rad = (float)(Math.PI / 180);
            var m = Matrix4x4.CreateTranslation(-c)
                  * Matrix4x4.CreateScale((float)zoom, (float)zoom, 1)
                  * Matrix4x4.CreateRotationX((float)(-v.Y * MaxDeg) * Rad)
                  * Matrix4x4.CreateRotationY((float)(v.X * MaxDeg) * Rad)
                  * p
                  * Matrix4x4.CreateTranslation(c);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, Matrix4x4*, int>)Slot(_card3, 32))(_card3, &m));

            // shadow: below the card, moves away from the mouse, grows with the zoom
            double sx = -v.X * 2.5, sy = 4 - v.Y * 1.5;
            double mg = (ShadowMargin - Border) * _s;
            SetOffset(_shadow, (float)(-mg + sx * _s), (float)(-mg + sy * _s));
            SetTransform2D(_shadow, Matrix3x2.CreateScale((float)zoom, new Vector2((float)(_w / 2 + mg), (float)(_h / 2 + mg))));
            SetOpacity(_shadow3, (float)(0.5 * alpha));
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
            Release(ref _shadow3); Release(ref _card3); Release(ref _root3);
            Release(ref _content); Release(ref _card);
            Release(ref _shadow); Release(ref _root); Release(ref _container);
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

        static void SetVisible(IntPtr visual3, bool visible)
        {
            if (visual3 == IntPtr.Zero) return;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(visual3, 33))(visual3, visible ? 1 : 0));
        }
    }
}
