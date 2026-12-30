using System.Runtime.InteropServices;

namespace VsLive.Editor
{
    /// <summary>Win32 calls used to find the game's window and host it inside the editor.</summary>
    static class Native
    {
        const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
        const uint WS_POPUP = 0x80000000, WS_CHILD = 0x40000000, WS_MINIMIZE = 0x20000000, WS_VISIBLE = 0x10000000,
                   WS_MAXIMIZE = 0x01000000, WS_CAPTION = 0x00C00000, WS_SYSMENU = 0x00080000,
                   WS_THICKFRAME = 0x00040000, WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000;
        const uint WS_EX_DLGMODALFRAME = 0x1, WS_EX_WINDOWEDGE = 0x100, WS_EX_CLIENTEDGE = 0x200, WS_EX_APPWINDOW = 0x40000;
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_FRAMECHANGED = 0x20, SWP_SHOWWINDOW = 0x40;
        const uint SWP_NOACTIVATE = 0x10;
        const uint WS_EX_NOACTIVATE = 0x08000000;
        const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3, WM_WINDOWPOSCHANGING = 0x0046, WM_STYLECHANGING = 0x007C,
                  WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020;
        public const int HeadlessOffscreenX = -16000, HeadlessOffscreenY = -16000;
        public const uint WS_CHILD_VISIBLE_CLIP = WS_CHILD | WS_VISIBLE | 0x02000000; // + WS_CLIPCHILDREN
        const uint WM_CLOSE = 0x0010;
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Windows.Window, object> headlessConfigured = new();

        [StructLayout(LayoutKind.Sequential)]
        struct STYLESTRUCT { public uint styleOld, styleNew; }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS
        {
            public IntPtr hwnd, hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        public static void ApplyHeadlessWindowStyle(IntPtr window)
        {
            if (window == IntPtr.Zero) return;
            uint st = (uint)(long)GetWindowLongPtr(window, GWL_STYLE);
            st &= ~(WS_MINIMIZEBOX | WS_MINIMIZE);
            SetWindowLongPtr(window, GWL_STYLE, (IntPtr)unchecked((int)st));
            uint ex = (uint)(long)GetWindowLongPtr(window, GWL_EXSTYLE);
            ex = (ex & ~WS_EX_APPWINDOW) | WS_EX_NOACTIVATE;
            SetWindowLongPtr(window, GWL_EXSTYLE, (IntPtr)unchecked((int)ex));
            SetWindowPos(window, (IntPtr)1 /* HWND_BOTTOM */, HeadlessOffscreenX, HeadlessOffscreenY, 0, 0,
                SWP_NOSIZE | SWP_FRAMECHANGED | SWP_NOACTIVATE);
        }

        public static void AttachHeadlessHook(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            ApplyHeadlessWindowStyle(hwnd);
            var source = System.Windows.Interop.HwndSource.FromHwnd(hwnd);
            if (source != null)
            {
                source.RemoveHook(HeadlessWndProcHook);
                source.AddHook(HeadlessWndProcHook);
            }
        }

        /// <summary>
        /// Attaches the headless SourceInitialized/WndProc hook without mutating any DependencyProperty,
        /// making it safe to invoke from DependencyProperty CoerceValueCallback before ShowWindow runs.
        /// </summary>
        public static void EnsureHeadlessSourceHook(System.Windows.Window win)
        {
            if (win == null) return;
            if (!headlessConfigured.TryGetValue(win, out _))
            {
                headlessConfigured.Add(win, new object());
                win.PreviewGotKeyboardFocus += (_, e) => { e.Handled = true; };
                var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
                if (hwnd == IntPtr.Zero)
                    win.SourceInitialized += (_, _) => AttachHeadlessHook(new System.Windows.Interop.WindowInteropHelper(win).Handle);
                else
                    AttachHeadlessHook(hwnd);
            }
        }

