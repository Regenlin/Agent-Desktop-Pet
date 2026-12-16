using System;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class LiveDesktopTests
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        /// <summary>Reads this machine's desktop through the Shell (read-only) and prints what it found.</summary>
        public static void TestReadDesktopIcons()
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (Exception) { }
            DesktopSnapshot s = null;
            var th = new System.Threading.Thread(() => s = DesktopIcons.Read());
            th.SetApartmentState(System.Threading.ApartmentState.STA); th.Start(); th.Join();
            Console.WriteLine("     desktop: error=" + (s.Error ?? "-") + " visible=" + s.IconsVisible + " iconSize=" + s.IconSize + " spacing=" + s.SpacingX + "x" + s.SpacingY + " items=" + s.Icons.Count + " explorerPid=" + s.ExplorerPid);
            foreach (var i in s.Icons.Take(200))
                Console.WriteLine("       " + i.Name + " | " + i.ParsingName + " | cell " + i.CellRect + " | icon " + i.IconRect);
            Assert.True(s.Error == null, "desktop view readable: " + s.Error);
        }
    }
}
