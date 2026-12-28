using System.Runtime.InteropServices;

namespace Klever;

sealed partial class Browser
{
    // Keep an ordinary resizable top-level window as far as Windows is
    // concerned. WebView2's existing app-region: drag supplies the native
    // caption gesture; Windows owns Snap previews, placement and restoration.
    const int WsCaption = 0x00C00000, WsSysMenu = 0x00080000,
        WsThickFrame = 0x00040000, WsMinimizeBox = 0x00020000,
        WsMaximizeBox = 0x00010000, WsPopup = unchecked((int)0x80000000);
    const int SnapStyles = WsCaption | WsSysMenu | WsThickFrame | WsMinimizeBox | WsMaximizeBox;
    const int WmNcCalcSize = 0x0083, WmNcHitTest = 0x0084, WmSysCommand = 0x0112;
    const int HtClient = 1;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style = (cp.Style & ~WsPopup) | SnapStyles;
            return cp;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        public NativeRect(Rectangle rect) => (Left, Top, Right, Bottom) =
            (rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern IntPtr SendFrameMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    // Called only by the isolated Windows smoke test. These are native frame
    // invariants, not a substitute for a physical mouse drag into a Snap zone.
    async Task VerifySnapFrame(List<string> log)
    {
        if ((GetWindowLong(Handle, -16) & (SnapStyles | WsPopup)) != SnapStyles)
            throw new Exception("Native Snap window styles");
        var state = WindowState;
        try
        {
            WindowState = FormWindowState.Normal;
            await Task.Delay(150);
            var original = Bounds;
            if (ClientSize != original.Size)
                throw new Exception($"Native caption/border visible: {ClientSize} vs {original.Size}");
            int Hit(int x, int y)
            {
                var screen = PointToScreen(new Point(x, y));
                int packed = unchecked((int)((uint)(ushort)screen.X | ((uint)(ushort)screen.Y << 16)));
                return (int)SendFrameMessage(Handle, WmNcHitTest, IntPtr.Zero, new IntPtr(packed));
            }
            if (Hit(0, 0) != 13 || Hit(ClientSize.Width - 1, ClientSize.Height - 1) != 17 ||
                Hit(ClientSize.Width / 2, ClientSize.Height / 2) != HtClient)
                throw new Exception("Custom frame hit testing");
            WindowState = FormWindowState.Maximized;
            await Task.Delay(150);
            var visible = RectangleToScreen(ClientRectangle);
            var work = Screen.FromControl(this).WorkingArea;
            if (visible != work)
                throw new Exception($"Maximized client: {visible} vs {work}");
            WindowState = FormWindowState.Normal;
            await Task.Delay(150);
            if (Bounds != original)
                throw new Exception($"Native restore: {Bounds} vs {original}");
            log.Add("Native Snap styles, custom frame hit test, maximize work area and restore OK");
        }
        finally { WindowState = state; }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcCalcSize && m.LParam != IntPtr.Zero)
        {
            // Remove the standard title bar/borders but keep their native
            // window styles. The first RECT is the proposed window rectangle
            // for both forms of WM_NCCALCSIZE.
            if (!full && IsZoomed(m.HWnd))
            {
                var proposed = Marshal.PtrToStructure<NativeRect>(m.LParam).ToRectangle();
                var work = Screen.FromRectangle(proposed).WorkingArea;
                // Maximized native windows can extend past the monitor by an
                // invisible resize frame. Never paint over the taskbar or a
                // neighbouring monitor, including negative screen coordinates.
                var client = Rectangle.Intersect(proposed, work);
                if (client.Width > 0 && client.Height > 0)
                    Marshal.StructureToPtr(new NativeRect(client), m.LParam, false);
            }
            m.Result = IntPtr.Zero;
            return;
        }

        // F11 is a separate, borderless fullscreen mode, not a Snap target.
        if (m.Msg == WmSysCommand && full &&
            (m.WParam.ToInt64() & 0xFFF0) is 0xF000 or 0xF010 or 0xF030)
        {
            m.Result = IntPtr.Zero;
            return;
        }

        base.WndProc(ref m);
        if (m.Msg != WmNcHitTest) return;
        // GET_X/Y_LPARAM: signed screen coordinates matter on left/top monitors.
        long point = m.LParam.ToInt64();
        var p = PointToClient(new Point(unchecked((short)point), unchecked((short)(point >> 16))));
        var rect = ClientRectangle;
        if (!rect.Contains(p)) return;
        int edge = Edge;
        if (edge == 0) { m.Result = HtClient; return; }
        bool l = p.X < edge, r = p.X >= rect.Width - edge,
            u = p.Y < edge, d = p.Y >= rect.Height - edge;
        // Only the existing thin frame is resizable. The browser's HTML
        // controls and tabs remain client content, not system caption buttons.
        m.Result = u ? (l ? 13 : r ? 14 : 12) : d ? (l ? 16 : r ? 17 : 15) : l ? 10 : r ? 11 : HtClient;
    }
}