        public static void ConfigureHeadlessWindow(System.Windows.Window win)
        {
            if (win == null) return;
            win.ShowActivated = false;
            win.ShowInTaskbar = false;
            win.WindowStartupLocation = System.Windows.WindowStartupLocation.Manual;
            win.Left = HeadlessOffscreenX;
            win.Top = HeadlessOffscreenY;
            EnsureHeadlessSourceHook(win);
            var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            if (hwnd != IntPtr.Zero)
                AttachHeadlessHook(hwnd);
        }

        public static IntPtr HeadlessWndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_MOUSEACTIVATE)
            {
                handled = true;
                return (IntPtr)MA_NOACTIVATE;
            }
            if (msg == WM_SYSCOMMAND && (((int)wParam.ToInt64() & 0xFFF0) == SC_MINIMIZE))
            {
                handled = true;
                return IntPtr.Zero;
            }
            if (msg == WM_STYLECHANGING && wParam == (IntPtr)GWL_EXSTYLE && lParam != IntPtr.Zero)
            {
                var ss = Marshal.PtrToStructure<STYLESTRUCT>(lParam);
                ss.styleNew = (ss.styleNew & ~WS_EX_APPWINDOW) | WS_EX_NOACTIVATE;
                Marshal.StructureToPtr(ss, lParam, false);
                return IntPtr.Zero;
            }
            if (msg == WM_STYLECHANGING && wParam == (IntPtr)GWL_STYLE && lParam != IntPtr.Zero)
            {
                var ss = Marshal.PtrToStructure<STYLESTRUCT>(lParam);
                ss.styleNew &= ~(WS_MINIMIZEBOX | WS_MINIMIZE);
                Marshal.StructureToPtr(ss, lParam, false);
                return IntPtr.Zero;
            }
            if (msg == WM_WINDOWPOSCHANGING && lParam != IntPtr.Zero)
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                wp.flags |= SWP_NOACTIVATE;
                if ((wp.flags & SWP_NOMOVE) == 0)
                {
                    wp.x = HeadlessOffscreenX;
                    wp.y = HeadlessOffscreenY;
                }
                if ((wp.flags & SWP_NOZORDER) == 0)
                    wp.hwndInsertAfter = (IntPtr)1; // HWND_BOTTOM
                Marshal.StructureToPtr(wp, lParam, false);
            }
            return IntPtr.Zero;
        }

        /// <summary>The first visible top-level window with a title owned by the process, or zero.</summary>
        public static IntPtr FindMainWindow(int processId)
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (pid == processId && IsWindowVisible(h) && GetWindowTextLength(h) > 0) { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>Turns a top-level window into a borderless child of the host window.</summary>
        public static void Embed(IntPtr window, IntPtr host)
        {
            uint style = (uint)(long)GetWindowLongPtr(window, GWL_STYLE);
            style &= ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_MAXIMIZE | WS_MINIMIZE);
            style |= WS_CHILD | WS_VISIBLE;
            SetWindowLongPtr(window, GWL_STYLE, (IntPtr)unchecked((int)style));
            uint ex = (uint)(long)GetWindowLongPtr(window, GWL_EXSTYLE);
            ex &= ~(WS_EX_APPWINDOW | WS_EX_WINDOWEDGE | WS_EX_CLIENTEDGE | WS_EX_DLGMODALFRAME);
            SetWindowLongPtr(window, GWL_EXSTYLE, (IntPtr)unchecked((int)ex));
            SetParent(window, host);
            SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW | SWP_NOACTIVATE);
        }

        /// <summary>Fill the current monitor's work area without activating the game.</summary>
        public static void Unembed(IntPtr window, bool headless = false)
        {
            var info = new MonitorInfo { size = Marshal.SizeOf<MonitorInfo>() };
            bool located = GetMonitorInfo(MonitorFromWindow(window, 2), ref info);
            if (headless)
            {
                const uint SWP_HIDEWINDOW = 0x0080;
                SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_HIDEWINDOW);
                SetParent(window, IntPtr.Zero);
                uint hStyle = (uint)(long)GetWindowLongPtr(window, GWL_STYLE);
                hStyle &= ~(WS_CHILD | WS_VISIBLE | WS_MINIMIZEBOX | WS_MINIMIZE);
                hStyle |= WS_CAPTION | WS_SYSMENU | WS_THICKFRAME | WS_MAXIMIZEBOX;
                SetWindowLongPtr(window, GWL_STYLE, (IntPtr)unchecked((int)hStyle));
                uint hEx = (uint)(long)GetWindowLongPtr(window, GWL_EXSTYLE);
                hEx = (hEx & ~WS_EX_APPWINDOW) | WS_EX_NOACTIVATE;
                SetWindowLongPtr(window, GWL_EXSTYLE, (IntPtr)unchecked((int)hEx));
                var r = info.work;
                int w = Math.Max(1280, r.Right - r.Left);
                int h = Math.Max(800, r.Bottom - r.Top);
                SetWindowPos(window, (IntPtr)1 /* HWND_BOTTOM */, HeadlessOffscreenX, HeadlessOffscreenY, w, h,
                    SWP_FRAMECHANGED | SWP_NOACTIVATE | (located ? 0u : SWP_NOSIZE));
                SetWindowPos(window, (IntPtr)1 /* HWND_BOTTOM */, HeadlessOffscreenX, HeadlessOffscreenY, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW | SWP_NOACTIVATE);
                return;
            }
            SetParent(window, IntPtr.Zero);
            uint style = (uint)(long)GetWindowLongPtr(window, GWL_STYLE);
            style &= ~WS_CHILD;
            style |= WS_CAPTION | WS_SYSMENU | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_VISIBLE;
            SetWindowLongPtr(window, GWL_STYLE, (IntPtr)unchecked((int)style));
            uint ex = (uint)(long)GetWindowLongPtr(window, GWL_EXSTYLE);
            SetWindowLongPtr(window, GWL_EXSTYLE, (IntPtr)unchecked((int)(ex | WS_EX_APPWINDOW)));
            var rect = info.work;
            SetWindowPos(window, IntPtr.Zero, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
                SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW | SWP_NOACTIVATE | (located ? 0u : SWP_NOMOVE | SWP_NOSIZE));
        }

        public static void FitToClient(IntPtr window, IntPtr host)
        {
            GetClientRect(host, out var r);
            MoveWindow(window, 0, 0, r.Right - r.Left, r.Bottom - r.Top, true);
        }

        /// <summary>Moves a window out of sight without resizing it (a resize while the game loads its
        /// shaders crashes the 1.22.7 client).</summary>
        public static void Park(IntPtr window) =>
            SetWindowPos(window, IntPtr.Zero, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | 0x10 /* SWP_NOACTIVATE */);

        public static void SendToBottom(IntPtr window) =>
            SetWindowPos(window, (IntPtr)1 /* HWND_BOTTOM */, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | 0x10 /* SWP_NOACTIVATE */);

        public static void RequestClose(IntPtr window) => PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
        [StructLayout(LayoutKind.Sequential)] struct MonitorInfo { public int size; public RECT monitor, work; public uint flags; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
        [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
        [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h,
                                                   IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr hWnd);

        /// <summary>Whether two paths open one and the same file, however each is written.</summary>
        public static bool SameFile(string a, string b)
        {
            if (!System.IO.File.Exists(a) || !System.IO.File.Exists(b)) return false;
            using var first = Open(a);
            using var second = Open(b);
            return GetFileInformationByHandle(first, out var x) && GetFileInformationByHandle(second, out var y)
                && (x.Volume, x.IndexHigh, x.IndexLow) == (y.Volume, y.IndexHigh, y.IndexLow);

            static Microsoft.Win32.SafeHandles.SafeFileHandle Open(string path) => System.IO.File.OpenHandle(path,
                share: System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
        }
        [StructLayout(LayoutKind.Sequential, Pack = 4)] struct FileInformation
        {
            public uint Attributes; public ulong Created, Accessed, Written; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileInformation info);
    }
}
