using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>One line of the import preview: a setting that would change, in words.</summary>
    public class SettingChange
    {
        public string Key;
        public string Before, After;
        /// <summary>Permission-related (desktop operations, model calls): shown first, and never applied as-is.</summary>
        public bool Permission;
        public string Note;
    }

    /// <summary>
    /// Settings export, automatic backups and import with a preview. An imported file can never switch on a
    /// desktop operation or model calls by itself: desktop grants are dropped (the consent page has to be confirmed
    /// again on this device) and model banter arrives switched off.
    /// </summary>
    public static class SettingsTransfer
    {
        public const string BackupFolder = "backups";

        public static string Export(PetSettings s)
        {
            return SettingsStore.PrettyJson(Json.CreateSerializer().Serialize(s));
        }

        /// <summary>Reads a settings file for import (null + error when it isn't one).</summary>
        public static PetSettings Read(string text, out string error)
        {
            error = null;
            try
            {
                var ser = Json.CreateSerializer();
                if (!(ser.DeserializeObject(text) is Dictionary<string, object>)) { error = "不是设置文件（根不是 JSON 对象）"; return null; }
                var s = ser.Deserialize<PetSettings>(text);
                if (s == null) { error = "读不出设置"; return null; }
                return s;
            }
            catch (Exception ex) { error = "读不出设置：" + ex.Message; return null; }
        }

        /// <summary>
        /// What applying <paramref name="incoming"/> would change, permissions first. Also makes <paramref name="incoming"/>
        /// safe: desktop grants removed, model banter off (the preview says so).
        /// </summary>
        public static List<SettingChange> PrepareImport(PetSettings current, PetSettings incoming)
        {
            var changes = new List<SettingChange>();
            var ops = incoming.DesktopOps;
            int granted = ops != null && ops.Grants != null ? ops.Grants.Count(g => g != null && (g.Move || g.Open)) : 0;
            if (granted > 0 || (ops != null && ops.Consented))
                changes.Add(new SettingChange { Key = "桌面图标操作授权", Before = Describe(current.DesktopOps), After = "只读（文件里的 " + granted + " 项授权不导入）", Permission = true,
                    Note = "导入的授权不会生效，需要在本机打开“桌面图标操作授权”重新确认" });
            incoming.DesktopOps = current.DesktopOps ?? new DesktopOpsSettings();   // this device's own grants stay as they are
            if (incoming.ModelTalkEnabled || current.ModelTalkEnabled)
                changes.Add(new SettingChange { Key = "模型自主互动", Before = current.ModelTalkEnabled ? "开" : "关", After = "关", Permission = true,
                    Note = "导入后保持关闭，需要你在托盘菜单里重新打开" });
            incoming.ModelTalkEnabled = false;
            incoming.Version = PetSettings.CurrentVersion;
            incoming.Normalize();

            var ser = Json.CreateSerializer();
            var a = ser.DeserializeObject(ser.Serialize(current)) as Dictionary<string, object>;
            var b = ser.DeserializeObject(ser.Serialize(incoming)) as Dictionary<string, object>;
            foreach (var k in b.Keys.OrderBy(k => k))
            {
                if (k == "DesktopOps" || k == "ModelTalkEnabled" || k == "Version") continue;
                object va; a.TryGetValue(k, out va);
                var vb = b[k];
                var sa = Short(va); var sb = Short(vb);
                if (sa == sb) continue;
                bool perm = k == "ModelTalkProvider" || k == "ModelTalkModel" || k == "ModelTalkDailyCap" || k == "ModelTalkMinutes";
                changes.Add(new SettingChange { Key = k, Before = sa, After = sb, Permission = perm });
            }
            return changes.OrderByDescending(c => c.Permission).ToList();
        }

        public static string Describe(DesktopOpsSettings s)
        {
            if (s == null || !s.Consented) return "只读";
            return "可移动 " + s.CountMove + " 个、可打开 " + s.CountOpen + " 个";
        }

        private static string Short(object v)
        {
            if (v == null) return "（无）";
            if (v is string) { var s = (string)v; return s.Length > 60 ? s.Substring(0, 60) + "…" : s; }
            if (v is bool) return (bool)v ? "开" : "关";
            if (v is IDictionary) return ((IDictionary)v).Count + " 项";
            if (v is ICollection) return ((ICollection)v).Count + " 项";
            var txt = Json.CreateSerializer().Serialize(v);
            return txt.Length > 60 ? txt.Substring(0, 60) + "…" : txt;
        }

        /// <summary>Copies settings.json into backups\settings-yyyyMMdd-HHmmss.json and keeps the newest <paramref name="keep"/>.</summary>
        public static string Backup(string settingsPath, int keep, DateTime nowLocal)
        {
            if (keep <= 0 || !File.Exists(settingsPath)) return null;
            var dir = Path.Combine(Path.GetDirectoryName(settingsPath), BackupFolder);
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "settings-" + nowLocal.ToString("yyyyMMdd-HHmmss") + ".json");
            File.Copy(settingsPath, file, true);
            foreach (var old in Backups(settingsPath).Skip(keep)) { try { File.Delete(old); } catch (Exception) { } }
            return file;
        }

        /// <summary>Backups, newest first.</summary>
        public static List<string> Backups(string settingsPath)
        {
            var dir = Path.Combine(Path.GetDirectoryName(settingsPath), BackupFolder);
            if (!Directory.Exists(dir)) return new List<string>();
            return Directory.GetFiles(dir, "settings-*.json").OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();
        }
    }
}
