using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>Phase 3, task 3: pause-all, full-screen hiding, performance log, settings export / backup / import.</summary>
    internal partial class PetAppContext
    {
        // ---------------- full screen ----------------
        private long _lastFullscreenCheck;
        private readonly HashSet<string> _fullscreenHidden = new HashSet<string>();
        private bool _fullscreenLogged;

        /// <summary>
        /// A full-screen app (game, video, slideshow) is in front: pets on that monitor are hidden until it goes away.
        /// Uses SHQueryUserNotificationState and the foreground window's monitor only; nothing is read from the screen.
        /// </summary>
        private void TickFullscreen(long now)
        {
            if (now - _lastFullscreenCheck < 1000) return;
            _lastFullscreenCheck = now;
            Rectangle? mon = null;
            if (_settings.HideInFullscreen)
            {
                int state;
                if (SHQueryUserNotificationState(out state) == 0 && (state == 2 || state == 3 || state == 4))
                {
                    var fg = GetForegroundWindow();
                    uint pid; GetWindowThreadProcessId(fg, out pid);
                    if (fg != IntPtr.Zero && pid != OwnPidValue) mon = Screen.FromHandle(fg).Bounds;
                }
            }
            if (mon != null && !_fullscreenLogged) { _fullscreenLogged = true; Log.Info("full-screen app in front: hiding pets on " + mon.Value); }
            if (mon == null && _fullscreenLogged) { _fullscreenLogged = false; Log.Info("full-screen app gone: pets back"); }
            foreach (var pet in _pets.Values)
            {
                var c = new Point(pet.Left + pet.Width / 2, pet.Top + pet.Height / 2);
                bool hide = mon != null && mon.Value.Contains(c);
                if (hide && pet.Visible) { pet.CancelTrip(now, null); pet.Hide(); _fullscreenHidden.Add(pet.Key); }
                else if (!hide && _fullscreenHidden.Remove(pet.Key) && !_settings.HiddenAll) { pet.Show(); pet.ForceRedraw(); }
            }
        }

        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        // ---------------- performance log ----------------
        private long _lastPerfLog;
        private TimeSpan _lastCpu;
        private DateTime _lastCpuAt;

        /// <summary>Every 10 minutes: CPU % since the last line, memory, pets, cached frames (for long-run checks).</summary>
        private void TickPerf(long now)
        {
            if (now - _lastPerfLog < 600000 && _lastPerfLog != 0) return;
            _lastPerfLog = now;
            try
            {
                using (var p = Process.GetCurrentProcess())
                {
                    var cpu = p.TotalProcessorTime; var at = DateTime.UtcNow;
                    if (_lastCpuAt != default(DateTime))
                    {
                        double pct = (cpu - _lastCpu).TotalMilliseconds / Math.Max(1, (at - _lastCpuAt).TotalMilliseconds) / Environment.ProcessorCount * 100;
                        Log.Info(string.Format("perf cpu={0:0.0}% ws={1}MB private={2}MB gdi={3} pets={4} frames={5}MB", pct, p.WorkingSet64 >> 20, p.PrivateMemorySize64 >> 20,
                            GetGuiResources(p.Handle, 0), _pets.Count, _cache.DecodedBytes >> 20));
                    }
                    _lastCpu = cpu; _lastCpuAt = at;
                }
            }
            catch (Exception) { }
        }

        [DllImport("user32.dll")] private static extern int GetGuiResources(IntPtr process, int flags);

        // ---------------- pause all ----------------
        private ToolStripMenuItem BuildPauseItem()
        {
            var item = new ToolStripMenuItem("全部暂停（不走动、不互动、不说闲话、不调用模型、不操作图标）", null, (s, e) => TogglePause()) { Checked = _settings.PauseAll };
            return item;
        }

        private void TogglePause()
        {
            _settings.PauseAll = !_settings.PauseAll;
            SaveSettings();
            if (_settings.PauseAll)
                foreach (var pet in _pets.Values.ToList()) pet.StopMoving(Now);
            Log.Info("pause all " + (_settings.PauseAll ? "on" : "off"));
        }

        // ---------------- settings backup / export / import ----------------
        private void InitPolish()
        {
            try
            {
                var f = SettingsTransfer.Backup(_settingsPath, _settings.SettingsBackups, DateTime.Now);
                if (f != null) Log.Info("settings backup " + Path.GetFileName(f));
            }
            catch (Exception ex) { Log.Error("settings backup failed: " + ex.Message); }
        }

        private ToolStripMenuItem BuildSettingsMenu()
        {
            var m = new ToolStripMenuItem("设置备份与恢复");
            m.DropDownItems.Add(new ToolStripMenuItem("导出设置到文件…", null, (s, e) => ExportSettings()));
            m.DropDownItems.Add(new ToolStripMenuItem("从文件导入设置…", null, (s, e) =>
            {
                using (var d = new OpenFileDialog { Filter = "设置文件 (*.json)|*.json", Title = "导入设置" })
                    if (d.ShowDialog() == DialogResult.OK) ImportSettings(d.FileName);
            }));
            var restore = new ToolStripMenuItem("从自动备份恢复");
            var backups = SettingsTransfer.Backups(_settingsPath);
            foreach (var b in backups.Take(10))
            {
                var file = b;
                var name = Path.GetFileNameWithoutExtension(file).Replace("settings-", "");
                DateTime t;
                var label = DateTime.TryParseExact(name, "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.None, out t) ? t.ToString("yyyy-MM-dd HH:mm:ss") + " 的备份" : name;
                restore.DropDownItems.Add(new ToolStripMenuItem(label, null, (s, e) => ImportSettings(file)));
            }
            if (backups.Count == 0) restore.DropDownItems.Add(new ToolStripMenuItem("（还没有备份；每次启动会自动备份一份）") { Enabled = false });
            m.DropDownItems.Add(restore);
            m.DropDownItems.Add(new ToolStripMenuItem("打开备份文件夹", null, (s, e) =>
            {
                var dir = Path.Combine(Path.GetDirectoryName(_settingsPath), SettingsTransfer.BackupFolder);
                Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", "\"" + dir + "\"");
            }));
            var hide = new ToolStripMenuItem("全屏应用在前面时自动隐藏角色", null, (s, e) => { _settings.HideInFullscreen = !_settings.HideInFullscreen; SaveSettings(); }) { Checked = _settings.HideInFullscreen };
            m.DropDownItems.Add(new ToolStripSeparator());
            m.DropDownItems.Add(hide);
            return m;
        }

        private void ExportSettings()
        {
            using (var d = new SaveFileDialog { Filter = "设置文件 (*.json)|*.json", FileName = "date-and-ai-设置-" + DateTime.Now.ToString("yyyyMMdd") + ".json", Title = "导出设置" })
            {
                if (d.ShowDialog() != DialogResult.OK) return;
                File.WriteAllText(d.FileName, SettingsTransfer.Export(_settings), new UTF8Encoding(false));
                Log.Info("settings exported");
                MessageBox.Show("已导出。\n注意：桌面图标授权会写在文件里作为记录，但导入到任何电脑（包括这台）时都不会生效，需要重新确认。", "导出设置");
            }
        }

        private void ImportSettings(string file)
        {
            string text, error;
            try { text = File.ReadAllText(file, Encoding.UTF8); }
            catch (Exception ex) { MessageBox.Show("读不了这个文件：" + ex.Message, "导入设置"); return; }
            var incoming = SettingsTransfer.Read(text, out error);
            if (incoming == null) { MessageBox.Show(error, "导入设置"); return; }
            var changes = SettingsTransfer.PrepareImport(_settings, incoming);
            if (changes.Count == 0) { MessageBox.Show("这个文件和现在的设置一样，没有要改的。", "导入设置"); return; }
            using (var f = new ImportPreviewForm(changes))
            {
                if (f.ShowDialog() != DialogResult.OK) return;
            }
            if (_chat != null && !_chat.IsDisposed && !_chat.ConfirmExitWhileBusy()) return;
            // Copy every setting over (the desktop grants of THIS device are kept, model banter stays off), save, restart.
            foreach (var p in typeof(PetSettings).GetProperties().Where(p => p.CanRead && p.CanWrite))
                p.SetValue(_settings, p.GetValue(incoming, null), null);
            SaveSettings();
            Log.Info("settings imported (" + changes.Count + " changes), restarting");
            RestartRequested = true;
            ExitApp();
        }
    }

    /// <summary>What an import would change, permission lines first; nothing changes until 应用.</summary>
    internal sealed class ImportPreviewForm : Form
    {
        public ImportPreviewForm(List<SettingChange> changes)
        {
            Text = "导入设置：预览";
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(720, 520);
            TopMost = true;
            var head = new Label { Dock = DockStyle.Top, Height = 54, Padding = new Padding(12, 10, 12, 0),
                Text = "下面是导入后会变化的设置。权限相关的（橙色）不会照搬：桌面图标授权要在本机重新确认，模型自主互动保持关闭。\r\n点“应用并重启”后桌宠会自动重启一次。" };
            var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable };
            list.Columns.Add("设置", 190); list.Columns.Add("现在", 170); list.Columns.Add("导入后", 170); list.Columns.Add("说明", 160);
            foreach (var c in changes)
            {
                var it = new ListViewItem(new[] { c.Key, c.Before, c.After, c.Note ?? "" });
                if (c.Permission) it.ForeColor = Color.DarkOrange;
                list.Items.Add(it);
            }
            var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 4, 12, 4) };
            host.Controls.Add(list);
            var ok = new Button { Text = "应用并重启", AutoSize = true, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
            buttons.Controls.Add(cancel); buttons.Controls.Add(ok);
            Controls.Add(host); Controls.Add(buttons); Controls.Add(head);
            AcceptButton = ok; CancelButton = cancel;
        }
    }
}
