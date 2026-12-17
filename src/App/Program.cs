using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    internal static class Program
    {
        public const string DragAddonPrefix = "角色拖拽反馈_";
        public const string ShakeAddonPrefix = "角色摇晕反馈_";

        [STAThread]
        private static int Main(string[] args)
        {
            string settingsPath = SettingsStore.DefaultPath();
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "--settings") settingsPath = Path.GetFullPath(args[i + 1]);

            bool createdNew;
            bool restart = false;
            using (var mutex = new Mutex(true, "AgentDesktopPet.SingleInstance." + settingsPath.ToLowerInvariant().GetHashCode(), out createdNew))
            {
                RemoteCommands.UseChannelFor(settingsPath);
                int command = RemoteCommands.Parse(args);
                if (!createdNew)
                {
                    // Already running: forward the command (default: show all pets) and quit.
                    RemoteCommands.Send(command == 0 ? RemoteCommands.Show : command);
                    return 0;
                }
                if (command == RemoteCommands.Exit) return 0; // nothing to stop

                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
                Log.FilePath = Path.Combine(Path.GetDirectoryName(settingsPath), "pet.log");
                Native.EnablePerMonitorDpi();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Error("ui exception: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("fatal: " + e.ExceptionObject);

                var settings = SettingsStore.Load(settingsPath);
                var root = AssetCatalog.FindAssetRoot(settings.AssetRoot, AppDomain.CurrentDomain.BaseDirectory);
                if (root == null)
                {
                    MessageBox.Show("找不到素材目录“角色动作素材_vN”（需包含 manifest.json）。\n请在设置文件里填写 AssetRoot：\n" + settingsPath,
                        "date and ai", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    SettingsStore.Save(settingsPath, settings);
                    return 2;
                }
                AssetCatalog catalog;
                try { catalog = AssetCatalog.Load(root); }
                catch (Exception ex)
                {
                    MessageBox.Show("素材 manifest 读取失败：" + ex.Message, "date and ai", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 3;
                }
                // Add-on: pick-up animations (角色拖拽反馈_vN), read in place on top of the base pack.
                try
                {
                    var drag = AssetCatalog.FindAddonRoot(DragAddonPrefix, Path.GetDirectoryName(root));
                    int n = catalog.ApplyPatch(drag);
                    if (n > 0) Log.Info("drag animations: " + n + " from " + drag);
                }
                catch (Exception ex) { Log.Error("drag add-on not loaded: " + ex.Message); }
                try
                {
                    var shake = AssetCatalog.FindAddonRoot(ShakeAddonPrefix, Path.GetDirectoryName(root));
                    int n = catalog.ApplyPatch(shake);
                    if (n > 0) Log.Info("shake-dizzy animations: " + n + " from " + shake);
                }
                catch (Exception ex) { Log.Error("shake-dizzy add-on not loaded: " + ex.Message); }
                // Extension packs, oldest first, read in place: v5 第二阶段增补 (mention reactions, speaking, Gemini's
                // summon / supervise), v6 上下行走增补 (walk_up / walk_down), ...
                foreach (var ext in AssetCatalog.FindExtensionRoots("角色动作素材_", Path.GetDirectoryName(root)))
                {
                    try
                    {
                        int n = catalog.ApplyPatch(ext, AssetCatalog.ExtensionManifest);
                        if (n > 0) Log.Info("extension animations: " + n + " from " + ext);
                    }
                    catch (Exception ex) { Log.Error("extension animations not loaded from " + ext + ": " + ex.Message); }
                }
                SettingsStore.Save(settingsPath, settings); // writes defaults on first run

                var ctx = new PetAppContext(settingsPath, settings, catalog);
                if (command != 0 && command != RemoteCommands.Show) ctx.HandleCommand(command);
                Application.Run(ctx);
                restart = ctx.RestartRequested;
            }
            // Asset version switched: start again once the single-instance lock is released.
            if (restart)
            {
                try { System.Diagnostics.Process.Start(Application.ExecutablePath, string.Join(" ", Array.ConvertAll(args, a => "\"" + a + "\""))); }
                catch (Exception ex) { Log.Error("restart failed: " + ex.Message); }
            }
            return 0;
        }
    }
}
