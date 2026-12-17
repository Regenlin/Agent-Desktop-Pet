using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace AgentPet.Core
{
    /// <summary>
    /// The ONLY code that changes the desktop: moves one item (IFolderView::SelectAndPositionItems with
    /// SVSI_POSITIONITEM) or opens one shortcut file (ShellExecute on the .lnk/.url itself, no command line, no
    /// arguments). Every call needs a <see cref="DesktopTicket"/> from <see cref="DesktopGate"/> for that exact item
    /// and operation; the item is looked up again by its full path at call time, so a renamed / replaced / vanished
    /// shortcut is never touched in its place. Reading stays in <see cref="DesktopIcons"/>.
    /// </summary>
    public static class DesktopIconWriter
    {
        public class MoveResult
        {
            public bool Ok;
            public int X, Y;        // position after the move (view coords), read back from Explorer
            public string Error;
        }

        /// <summary>For tests: replaces the Shell calls (path, x, y) → result. Null in the app.</summary>
        public static Func<string, int, int, MoveResult> TestMove;
        public static Func<string, string> TestOpen;
        /// <summary>Counts real write attempts (tests assert it stays 0 when the gate says no).</summary>
        public static int Attempts;

        /// <summary>
        /// Moves the item to (x, y). With <paramref name="expect"/> the item must still be there (±tolerance) or nothing
        /// is moved: someone else moved it meanwhile.
        /// </summary>
        public static MoveResult Move(DesktopTicket ticket, string path, int x, int y, int[] expect = null, int tolerance = 6)
        {
            if (ticket == null || ticket.Op != DesktopOp.Move || !string.Equals(ticket.Path, path, StringComparison.OrdinalIgnoreCase))
                return new MoveResult { Error = "没有这次移动的授权" };
            System.Threading.Interlocked.Increment(ref Attempts);
            if (TestMove != null) return TestMove(path, x, y);   // (tests check "expect" themselves)
            object shellWindows = null, disp = null, browser = null, view = null, folder = null;
            IntPtr pidls = IntPtr.Zero, pts = IntPtr.Zero;
            try
            {
                var t = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"));
                shellWindows = Activator.CreateInstance(t);
                object loc = 0, root = null;
                int hwnd;
                disp = ((DesktopIcons.IShellWindows)shellWindows).FindWindowSW(ref loc, ref root, DesktopIcons.SWC_DESKTOP, out hwnd, DesktopIcons.SWFO_NEEDDISPATCH);
                if (disp == null) return new MoveResult { Error = "找不到桌面窗口" };
                Guid sid = DesktopIcons.SID_STopLevelBrowser, iid = typeof(DesktopIcons.IShellBrowser).GUID;
                browser = ((DesktopIcons.IServiceProvider)disp).QueryService(ref sid, ref iid);
                DesktopIcons.IShellView sv;
                ((DesktopIcons.IShellBrowser)browser).QueryActiveShellView(out sv);
                view = sv;
                var fv2 = sv as DesktopIcons.IFolderView2;
                if (fv2 == null) return new MoveResult { Error = "桌面视图不支持定位图标" };
                if (fv2.GetAutoArrange() == 0) return new MoveResult { Error = "桌面开着“自动排列图标”，图标不能挪到指定位置" };
                Guid iidFolder = typeof(DesktopIcons.IShellFolder).GUID;
                object f;
                fv2.GetFolder(ref iidFolder, out f);
                folder = f;
                var sf = (DesktopIcons.IShellFolder)f;
                int count;
                fv2.ItemCount(DesktopIcons.SVGIO_ALLVIEW, out count);
                IntPtr found = IntPtr.Zero;
                for (int i = 0; i < count && found == IntPtr.Zero; i++)
                {
                    IntPtr pidl;
                    if (fv2.Item(i, out pidl) != 0 || pidl == IntPtr.Zero) continue;
                    if (string.Equals(DesktopIcons.DisplayName(sf, pidl, DesktopIcons.SHGDN_FORPARSING), path, StringComparison.OrdinalIgnoreCase)) found = pidl;
                    else Marshal.FreeCoTaskMem(pidl);
                }
                if (found == IntPtr.Zero) return new MoveResult { Error = "桌面上找不到这个图标了" };
                try
                {
                    if (expect != null)
                    {
                        DesktopIcons.POINT now;
                        if (fv2.GetItemPosition(found, out now) != 0) return new MoveResult { Error = "读不到图标位置" };
                        if (Math.Abs(now.X - expect[0]) > tolerance || Math.Abs(now.Y - expect[1]) > tolerance)
                            return new MoveResult { Error = "图标已经被挪动过了", X = now.X, Y = now.Y };
                    }
                    pidls = Marshal.AllocHGlobal(IntPtr.Size);
                    Marshal.WriteIntPtr(pidls, found);
                    pts = Marshal.AllocHGlobal(8);
                    Marshal.WriteInt32(pts, 0, x);
                    Marshal.WriteInt32(pts, 4, y);
                    int hr = fv2.SelectAndPositionItems(1, pidls, pts, SVSI_POSITIONITEM);
                    if (hr != 0) return new MoveResult { Error = "Explorer 拒绝移动（0x" + hr.ToString("X8") + "）" };
                    DesktopIcons.POINT after;
                    if (fv2.GetItemPosition(found, out after) != 0) return new MoveResult { Error = "移动后读不到位置" };
                    Repaint(sv);   // Explorer moves the item at once but draws it there only later: make it draw now
                    return new MoveResult { Ok = true, X = after.X, Y = after.Y };
                }
                finally { Marshal.FreeCoTaskMem(found); }
            }
            catch (Exception ex) { return new MoveResult { Error = ex.GetType().Name + ": " + ex.Message }; }
            finally
            {
                if (pidls != IntPtr.Zero) Marshal.FreeHGlobal(pidls);
                if (pts != IntPtr.Zero) Marshal.FreeHGlobal(pts);
                foreach (var o in new[] { folder, view, browser, disp, shellWindows })
                    if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
            }
        }

        /// <summary>Opens the item itself the way a double-click would (shortcut, folder, viewable file); never builds a command line. Null = ok, else the error.</summary>
        public static string Open(DesktopTicket ticket, string path)
        {
            if (ticket == null || ticket.Op != DesktopOp.Open || !string.Equals(ticket.Path, path, StringComparison.OrdinalIgnoreCase))
                return "没有这次打开的授权";
            if (!DesktopGate.CanOpen(path)) return "这种文件不能打开";
            System.Threading.Interlocked.Increment(ref Attempts);
            if (TestOpen != null) return TestOpen(path);
            if (!File.Exists(path) && !Directory.Exists(path)) return "文件不存在了";
            try
            {
                using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { }
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        /// <summary>Invalidates the desktop icon list so the moved icon is drawn at its new place right away (asynchronous: never waits on Explorer).</summary>
        private static void Repaint(DesktopIcons.IShellView sv)
        {
            try
            {
                IntPtr defView;
                sv.GetWindow(out defView);
                var lv = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
                if (lv == IntPtr.Zero) return;
                // The desktop switches its icon list's drawing off while it positions an item and only turns it back on
                // much later (so a push showed nothing, then a jump). Turning it back on right away lets the icon glide
                // with her hands; the timeout keeps a busy Explorer from ever stalling the pets.
                UIntPtr res;
                SendMessageTimeout(lv, WM_SETREDRAW, new UIntPtr(1), IntPtr.Zero, SMTO_ABORTIFHUNG, 200, out res);
                RedrawWindow(lv, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE);
            }
            catch (Exception) { }
        }

        private const uint RDW_INVALIDATE = 0x1, RDW_ERASE = 0x4;
        private const int WM_SETREDRAW = 0x000B;
        private const uint SMTO_ABORTIFHUNG = 0x2;
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr rgn, uint flags);

        private const uint SVSI_POSITIONITEM = 0x80;
    }
}
