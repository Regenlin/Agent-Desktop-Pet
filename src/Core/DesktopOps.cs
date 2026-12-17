using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>
    /// What the user allowed for ONE desktop item (identified by its full parsing path). Nothing here is ever
    /// granted by default: a new install and an upgraded settings file have no grants (read-only).
    /// </summary>
    public class DesktopGrant
    {
        public string Path { get; set; }
        public string Name { get; set; }
        /// <summary>May move / rearrange this shortcut (its original position is journalled and can be restored).</summary>
        public bool Move { get; set; }
        /// <summary>May open this shortcut. Without <see cref="AutoOpen"/> she asks first, every time.</summary>
        public bool Open { get; set; }
        /// <summary>Open this one shortcut without asking (only when the user started it, see DesktopGate).</summary>
        public bool AutoOpen { get; set; }
    }

    /// <summary>Desktop-operation permissions. Default: read-only (no consent, no grants).</summary>
    public class DesktopOpsSettings
    {
        /// <summary>The user read the consent page and confirmed it on this device.</summary>
        public bool Consented { get; set; }
        /// <summary>Device the consent was given on (see DeviceIdentity); grants from another device never apply.</summary>
        public string DeviceId { get; set; }
        public DateTime ConsentUtc { get; set; }
        public List<DesktopGrant> Grants { get; set; }
        /// <summary>Idle pets may push an icon they are allowed to move by themselves (off: only when you ask).</summary>
        public bool PushAutonomous { get; set; }
        /// <summary>自由活动, second half: idle pets may open, by themselves, an item ticked "打开时不用问" (never anything else).</summary>
        public bool OpenAutonomous { get; set; }
        /// <summary>Share of autonomous icon visits that become a push or an open (自由活动).</summary>
        public double PushShare { get; set; }
        /// <summary>At most one autonomous open per this many minutes (a window popping up is the most intrusive thing she does).</summary>
        public int OpenCooldownMinutes { get; set; }

        /// <summary>
        /// 推完放回去: an icon a pet pushed by herself is pushed back home after this many minutes, and until it is back
        /// nobody pushes anything new (0 = off: pushed icons stay where they are). Not used in 乾坤大挪移.
        /// </summary>
        public int ReturnAfterMinutes { get; set; }
        /// <summary>
        /// 乾坤大挪移: idle pets push ANY desktop icon (not only the whitelist), one after another, and never put them back.
        /// Moves only (never opens), never for a model's plan, bound to the device it was switched on.
        /// </summary>
        public bool Chaos { get; set; }
        public string ChaosDeviceId { get; set; }
        public DateTime ChaosUtc { get; set; }

        /// <summary>自由活动 is on (either half, or 乾坤大挪移).</summary>
        public bool FreeRoam { get { return PushAutonomous || OpenAutonomous || Chaos; } }

        public bool ChaosOn(string deviceId)
        {
            return Chaos && !string.IsNullOrEmpty(ChaosDeviceId) && string.Equals(ChaosDeviceId, deviceId, StringComparison.OrdinalIgnoreCase);
        }

        public DesktopOpsSettings()
        {
            Grants = new List<DesktopGrant>();
            PushShare = 0.25;
            OpenCooldownMinutes = 30;
            ReturnAfterMinutes = 10;
        }

        public DesktopGrant GrantFor(string path)
        {
            if (string.IsNullOrEmpty(path) || Grants == null) return null;
            return Grants.FirstOrDefault(g => g != null && string.Equals(g.Path, path, StringComparison.OrdinalIgnoreCase));
        }

        public int CountMove { get { return Grants == null ? 0 : Grants.Count(g => g != null && g.Move); } }
        public int CountOpen { get { return Grants == null ? 0 : Grants.Count(g => g != null && g.Open); } }

        public void Normalize()
        {
            if (Grants == null) Grants = new List<DesktopGrant>();
            Grants.RemoveAll(g => g == null || string.IsNullOrEmpty(g.Path) || !(g.Move || g.Open));
            foreach (var g in Grants)
            {
                if (!g.Open) g.AutoOpen = false;
                if (g.Open && !DesktopGate.CanOpen(g.Path)) { g.Open = false; g.AutoOpen = false; }
            }
            Grants.RemoveAll(g => !(g.Move || g.Open));
            if (PushShare < 0 || PushShare > 1 || double.IsNaN(PushShare)) PushShare = 0.25;
            if (OpenCooldownMinutes < 5 || OpenCooldownMinutes > 1440) OpenCooldownMinutes = 30;
            if (!Consented) { PushAutonomous = false; OpenAutonomous = false; }
            if (ReturnAfterMinutes < 0 || ReturnAfterMinutes > 1440) ReturnAfterMinutes = 10;
            if (ReturnAfterMinutes > 0 && ReturnAfterMinutes < 2) ReturnAfterMinutes = 2;
            if (string.IsNullOrEmpty(ChaosDeviceId)) Chaos = false;
            if (!Chaos) ChaosDeviceId = null;
        }
    }

    public enum DesktopOp { Move, Open }

    /// <summary>Who wants the operation: you (menu), the local rules (idle behaviour), or a model's plan.</summary>
    public enum OpInitiator { User, Autonomous, Model }

    public enum GateVerdict { Allow, Ask, Deny }

    /// <summary>Proof that the gate allowed ONE operation on ONE item; the writer refuses anything else.</summary>
    public sealed class DesktopTicket
    {
        internal DesktopTicket(DesktopOp op, string path) { Op = op; Path = path; }
        public DesktopOp Op { get; private set; }
        public string Path { get; private set; }
    }

    public class GateResult
    {
        public GateVerdict Verdict;
        public string Reason;          // why it was denied / asked (Chinese, for logs and bubbles)
        public DesktopTicket Ticket;   // only with Allow
    }

    /// <summary>
    /// The permission layer every desktop write / open goes through, at the moment it happens (not when it was
    /// planned). Default deny: no consent, another device, no grant for this exact item, or the wrong kind of grant.
    /// A model can never open anything and can only propose a move the user also allowed autonomous pets to make.
    /// </summary>
    public static class DesktopGate
    {
        public static GateResult Check(DesktopOpsSettings s, string deviceId, DesktopOp op, string path, OpInitiator who)
        {
            // 乾坤大挪移: any item may be moved by you or by an idle pet (a model's plan still only gets the whitelist).
            if (s != null && op == DesktopOp.Move && who != OpInitiator.Model && s.ChaosOn(deviceId) && !string.IsNullOrEmpty(path)) return Allow(op, path);
            if (s == null || !s.Consented) return Deny("还没有授权任何桌面操作（只读模式）");
            if (string.IsNullOrEmpty(s.DeviceId) || !string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                return Deny("授权来自另一台设备或旧设置，需要在本机重新确认");
            var g = s.GrantFor(path);
            if (g == null) return Deny("这个图标不在授权名单里");
            if (op == DesktopOp.Move)
            {
                if (!g.Move) return Deny("这个图标没有授权移动");
                if (who != OpInitiator.User && !s.PushAutonomous) return Deny("没有允许角色自己去推图标");
                return Allow(op, g.Path);
            }
            // Open
            if (!g.Open) return Deny("这个图标没有授权打开");
            if (!CanOpen(g.Path)) return Deny("这种文件不能让角色打开（程序、脚本、安装包等）");
            if (who == OpInitiator.Model) return Deny("模型不能打开任何东西");
            if (who == OpInitiator.Autonomous)
            {
                // 自由活动: only items ticked "不用问", never an ask card out of the blue.
                if (!s.OpenAutonomous) return Deny("自由活动里没有允许自己打开");
                if (!g.AutoOpen) return Deny("自己去打开只限勾了“打开时不用问”的");
                return Allow(op, g.Path);
            }
            if (g.AutoOpen) return Allow(op, g.Path);
            return new GateResult { Verdict = GateVerdict.Ask, Reason = "打开前需要你确认" };
        }

        /// <summary>The user answered "允许" on the ask card: re-check everything (it may have been revoked meanwhile).</summary>
        public static GateResult Confirmed(DesktopOpsSettings s, string deviceId, string path)
        {
            var r = Check(s, deviceId, DesktopOp.Open, path, OpInitiator.User);
            if (r.Verdict == GateVerdict.Ask) return Allow(DesktopOp.Open, s.GrantFor(path).Path);
            return r;
        }

        /// <summary>"立即撤销全部桌面操作权限": back to read-only. The move journal (original positions) is kept.</summary>
        public static void RevokeAll(DesktopOpsSettings s)
        {
            if (s == null) return;
            s.Consented = false;
            s.DeviceId = null;
            s.PushAutonomous = false;
            s.OpenAutonomous = false;
            s.Chaos = false;
            s.ChaosDeviceId = null;
            if (s.Grants != null) s.Grants.Clear();
        }

        /// <summary>Kinds of file a pet may open: things to look at (pictures, documents, music, video), never programs or scripts.</summary>
        public static readonly string[] ViewableExtensions =
        {
            ".txt", ".md", ".log", ".pdf", ".rtf", ".doc", ".docx", ".xls", ".xlsx", ".csv", ".ppt", ".pptx", ".odt", ".ods", ".odp",
            ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".heic", ".svg", ".psd",
            ".mp3", ".wav", ".flac", ".m4a", ".ogg", ".mid", ".midi", ".mp4", ".mkv", ".mov", ".avi", ".webm", ".wmv",
        };

        /// <summary>
        /// May be opened at all (still needs the per-item grant): .lnk / .url shortcuts, folders and viewable files.
        /// Programs, scripts, installers, archives, macro documents and shell objects (Recycle Bin…) never.
        /// </summary>
        public static bool CanOpen(string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith("::") || path.IndexOf(':', 2) >= 0) return false;
            if (IsShortcut(path)) return true;
            try
            {
                if (System.IO.Directory.Exists(path)) return true;
                var ext = System.IO.Path.GetExtension(path);
                return ViewableExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
            }
            catch (ArgumentException) { return false; }
        }

        public static bool IsShortcut(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext;
            try { ext = System.IO.Path.GetExtension(path); } catch (ArgumentException) { return false; }
            return string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase) || string.Equals(ext, ".url", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Putting an icon back where the journal says YOU had it undoes the pets' own change, so it is allowed even
        /// after the grants were revoked (you choose it from the menu; failed pushes roll back the same way).
        /// Only that item, only to its recorded original position.
        /// </summary>
        public static DesktopTicket ForRestore(IconMoveRecord r)
        {
            return r == null || string.IsNullOrEmpty(r.Path) ? null : new DesktopTicket(DesktopOp.Move, r.Path);
        }

        private static GateResult Deny(string why) { return new GateResult { Verdict = GateVerdict.Deny, Reason = why }; }
        private static GateResult Allow(DesktopOp op, string path) { return new GateResult { Verdict = GateVerdict.Allow, Ticket = new DesktopTicket(op, path) }; }
    }

    /// <summary>A stable id for "this Windows user on this computer", so imported / copied grants don't apply.</summary>
    public static class DeviceIdentity
    {
        private static string _current;

        public static string Current()
        {
            if (_current != null) return _current;
            string sid = "";
            try { using (var w = System.Security.Principal.WindowsIdentity.GetCurrent()) sid = w.User != null ? w.User.Value : w.Name; }
            catch (Exception) { sid = Environment.UserName; }
            _current = Hash(Environment.MachineName + "|" + sid);
            return _current;
        }

        public static string Hash(string s)
        {
            using (var sha = SHA256.Create())
            {
                var b = sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""));
                var sb = new StringBuilder();
                for (int i = 0; i < 12; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }

    // ===================================================================================================
    /// <summary>One icon the pets moved: where it was before the first move, and where they last put it.</summary>
    public class IconMoveRecord
    {
        public string Id { get; set; }
        public string Path { get; set; }
        public string Name { get; set; }
        /// <summary>Item position in the desktop view (physical px, as IFolderView reports it) before any move.</summary>
        public int OrigX { get; set; }
        public int OrigY { get; set; }
        /// <summary>Where the pets last put it (the position the user would see).</summary>
        public int SetX { get; set; }
        public int SetY { get; set; }
        /// <summary>moving (a push in progress, or interrupted by a crash), moved, restored, rolledback.</summary>
        public string State { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime UpdatedUtc { get; set; }
        /// <summary>Last result in words (for the menu): "推到右边 2 格" / "失败已回滚：…".</summary>
        public string Note { get; set; }
        /// <summary>A pet moved it on her own (自由活动 / a model's plan): she owes putting it back (推完放回去).</summary>
        public bool ByPet { get; set; }
    }

    public enum RestoreCheck
    {
        /// <summary>It is where the pets left it: put it back.</summary>
        Safe,
        /// <summary>Someone moved it after the pets did: ask before overwriting that position.</summary>
        MovedSince,
        /// <summary>It is already at its original position.</summary>
        AlreadyHome,
        /// <summary>Another item now sits on the original position: ask (both would overlap).</summary>
        HomeTaken,
        /// <summary>Not on the desktop any more (deleted / renamed / Explorer can't see it).</summary>
        Gone,
    }

    /// <summary>
    /// icon-moves.json next to the settings: every move is written BEFORE the icon is touched, so a crash leaves a
    /// "moving" record that is offered for restore at the next start. Positions only; no file contents.
    /// </summary>
    public class IconJournal
    {
        public const string Moving = "moving", Moved = "moved", Restored = "restored", RolledBack = "rolledback";
        public List<IconMoveRecord> Records = new List<IconMoveRecord>();
        public string FilePath;

        public static IconJournal Load(string file)
        {
            var j = new IconJournal { FilePath = file };
            try
            {
                if (file != null && File.Exists(file))
                {
                    var list = Json.CreateSerializer().Deserialize<List<IconMoveRecord>>(File.ReadAllText(file, Encoding.UTF8));
                    if (list != null) j.Records = list.Where(r => r != null && !string.IsNullOrEmpty(r.Path)).ToList();
                }
            }
            catch (Exception ex)
            {
                Log.Error("icon journal unreadable, kept as .corrupt: " + ex.Message);
                try { File.Copy(file, file + ".corrupt", true); } catch (Exception) { }
            }
            return j;
        }

        public void Save()
        {
            if (FilePath == null) return;
            try
            {
                // Finished history beyond the last 100 entries is dropped; open records are always kept.
                var done = Records.Where(r => !IsOpen(r)).OrderByDescending(r => r.UpdatedUtc).Skip(100).ToList();
                foreach (var r in done) Records.Remove(r);
                var dir = System.IO.Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, SettingsStore.PrettyJson(Json.CreateSerializer().Serialize(Records)), new UTF8Encoding(false));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
            }
            catch (Exception ex) { Log.Error("icon journal save failed: " + ex.Message); }
        }

        public static bool IsOpen(IconMoveRecord r) { return r != null && (r.State == Moving || r.State == Moved); }

        /// <summary>Icons that can be put back (moved by the pets and not restored yet).</summary>
        public List<IconMoveRecord> Open { get { return Records.Where(IsOpen).ToList(); } }

        /// <summary>Pushes that never finished (the app stopped or crashed in the middle).</summary>
        public List<IconMoveRecord> Interrupted { get { return Records.Where(r => r.State == Moving).ToList(); } }

        public IconMoveRecord ActiveFor(string path)
        {
            return Records.FirstOrDefault(r => IsOpen(r) && string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Starts a move. An icon the pets already moved keeps its FIRST original position, so restoring always goes
        /// back to where you had it. Saved before the icon is touched.
        /// </summary>
        public IconMoveRecord Begin(string path, string name, int curX, int curY, DateTime utc, bool byPet = false)
        {
            var r = ActiveFor(path);
            if (r == null)
            {
                r = new IconMoveRecord { Id = Guid.NewGuid().ToString("N").Substring(0, 12), Path = path, Name = name, OrigX = curX, OrigY = curY, StartedUtc = utc, ByPet = byPet };
                Records.Add(r);
            }
            else if (!byPet) r.ByPet = false;   // you pushed it yourself: she doesn't owe putting it back any more
            r.SetX = curX; r.SetY = curY;
            r.State = Moving;
            r.UpdatedUtc = utc;
            Save();
            return r;
        }

        public void Step(IconMoveRecord r, int x, int y, DateTime utc, bool save)
        {
            r.SetX = x; r.SetY = y; r.UpdatedUtc = utc;
            if (save) Save();
        }

        public void Finish(IconMoveRecord r, string note, DateTime utc)
        {
            r.State = r.SetX == r.OrigX && r.SetY == r.OrigY ? Restored : Moved;
            r.Note = note; r.UpdatedUtc = utc;
            Save();
        }

        public void MarkRestored(IconMoveRecord r, string note, DateTime utc) { r.State = Restored; r.Note = note; r.UpdatedUtc = utc; Save(); }

        /// <summary>Icons a pet pushed on her own and still owes putting back (oldest first).</summary>
        public List<IconMoveRecord> OwedBack { get { return Records.Where(r => r.ByPet && r.State == Moved).OrderBy(r => r.UpdatedUtc).ToList(); } }

        /// <summary>
        /// She stops owing it (you moved it since, or its home is taken): it stays restorable from the menu, but no
        /// longer holds up new pushes and nobody pushes it back against your wishes.
        /// </summary>
        public void Release(IconMoveRecord r, string note, DateTime utc) { r.ByPet = false; r.Note = note; r.UpdatedUtc = utc; Save(); }
        public void MarkRolledBack(IconMoveRecord r, string note, DateTime utc) { r.State = RolledBack; r.Note = note; r.UpdatedUtc = utc; Save(); }

        /// <summary>
        /// Can this record be restored without surprising the user? <paramref name="current"/> is the item's position
        /// now (null if it is gone); <paramref name="others"/> are the other items' positions.
        /// </summary>
        public static RestoreCheck CheckRestore(IconMoveRecord r, int[] current, IEnumerable<int[]> others, int spacingX, int spacingY, int tolerance = 3)
        {
            if (current == null) return RestoreCheck.Gone;
            if (Near(current[0], r.OrigX, tolerance) && Near(current[1], r.OrigY, tolerance)) return RestoreCheck.AlreadyHome;
            if (!(Near(current[0], r.SetX, tolerance) && Near(current[1], r.SetY, tolerance))) return RestoreCheck.MovedSince;
            if (others != null && !IconMovePlanner.IsFree(r.OrigX, r.OrigY, others, spacingX, spacingY)) return RestoreCheck.HomeTaken;
            return RestoreCheck.Safe;
        }

        private static bool Near(int a, int b, int tol) { return Math.Abs(a - b) <= tol; }
    }

    // ===================================================================================================
    /// <summary>Where a pushed icon may go: a free grid cell 1–3 cells left or right in the same row.</summary>
    public static class IconMovePlanner
    {
        /// <summary>No other item's top-left within most of a cell of (x, y).</summary>
        public static bool IsFree(int x, int y, IEnumerable<int[]> others, int spacingX, int spacingY)
        {
            int sx = Math.Max(8, spacingX), sy = Math.Max(8, spacingY);
            foreach (var o in others)
                if (o != null && Math.Abs(o[0] - x) < sx * 0.75 && Math.Abs(o[1] - y) < sy * 0.75) return false;
            return true;
        }

        /// <summary>
        /// A destination (view coords) for the item at (x, y): <paramref name="cells"/> cells in direction dir
        /// (−1 left, +1 right), the nearest free one first, every cell on the way must be free too (she pushes it
        /// through them) and the whole item stays in [minX, maxX]. Null when nothing fits.
        /// </summary>
        public static int[] FindSpot(int x, int y, int dir, int cells, int spacingX, int spacingY, IList<int[]> others, int minX, int maxX)
        {
            if (dir == 0 || spacingX <= 0) return null;
            int[] best = null;
            for (int n = 1; n <= Math.Max(1, cells); n++)
            {
                int nx = x + dir * n * spacingX;
                if (nx < minX || nx + spacingX > maxX) break;
                if (!IsFree(nx, y, others, spacingX, spacingY)) break;   // can't push through another icon
                best = new[] { nx, y };
            }
            return best;
        }

        /// <summary>
        /// Pushing an icon back home: only along its row, a whole number of cells, every cell on the way free.
        /// Null when it can't be pushed back exactly there (then it is put back directly, or left for you).
        /// </summary>
        public static int[] ReturnSpot(int x, int y, int origX, int origY, int spacingX, int spacingY, IList<int[]> others, int minX, int maxX, int tolerance = 3)
        {
            if (spacingX <= 0 || Math.Abs(y - origY) > tolerance) return null;
            int dx = origX - x, n = (int)Math.Round(Math.Abs(dx) / (double)spacingX);
            if (n == 0 || Math.Abs(n * spacingX - Math.Abs(dx)) > tolerance) return null;
            if (origX < minX || origX + spacingX > maxX) return null;
            int dir = Math.Sign(dx);
            for (int k = 1; k < n; k++)
                if (!IsFree(x + dir * k * spacingX, y, others, spacingX, spacingY)) return null;
            if (!IsFree(origX, origY, others, spacingX, spacingY)) return null;
            return new[] { origX, origY };
        }
    }
}
