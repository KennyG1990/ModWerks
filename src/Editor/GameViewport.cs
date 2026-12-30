using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VsLive.Editor
{
    /// <summary>
    /// The editor's viewport: a host window that adopts the running game's window as a child and
    /// keeps it sized to the panel. The game keeps running in its own process.
    /// </summary>
    sealed class GameViewport : HwndHost
    {
        readonly IntPtr game;
        IntPtr host;

        public GameViewport(IntPtr gameWindow) => game = gameWindow;

        public IntPtr Game => game;

        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            host = Native.CreateWindowEx(0, "static", "", Native.WS_CHILD_VISIBLE_CLIP, 0, 0, 64, 64,
                                         parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Native.Embed(game, host);
            Native.FitToClient(game, host);
            return new HandleRef(this, host);
        }

        protected override void OnWindowPositionChanged(Rect rcBoundingBox)
        {
            base.OnWindowPositionChanged(rcBoundingBox);
            if (host != IntPtr.Zero && Native.IsWindow(game)) Native.FitToClient(game, host);
        }

        protected override void DestroyWindowCore(HandleRef hwnd) => Native.DestroyWindow(hwnd.Handle);
    }
}
