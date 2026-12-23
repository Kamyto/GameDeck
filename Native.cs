using System;
using System.Runtime.InteropServices;

namespace GameDeck
{
    // Acrylic blur, dark border and rounded corners for the flyout (same technique as EarTrumpet)
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        struct AccentPolicy { public int AccentState; public int AccentFlags; public uint GradientColor; public int AnimationId; }

        [StructLayout(LayoutKind.Sequential)]
        struct WindowCompositionAttribData { public int Attribute; public IntPtr Data; public int SizeOfData; }

        [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttribData data);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr hdc, int index);

        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        // DPI scale of the primary monitor, where the panel opens (1.0 = 100 %)
        public static double PrimaryDpiScale() => DpiScaleAt(0, 0, 1 /*MONITOR_DEFAULTTOPRIMARY*/);

        // DPI scale of the monitor under a screen point in physical pixels
        public static double DpiScaleAt(int x, int y, uint flags = 2 /*MONITOR_DEFAULTTONEAREST*/)
        {
            try
            {
                var mon = MonitorFromPoint(new POINT { X = x, Y = y }, flags);
                if (GetDpiForMonitor(mon, 0 /*MDT_EFFECTIVE_DPI*/, out uint dx, out _) == 0 && dx > 0) return dx / 96.0;
            }
            catch { }
            return 1.0;
        }

        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

        // Hands pages the app is not using back to Windows (they come back on demand)
        public static void TrimWorkingSet()
        {
            try { SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1)); } catch { }
        }

        // Moves a window to a position in physical pixels (size, z-order and activation unchanged)
        public static void MoveWindow(IntPtr hwnd, int x, int y) =>
            SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 /*NOSIZE*/ | 0x0004 /*NOZORDER*/ | 0x0010 /*NOACTIVATE*/);

        // Refresh rate of the main display (60 if unknown)
        public static int RefreshRate()
        {
            try
            {
                var dc = GetDC(IntPtr.Zero);
                int hz = GetDeviceCaps(dc, 116 /*VREFRESH*/);
                ReleaseDC(IntPtr.Zero, dc);
                return hz > 1 ? hz : 60;
            }
            catch { return 60; }
        }

        [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int Left, Right, Top, Bottom; }
        [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

        const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        const int DWMSBT_TRANSIENTWINDOW = 3;     // the acrylic of Windows 11 flyouts (volume, quick settings)

        // Windows 11 22H2 or later: system backdrops are available
        public static bool SystemBackdropSupported => Environment.OSVersion.Version.Build >= 22621;

        // Windows 11 flyout acrylic over the whole window (the window's glass frame covers the client area).
        // Also: dark/light material, rounded corners, no Windows open/close animation (the panel has its own).
        public static bool EnableSystemAcrylic(IntPtr hwnd, bool dark, string material = "Acrylic")
        {
            try
            {
                int darkMode = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                int corner = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
                int noTransitions = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref noTransitions, sizeof(int));
                var m = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref m);
                // 2 = Mica, 4 = Mica Alt (tabbed), 3 = Acrylic (transient window)
                int backdrop = material == "Mica" ? 2 : material == "MicaAlt" ? 4 : DWMSBT_TRANSIENTWINDOW;
                return DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) == 0;
            }
            catch { return false; }
        }

        // No system menu / caption buttons on the framed panel window
        public static void RemoveSystemMenu(IntPtr hwnd)
        {
            const int GWL_STYLE = -16;
            const long WS_SYSMENU = 0x00080000, WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000;
            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style & ~(WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX)));
        }

        const int WCA_ACCENT_POLICY = 19;
        const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_ROUND = 2;

        // tint is ARGB; returns false when acrylic is not available
        public static bool EnableAcrylic(IntPtr hwnd, uint argbTint, bool dark)
        {
            try
            {
                int darkMode = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                int corner = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

                // AccentPolicy wants AABBGGRR
                uint a = (argbTint >> 24) & 0xFF, r = (argbTint >> 16) & 0xFF, g = (argbTint >> 8) & 0xFF, b = argbTint & 0xFF;
                var accent = new AccentPolicy
                {
                    AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND,
                    AccentFlags = 2,
                    GradientColor = (a << 24) | (b << 16) | (g << 8) | r
                };
                int size = Marshal.SizeOf(accent);
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(accent, ptr, false);
                    var data = new WindowCompositionAttribData { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
                    return SetWindowCompositionAttribute(hwnd, ref data) != 0;
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { return false; }
        }
    }

    // Encryption tied to the Windows user account (DPAPI), for secrets kept in the settings file
    public static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public int Size; public IntPtr Data; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref Blob dataIn, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob dataOut);
        [DllImport("crypt32.dll", SetLastError = true)]
        static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob dataOut);
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr mem);

        const int NoUi = 1;

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            var bytes = System.Text.Encoding.UTF8.GetBytes(plain);
            return Run(bytes, true) is byte[] enc ? Convert.ToBase64String(enc) : "";
        }

        public static string Unprotect(string protectedText)
        {
            if (string.IsNullOrEmpty(protectedText)) return "";
            try { return Run(Convert.FromBase64String(protectedText), false) is byte[] dec ? System.Text.Encoding.UTF8.GetString(dec) : ""; }
            catch { return ""; }
        }

        static byte[] Run(byte[] input, bool protect)
        {
            var h = GCHandle.Alloc(input, GCHandleType.Pinned);
            try
            {
                var inBlob = new Blob { Size = input.Length, Data = h.AddrOfPinnedObject() };
                bool ok = protect
                    ? CryptProtectData(ref inBlob, "GameDeck", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out var outBlob)
                    : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out outBlob);
                if (!ok) return null;
                try
                {
                    var result = new byte[outBlob.Size];
                    Marshal.Copy(outBlob.Data, result, 0, outBlob.Size);
                    return result;
                }
                finally { LocalFree(outBlob.Data); }
            }
            catch { return null; }
            finally { h.Free(); }
        }
    }
}
