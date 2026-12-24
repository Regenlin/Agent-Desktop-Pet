using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// Finds an agent's own visible window and the chat input box in it.
    /// Window rectangles come from Win32; the input box from UI Automation, reading only control type, bounds,
    /// focusability and focus — never a control's name or text. Nothing is clicked, typed or changed.
    /// </summary>
    internal static class AgentWindows
    {
        public class Found
        {
            public IntPtr Window;
            public IntRect WindowRect;
            public IntRect Box;
            public string Note;
            /// <summary>The box's UI Automation element, kept to re-read its bounds while she sits on it.</summary>
            public AutomationElement Element;
        }

        /// <summary>Largest visible, not minimised top-level window owned by one of the pids, or zero.</summary>
        public static IntPtr MainWindow(ICollection<int> pids, out IntRect rect)
        {
            IntPtr best = IntPtr.Zero; long bestArea = 0; IntRect bestRect = null;
            EnumWindows((h, l) =>
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains((int)pid)) return true;
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                RECT r;
                if (!GetWindowRect(h, out r)) return true;
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (r.Right - r.Left < 300 || r.Bottom - r.Top < 200 || area <= bestArea) return true;
                best = h; bestArea = area; bestRect = new IntRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
                return true;
            }, IntPtr.Zero);
            rect = bestRect;
            return best;
        }

        public static IntRect WindowRect(IntPtr h)
        {
            RECT r;
            if (h == IntPtr.Zero || !IsWindow(h) || !IsWindowVisible(h) || IsIconic(h) || !GetWindowRect(h, out r)) return null;
            return new IntRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }

        /// <summary>
        /// True when a window above the agent's window (in z-order) overlaps the box. Pets (ownPid), cloaked,
        /// minimised and click-through windows don't count. Window rectangles only.
        /// </summary>
        public static bool IsCovered(IntRect box, IntPtr agentWindow, int ownPid, out string coveredBy)
        {
            string found = null; bool covered = false;
            EnumWindows((h, l) =>
            {
                if (h == agentWindow) return false;   // everything after is below it
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                if ((int)pid == ownPid) return true;
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                long ex = GetWindowLongPtr(h, -20).ToInt64();
                if ((ex & 0x20) != 0) return true;
                RECT r;
                if (!GetWindowRect(h, out r) || r.Right <= r.Left || r.Bottom <= r.Top) return true;
                if (r.Left < box.Right && box.X < r.Right && r.Top < box.Bottom && box.Y < r.Bottom)
                {
                    var sb = new StringBuilder(128);
                    GetClassName(h, sb, sb.Capacity);
                    found = sb.ToString(); covered = true; return false;
                }
                return true;
            }, IntPtr.Zero);
            coveredBy = found;
            return covered;
        }

        /// <summary>Edit controls under the window (UI Automation; type/bounds/focus only). Call on an STA thread.</summary>
        public static List<InputBoxCandidate> EditBoxes(IntPtr window)
        {
            var list = new List<InputBoxCandidate>();
            var root = AutomationElement.FromHandle(window);
            var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
            // Chromium-based apps build their accessibility tree on the first request; ask twice.
            AutomationElementCollection found = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                found = root.FindAll(TreeScope.Descendants, cond);
                if (found.Count > 0) break;
                Thread.Sleep(400);
            }
            foreach (AutomationElement e in found)
            {
                try
                {
                    var c = e.Current;
                    var b = c.BoundingRectangle;
                    if (b.IsEmpty || double.IsInfinity(b.Width) || b.Width <= 0) continue;
                    list.Add(new InputBoxCandidate
                    {
                        Rect = new IntRect((int)Math.Round(b.X), (int)Math.Round(b.Y), (int)Math.Round(b.Width), (int)Math.Round(b.Height)),
                        Focusable = c.IsKeyboardFocusable, Enabled = c.IsEnabled, Password = c.IsPassword, HasFocus = c.HasKeyboardFocus,
                        Source = e,
                    });
                }
                catch (ElementNotAvailableException) { }
            }
            return list;
        }

        /// <summary>
        /// Looks the box up on a background STA thread and calls back on the UI thread via <paramref name="post"/>.
        /// Gives up after a few seconds (a hung app never blocks the pets).
        /// </summary>
        public static void LocateAsync(ICollection<int> pids, int minWidth, Action<Action> post, Action<Found> done)
        {
            IntRect wr;
            var h = MainWindow(pids, out wr);
            if (h == IntPtr.Zero) { done(new Found { Note = "no visible window" }); return; }
            var t = new Thread(() =>
            {
                var f = new Found { Window = h, WindowRect = wr };
                try
                {
                    var boxes = EditBoxes(h);
                    var pick = InputBoxes.PickCandidate(boxes, wr, minWidth);
                    if (pick != null) { f.Box = pick.Rect; f.Element = pick.Source as AutomationElement; }
                    f.Note = boxes.Count + " edit boxes";
                }
                catch (Exception ex) { f.Note = "ui automation: " + ex.GetType().Name; }
                post(() => done(f));
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        /// <summary>
        /// Re-reads the box she sits on (bounds only) in the background: from its element when that still works,
        /// else by looking for the chat box in the window again. Box stays null when it can't be found.
        /// </summary>
        public static void TrackAsync(IntPtr window, IntRect windowRect, AutomationElement element, int minWidth, Action<Action> post, Action<Found> done)
        {
            var t = new Thread(() =>
            {
                var f = new Found { Window = window, WindowRect = windowRect, Element = element };
                try
                {
                    if (element != null)
                    {
                        try
                        {
                            var c = element.Current;
                            var b = c.BoundingRectangle;
                            if (!b.IsEmpty && !double.IsInfinity(b.Width) && b.Width > 0 && b.Height > 0 && !c.IsOffscreen)
                                f.Box = new IntRect((int)Math.Round(b.X), (int)Math.Round(b.Y), (int)Math.Round(b.Width), (int)Math.Round(b.Height));
                        }
                        catch (ElementNotAvailableException) { }
                    }
                    if (f.Box == null)
                    {
                        var pick = InputBoxes.PickCandidate(EditBoxes(window), windowRect, minWidth);
                        if (pick != null) { f.Box = pick.Rect; f.Element = pick.Source as AutomationElement; }
                    }
                }
                catch (Exception ex) { f.Note = "ui automation: " + ex.GetType().Name; }
                post(() => done(f));
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        /// <summary>
        /// Whether the window shows a running mark (<see cref="RunningMarks"/>). Reads name and class of its buttons in
        /// one request, on a background thread; only the yes/no leaves this method (null = couldn't be read).
        /// </summary>
        public static void ScanRunningAsync(IntPtr window, Action<bool?> done)
        {
            var t = new Thread(() =>
            {
                bool? running = null;
                try
                {
                    var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None, TreeScope = TreeScope.Element };
                    cache.Add(AutomationElement.NameProperty);
                    cache.Add(AutomationElement.ClassNameProperty);
                    var root = AutomationElement.FromHandle(window);
                    using (cache.Activate())
                    {
                        bool any = false;
                        foreach (AutomationElement e in root.FindAll(TreeScope.Descendants,
                                     new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
                            if (RunningMarks.IsMark(e.Cached.Name, e.Cached.ClassName)) { any = true; break; }
                        running = any;
                    }
                }
                catch (Exception) { }
                done(running);
            });
            t.IsBackground = true;
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        /// <summary>The foreground window is this window (or one of its owned popups).</summary>
        public static bool IsForeground(IntPtr window)
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            return fg == window || GetAncestor(fg, 3) == window;   // GA_ROOTOWNER
        }

        /// <summary>System-wide time of the last key or mouse input (GetLastInputInfo). Says nothing about which key.</summary>
        public static uint LastInputTick()
        {
            var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
            return GetLastInputInfo(ref li) ? li.dwTime : 0;
        }

        /// <summary>Whether Enter / Shift are held right now (key state only; nothing about other keys or text).</summary>
        public static bool EnterDown() { return (GetAsyncKeyState(0x0D) & 0x8000) != 0; }
        public static bool ShiftDown() { return (GetAsyncKeyState(0x10) & 0x8000) != 0; }
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

        [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO li);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);

        private delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int idx);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    }
}
