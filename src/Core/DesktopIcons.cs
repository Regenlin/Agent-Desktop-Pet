using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>One desktop item as Explorer's desktop view reports it (read-only snapshot).</summary>
    public class DesktopIcon
    {
        public string Name;          // display name, e.g. "Google Chrome"
        public string ParsingName;   // full path, e.g. C:\Users\x\Desktop\Google Chrome.lnk
        /// <summary>Icon image rectangle in physical screen pixels.</summary>
        public IntRect IconRect;
        /// <summary>Whole item cell (icon + label) in physical screen pixels.</summary>
        public IntRect CellRect;
        /// <summary>Item position inside the desktop view (IFolderView::GetItemPosition, physical px).</summary>
        public int ViewX, ViewY;
    }

    public class DesktopSnapshot
    {
        public List<DesktopIcon> Icons = new List<DesktopIcon>();
        public IntPtr ListView;       // SysListView32 that draws the icons
        public int ExplorerPid;
        public bool IconsVisible;     // "Show desktop icons" is on and the list view is visible
        public int IconSize;          // px, as reported by the view
        public int SpacingX, SpacingY;
        /// <summary>Screen position of the view's client origin (view coords + this = screen coords).</summary>
        public int OriginX, OriginY;
        /// <summary>"自动排列图标" / "将图标与网格对齐" (desktop right-click → 查看).</summary>
        public bool AutoArrange, SnapToGrid;
        public string Error;          // set when the desktop view couldn't be read
    }

    /// <summary>
    /// Reads desktop shortcut identities and positions through the documented Shell interfaces
    /// (IShellWindows.FindWindowSW(SWC_DESKTOP) → IShellBrowser → IShellView → IFolderView/IFolderView2).
    /// Only Get* methods are called: nothing is moved, selected, opened or rearranged, and the screen is never read.
    /// </summary>
    public static class DesktopIcons
    {
        public static DesktopSnapshot Read()
        {
            var snap = new DesktopSnapshot();
            object shellWindows = null, disp = null, browser = null, view = null, folder = null;
            try
            {
                var t = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"));
                shellWindows = Activator.CreateInstance(t);
                object loc = 0, root = null;   // CSIDL_DESKTOP, empty root
                int hwnd;
                disp = ((IShellWindows)shellWindows).FindWindowSW(ref loc, ref root, SWC_DESKTOP, out hwnd, SWFO_NEEDDISPATCH);
                if (disp == null) { snap.Error = "no desktop window"; return snap; }
                var sp = (IServiceProvider)disp;
                Guid sid = SID_STopLevelBrowser, iid = typeof(IShellBrowser).GUID;
                browser = sp.QueryService(ref sid, ref iid);
                IShellView sv;
                ((IShellBrowser)browser).QueryActiveShellView(out sv);
                view = sv;
                var fv = (IFolderView)sv;
                var fv2 = sv as IFolderView2;

                IntPtr defView;
                sv.GetWindow(out defView);
                snap.ListView = FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
                if (snap.ListView != IntPtr.Zero)
                {
                    uint pid;
                    GetWindowThreadProcessId(snap.ListView, out pid);
                    snap.ExplorerPid = (int)pid;
                }
                bool noIcons = false;
                if (fv2 != null)
                {
                    uint flags;
                    if (fv2.GetCurrentFolderFlags(out flags) == 0)
                    {
                        if ((flags & FWF_NOICONS) != 0) noIcons = true;
                        snap.SnapToGrid = (flags & FWF_SNAPTOGRID) != 0;
                    }
                    snap.AutoArrange = fv2.GetAutoArrange() == 0;   // S_OK = on, S_FALSE = off
                    int mode, size;
                    if (fv2.GetViewModeAndIconSize(out mode, out size) == 0) snap.IconSize = size;
                }
                snap.IconsVisible = !noIcons && snap.ListView != IntPtr.Zero && IsWindowVisible(snap.ListView);
                POINT spacing;
                fv.GetSpacing(out spacing);
                snap.SpacingX = spacing.X; snap.SpacingY = spacing.Y;

                Guid iidFolder = typeof(IShellFolder).GUID;
                object f;
                fv.GetFolder(ref iidFolder, out f);
                folder = f;
                var sf = (IShellFolder)f;
                int count;
                fv.ItemCount(SVGIO_ALLVIEW, out count);
                var origin = new POINT();
                if (snap.ListView != IntPtr.Zero) ClientToScreen(snap.ListView, ref origin);
                snap.OriginX = origin.X; snap.OriginY = origin.Y;
                int iconPx = snap.IconSize > 0 ? snap.IconSize : 48;
                for (int i = 0; i < count; i++)
                {
                    IntPtr pidl;
                    if (fv.Item(i, out pidl) != 0 || pidl == IntPtr.Zero) continue;
                    try
                    {
                        POINT pos;
                        if (fv.GetItemPosition(pidl, out pos) != 0) continue;
                        var icon = new DesktopIcon
                        {
                            Name = DisplayName(sf, pidl, SHGDN_NORMAL),
                            ParsingName = DisplayName(sf, pidl, SHGDN_FORPARSING),
                        };
                        icon.ViewX = pos.X; icon.ViewY = pos.Y;
                        int cx = origin.X + pos.X, cy = origin.Y + pos.Y;
                        icon.CellRect = new IntRect(cx, cy, Math.Max(iconPx, snap.SpacingX), Math.Max(iconPx, snap.SpacingY));
                        // IconSize is in 96-dpi units; the view draws it scaled for the monitor it sits on.
                        int phys = (int)Math.Round(iconPx * ScaleAt(cx + 4, cy + 4));
                        icon.IconRect = IconInCell(cx, cy, phys);
                        snap.Icons.Add(icon);
                    }
                    finally { Marshal.FreeCoTaskMem(pidl); }
                }
            }
            catch (Exception ex)
            {
                snap.Error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                foreach (var o in new[] { folder, view, browser, disp, shellWindows })
                    if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
            }
            return snap;
        }

        /// <summary>
        /// Icon image inside an item: its left edge is the item position and it starts a few px below it
        /// (measured on this machine: 150 %, medium icons → item (21,2), image (21,6) 72×72).
        /// </summary>
        public static IntRect IconInCell(int itemX, int itemY, int iconPhysPx)
        {
            return new IntRect(itemX, itemY + IconTopPad(iconPhysPx), iconPhysPx, iconPhysPx);
        }

        /// <summary>Gap between the item top and the icon image, scaled with the icon (4 px for a 72 px icon).</summary>
        public static int IconTopPad(int iconPhysPx) { return Math.Max(2, (int)Math.Round(iconPhysPx / 18.0)); }

        public static double ScaleAt(int x, int y)
        {
            try
            {
                var mon = MonitorFromPoint(new POINT { X = x, Y = y }, 2);
                uint dx, dy;
                if (GetDpiForMonitor(mon, 0, out dx, out dy) == 0 && dx > 0) return dx / 96.0;
            }
            catch (Exception) { }
            return 1.0;
        }

        /// <summary>
        /// True when another visible window covers any part of the icon (z-order above the desktop). Windows of
        /// <paramref name="ownPid"/> (the pets), cloaked, minimised and click-through windows don't count.
        /// Uses window rectangles only; the screen is never read.
        /// </summary>
        public static bool IsCovered(IntRect icon, IntPtr listView, int ownPid, out string coveredBy)
        {
            coveredBy = null;
            var desktopRoot = GetAncestor(listView, 2);
            string found = null;
            bool covered = false;
            EnumWindows((h, l) =>
            {
                if (h == desktopRoot) return false;   // everything below is behind the icons
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                if ((int)pid == ownPid) return true;
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                long ex = GetWindowLongPtr(h, -20).ToInt64();
                if ((ex & 0x20) != 0) return true;    // WS_EX_TRANSPARENT: click-through overlay
                RECT r;
                if (!GetWindowRect(h, out r) || r.Right <= r.Left || r.Bottom <= r.Top) return true;
                if (r.Left < icon.Right && icon.X < r.Right && r.Top < icon.Bottom && icon.Y < r.Bottom)
                {
                    var sb = new StringBuilder(128);
                    GetClassName(h, sb, sb.Capacity);
                    found = sb.ToString();
                    covered = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            coveredBy = found;
            return covered;
        }

        public static bool IsWindowAlive(IntPtr h) { return h != IntPtr.Zero && IsWindow(h); }

        private delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr mon, int type, out uint dx, out uint dy);

        internal static string DisplayName(IShellFolder sf, IntPtr pidl, uint flags)
        {
            STRRET sr;
            if (sf.GetDisplayNameOf(pidl, flags, out sr) != 0) return null;
            var sb = new StringBuilder(1024);
            if (StrRetToBuf(ref sr, pidl, sb, sb.Capacity) != 0) return null;
            return sb.ToString();
        }

        // ---------------- interop ----------------
        internal const int SWC_DESKTOP = 8, SWFO_NEEDDISPATCH = 1;
        internal const uint SVGIO_ALLVIEW = 2, SHGDN_NORMAL = 0, SHGDN_FORPARSING = 0x8000, FWF_NOICONS = 0x1000, FWF_SNAPTOGRID = 0x4;
        internal static readonly Guid SID_STopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Explicit, Size = 272)]
        internal struct STRRET { [FieldOffset(0)] public uint uType; }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrRetToBuf(ref STRRET pstr, IntPtr pidl, StringBuilder buf, int cch);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);

        [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        internal interface IShellWindows
        {
            int Count { get; }
            [return: MarshalAs(UnmanagedType.IDispatch)] object Item(object index);
            [return: MarshalAs(UnmanagedType.IUnknown)] object _NewEnum();
            void Register(object pid, int hwnd, int swClass, out int cookie);
            void RegisterPending(int threadId, ref object loc, ref object locRoot, int swClass, out int cookie);
            void Revoke(int cookie);
            void OnNavigate(int cookie, ref object loc);
            void OnActivated(int cookie, bool active);
            [return: MarshalAs(UnmanagedType.IDispatch)]
            object FindWindowSW(ref object loc, ref object locRoot, int swClass, out int hwnd, int swfwOptions);
        }

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IServiceProvider
        {
            [return: MarshalAs(UnmanagedType.IUnknown)] object QueryService(ref Guid service, ref Guid riid);
        }

        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellBrowser
        {
            void GetWindow(out IntPtr hwnd);
            void ContextSensitiveHelp(bool enter);
            void InsertMenusSB(IntPtr a, IntPtr b);
            void SetMenuSB(IntPtr a, IntPtr b, IntPtr c);
            void RemoveMenusSB(IntPtr a);
            void SetStatusTextSB(IntPtr a);
            void EnableModelessSB(bool a);
            void TranslateAcceleratorSB(IntPtr a, short b);
            void BrowseObject(IntPtr a, uint b);
            void GetViewStateStream(uint a, out IntPtr b);
            void GetControlWindow(uint a, out IntPtr b);
            void SendControlMsg(uint a, uint b, IntPtr c, IntPtr d, out IntPtr e);
            void QueryActiveShellView(out IShellView view);
        }

        [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellView
        {
            void GetWindow(out IntPtr hwnd);
        }

        [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFolderView
        {
            [PreserveSig] int GetCurrentViewMode(out uint mode);
            [PreserveSig] int SetCurrentViewMode(uint mode);            // never called
            [PreserveSig] int GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            [PreserveSig] int Item(int index, out IntPtr pidl);
            [PreserveSig] int ItemCount(uint flags, out int count);
            [PreserveSig] int Items(uint flags, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetSelectionMarkedItem(out int item);
            [PreserveSig] int GetFocusedItem(out int item);
            [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT pt);
            [PreserveSig] int GetSpacing(out POINT pt);
        }

        [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFolderView2
        {
            // IFolderView (same order; inherited slots must be declared again in classic COM interop)
            [PreserveSig] int GetCurrentViewMode(out uint mode);
            [PreserveSig] int SetCurrentViewMode(uint mode);
            [PreserveSig] int GetFolder(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            [PreserveSig] int Item(int index, out IntPtr pidl);
            [PreserveSig] int ItemCount(uint flags, out int count);
            [PreserveSig] int Items(uint flags, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetSelectionMarkedItem(out int item);
            [PreserveSig] int GetFocusedItem(out int item);
            [PreserveSig] int GetItemPosition(IntPtr pidl, out POINT pt);
            [PreserveSig] int GetSpacing(out POINT pt);
            [PreserveSig] int GetDefaultSpacing(out POINT pt);
            [PreserveSig] int GetAutoArrange();
            [PreserveSig] int SelectItem(int item, uint flags);
            [PreserveSig] int SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint flags);
            // IFolderView2
            [PreserveSig] int SetGroupBy(IntPtr key, bool ascending);
            [PreserveSig] int GetGroupBy(IntPtr key, out bool ascending);
            [PreserveSig] int SetViewProperty(IntPtr pidl, IntPtr key, IntPtr value);
            [PreserveSig] int GetViewProperty(IntPtr pidl, IntPtr key, IntPtr value);
            [PreserveSig] int SetTileViewProperties(IntPtr pidl, string props);
            [PreserveSig] int SetExtendedTileViewProperties(IntPtr pidl, string props);
            [PreserveSig] int SetText(int type, string text);
            [PreserveSig] int SetCurrentFolderFlags(uint mask, uint flags);
            [PreserveSig] int GetCurrentFolderFlags(out uint flags);
            [PreserveSig] int GetSortColumnCount(out int count);
            [PreserveSig] int SetSortColumns(IntPtr cols, int count);
            [PreserveSig] int GetSortColumns(IntPtr cols, int count);
            [PreserveSig] int GetItem(int item, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetVisibleItem(int start, bool previous, out int item);
            [PreserveSig] int GetSelectedItem(int start, out int item);
            [PreserveSig] int GetSelection(bool noneImpliesFolder, out IntPtr ppsia);
            [PreserveSig] int GetSelectionState(IntPtr pidl, out uint flags);
            [PreserveSig] int InvokeVerbOnSelection(string verb);
            [PreserveSig] int SetViewModeAndIconSize(int mode, int size);
            [PreserveSig] int GetViewModeAndIconSize(out int mode, out int size);
        }

        [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellFolder
        {
            [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr bc, string name, out uint eaten, out IntPtr pidl, ref uint attrs);
            [PreserveSig] int EnumObjects(IntPtr hwnd, uint flags, out IntPtr ppenum);
            [PreserveSig] int BindToObject(IntPtr pidl, IntPtr bc, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr bc, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
            [PreserveSig] int CreateViewObject(IntPtr hwnd, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetAttributesOf(uint cidl, IntPtr apidl, ref uint attrs);
            [PreserveSig] int GetUIObjectOf(IntPtr hwnd, uint cidl, IntPtr apidl, ref Guid riid, IntPtr reserved, out IntPtr ppv);
            [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, out STRRET name);
        }
    }
}
