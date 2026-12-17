using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// Phase 3, desktop icon operations: pushing a shortcut along (move) and double-clicking it (open), both only
    /// through DesktopGate at the moment they happen, journalled (icon-moves.json) and restorable.
    /// </summary>
    internal partial class PetAppContext
    {
        private IconJournal _journal;
        private readonly string _deviceId = DeviceIdentity.Current();

        private class PushRun
        {
            public IconMoveRecord Record;
            public string Path, Name;
            public OpInitiator Who;
            public int[] Last;             // where Explorer last put it (view coords)
            public int SpacingX, SpacingY;
            public int ExplorerPid;
            public string Failure;
        }
        private readonly Dictionary<string, PushRun> _pushRuns = new Dictionary<string, PushRun>();   // pet key → push
        private readonly Dictionary<string, AskCard> _askCards = new Dictionary<string, AskCard>();   // pet key → card
        private readonly Dictionary<string, OpInitiator> _openWho = new Dictionary<string, OpInitiator>();

        private DesktopOpsSettings Ops { get { return _settings.DesktopOps; } }

        private void InitDesktopOps()
        {
            _journal = IconJournal.Load(Path.Combine(Path.GetDirectoryName(_settingsPath), "icon-moves.json"));
            var broken = _journal.Interrupted;
            if (broken.Count > 0)
            {
                // The app stopped in the middle of a push last time: the icon is somewhere on the way. Offer to put it back.
                foreach (var r in broken) { r.State = IconJournal.Moved; r.Note = "上次推到一半程序退出了"; }
                _journal.Save();
                Log.Info("icon journal: " + broken.Count + " push(es) interrupted last time, offered for restore");
                _tray.ShowBalloonTip(8000, "date and ai", "上次有 " + broken.Count + " 个图标推到一半程序就退出了。托盘菜单“桌面图标操作 → 恢复被挪动的图标”可以放回原位。", ToolTipIcon.Info);
            }
            if (Ops.Consented && !string.Equals(Ops.DeviceId, _deviceId, StringComparison.OrdinalIgnoreCase))
                Log.Info("desktop grants belong to another device: inactive until confirmed again");
        }

        private void HookDesktopOps(PetWindow pet)
        {
            pet.IconPushStep = OnPushStep;
            pet.IconOpenNow = OnOpenNow;
            pet.IconAskNeeded += OnAskNeeded;
            pet.IconTripEnded += OnIconOpEnded;
        }

        private bool DesktopOpsPaused { get { return _settings.PauseAll; } }

        // ---------------- push ----------------
        /// <summary>
        /// Pushes <paramref name="path"/> (null = this pet's own icon target) one to three grid cells along its row.
        /// Gate first (nothing is planned for an item she may not move), then the plan, then the walk; every single
        /// step of the push asks the gate again.
        /// </summary>
        private bool TryIconPush(PetWindow pet, string path, OpInitiator who, string why, out string whyNot)
        {
            whyNot = null;
            if (DesktopOpsPaused) { whyNot = "已全部暂停"; return false; }
            if (!pet.CanTrip || pet.OnIconTrip) { whyNot = "她现在走不开"; return false; }
            if (!_catalog.HasAnimation(pet.Character.Id, "push_icon")) { whyNot = "缺少推图标动作素材（v7）"; return false; }
            var snap = DesktopIcons.Read();
            if (snap.Error != null) { whyNot = "读不到桌面"; return false; }
            if (!snap.IconsVisible) { whyNot = "桌面图标是隐藏的"; return false; }
            if (snap.AutoArrange) { whyNot = "桌面开着“自动排列图标”"; return false; }
            DesktopIcon icon;
            if (path == null)
            {
                string configured;
                _settings.IconTargets.TryGetValue(pet.Instance.AgentType, out configured);
                icon = IconTargets.Resolve(pet.Instance.AgentType, configured, snap.Icons);
            }
            else icon = snap.Icons.FirstOrDefault(i => string.Equals(i.ParsingName, path, StringComparison.OrdinalIgnoreCase));
            if (icon == null) { whyNot = "桌面上找不到这个图标"; return false; }
            var gate = DesktopGate.Check(Ops, _deviceId, DesktopOp.Move, icon.ParsingName, who);
            if (gate.Verdict != GateVerdict.Allow) { whyNot = gate.Reason; return false; }

            var push = SafeAnim(pet, "push_icon");
            if (push == null || push.TargetPoint == null) { whyNot = "推图标动作缺少 targetPoint"; return false; }
            var place = SafeAnim(pet, "place_icon");
            var fit = _cache.FitNow(push, pet.CharPx);
            var area = Placement.FindArea(icon.IconRect, WorkAreas());
            var petArea = Placement.FindArea(ToIntRect(pet.Bounds), WorkAreas());
            if (area == null || petArea == null || area.X != petArea.X || area.Y != petArea.Y) { whyNot = "图标在另一块屏幕上"; return false; }

            // The desktop view's own coordinates; the destination must keep the whole item on this monitor.
            int minX = area.X - snap.OriginX, maxX = area.Right - snap.OriginX;
            var others = snap.Icons.Where(i => i != icon).Select(i => new[] { i.ViewX, i.ViewY }).ToList();
            int sx = Math.Max(snap.SpacingX, icon.CellRect.Width), sy = Math.Max(snap.SpacingY, icon.CellRect.Height);
            var dirs = new List<int> { -1, 1 };
            var open = _journal.ActiveFor(icon.ParsingName);
            if (open != null && open.OrigX != icon.ViewX) dirs = new List<int> { Math.Sign(open.OrigX - icon.ViewX), -Math.Sign(open.OrigX - icon.ViewX) };   // back home first
            else if (_rng.NextDouble() < 0.5) dirs.Reverse();
            PushPlan plan = null;
            foreach (var d in dirs)
            {
                var dest = IconMovePlanner.FindSpot(icon.ViewX, icon.ViewY, d, 1 + _rng.Next(2), sx, sy, others, minX, maxX);
                if (dest == null) continue;
                plan = IconHands.Plan(icon.IconRect, icon.ViewX, icon.ViewY, dest, push.TargetPoint, fit, pet.CharPx, pet.BubbleH, area);
                if (plan != null) break;
            }
            if (plan == null) { whyNot = "旁边没有空位，或者她站不下"; return false; }
            string by;
            if (DesktopIcons.IsCovered(icon.IconRect, snap.ListView, OwnPid, out by)) { whyNot = "图标被窗口挡住了"; return false; }
            if (!pet.StartIconPush(icon.ParsingName, icon.IconRect, plan, push, place, area, Now)) { whyNot = "她现在走不开"; return false; }
            _tripExplorer[pet.Key] = new KeyValuePair<IntPtr, int>(snap.ListView, snap.ExplorerPid);
            _pushRuns[pet.Key] = new PushRun { Path = icon.ParsingName, Name = icon.Name, Who = who, Last = new[] { icon.ViewX, icon.ViewY }, SpacingX = sx, SpacingY = sy, ExplorerPid = snap.ExplorerPid };
            Log.Info("icon push start " + pet.Instance.AgentType + " (" + why + ", " + who + ") " + (plan.Dir > 0 ? "right " : "left ") + Math.Abs(plan.ToViewX - plan.FromViewX) + "px"
                + (snap.SnapToGrid ? " snap-to-grid" : ""));
            return true;
        }

        private AnimationInfo SafeAnim(PetWindow pet, string state)
        {
            if (!_catalog.HasAnimation(pet.Character.Id, state)) return null;
            try { return _catalog.GetAnimation(pet.Character.Id, state); } catch (Exception) { return null; }
        }

        /// <summary>One step of a push: gate again, then move the real icon (only if it is still where we left it).</summary>
        private bool OnPushStep(PetWindow pet, int viewX)
        {
            PushRun run;
            if (!_pushRuns.TryGetValue(pet.Key, out run)) return false;
            if (viewX == run.Last[0]) return true;
            if (DesktopOpsPaused) { run.Failure = "paused"; return false; }
            var gate = DesktopGate.Check(Ops, _deviceId, DesktopOp.Move, run.Path, run.Who);
            if (gate.Verdict != GateVerdict.Allow) { run.Failure = "revoked: " + gate.Reason; pet.Say("不能再推了…", Now, 2200); return false; }
            if (run.Record == null) run.Record = _journal.Begin(run.Path, run.Name, run.Last[0], run.Last[1], DateTime.UtcNow);   // written before the first move
            var r = DesktopIconWriter.Move(gate.Ticket, run.Path, viewX, run.Last[1], run.Last);
            if (!r.Ok)
            {
                run.Failure = r.Error;
                Log.Info("icon push step refused: " + r.Error);
                return false;
            }
            if (Math.Abs(r.X - viewX) > run.SpacingX || Math.Abs(r.Y - run.Last[1]) > run.SpacingY)
            {
                run.Failure = "Explorer 放到了别处 (" + r.X + "," + r.Y + ")";
                run.Last = new[] { r.X, r.Y };
                return false;
            }
            run.Last = new[] { r.X, r.Y };
            _journal.Step(run.Record, r.X, r.Y, DateTime.UtcNow, false);
            return true;
        }

        private void OnIconOpEnded(PetWindow pet, string reason)
        {
            PushRun run;
            if (_pushRuns.TryGetValue(pet.Key, out run))
            {
                _pushRuns.Remove(pet.Key);
                FinishPush(pet, run, reason);
            }
            AskCard card;
            if (_askCards.TryGetValue(pet.Key, out card)) { _askCards.Remove(pet.Key); card.CloseQuietly(); }
            _openWho.Remove(pet.Key);
        }

        private void FinishPush(PetWindow pet, PushRun run, string reason)
        {
            if (run.Record == null) { Log.Info("icon push " + reason + " before the icon moved"); return; }
            var utc = DateTime.UtcNow;
            bool failed = reason == "failed" && run.Failure != null && !run.Failure.StartsWith("revoked") && run.Failure != "paused" && run.Failure != "图标已经被挪动过了";
            if (failed)
            {
                // Something went wrong mid-way: put it back where you had it, and say so.
                var back = DesktopIconWriter.Move(DesktopGate.ForRestore(run.Record), run.Path, run.Record.OrigX, run.Record.OrigY);
                if (back.Ok) _journal.MarkRolledBack(run.Record, "失败已回滚：" + run.Failure, utc);
                else _journal.Finish(run.Record, "失败且回滚没成功：" + run.Failure + " / " + back.Error, utc);
                Log.Info("icon push failed (" + run.Failure + "), rollback " + (back.Ok ? "ok" : "failed: " + back.Error));
                pet.Say(back.Ok ? "出错了，已经放回原位" : "出错了…请在托盘里恢复", Now, 3000);
                return;
            }
            string note = reason == "pushed" ? "推好了"
                : run.Failure == "图标已经被挪动过了" ? "图标被别人挪了，停下了"
                : run.Failure != null && run.Failure.StartsWith("revoked") ? "权限撤销，停在半路"
                : run.Failure == "paused" ? "全部暂停，停在半路" : "中途停下（" + reason + "）";
            _journal.Finish(run.Record, note, utc);
            Log.Info("icon push end: " + note + " at " + run.Last[0] + "," + run.Last[1]);
        }

        /// <summary>Ends pushes in progress when the app exits (the journal keeps where each icon was left).</summary>
        private void FinishDesktopOpsOnExit()
        {
            foreach (var kv in _pushRuns.ToList())
                if (kv.Value.Record != null) _journal.Finish(kv.Value.Record, "程序退出时停在半路", DateTime.UtcNow);
            _pushRuns.Clear();
            foreach (var c in _askCards.Values.ToList()) c.CloseQuietly();
            _askCards.Clear();
        }

        // ---------------- open ----------------
        private bool TryIconOpen(PetWindow pet, string path, OpInitiator who, out string whyNot)
        {
            whyNot = null;
            if (DesktopOpsPaused) { whyNot = "已全部暂停"; return false; }
            if (path == null)   // her own icon target (used by the --open-icon command)
            {
                string configured;
                _settings.IconTargets.TryGetValue(pet.Instance.AgentType, out configured);
                var own = IconTargets.Resolve(pet.Instance.AgentType, configured, DesktopIcons.Read().Icons);
                if (own == null) { whyNot = "桌面上找不到她的快捷方式"; return false; }
                path = own.ParsingName;
            }
            var gate = DesktopGate.Check(Ops, _deviceId, DesktopOp.Open, path, who);
            if (gate.Verdict == GateVerdict.Deny) { whyNot = gate.Reason; return false; }
            if (!pet.CanTrip || pet.OnIconTrip) { whyNot = "她现在走不开"; return false; }
            var click = SafeAnim(pet, "click_icon");
            if (click == null || click.TargetPoint == null) { whyNot = "缺少双击动作素材（v7）"; return false; }
            var snap = DesktopIcons.Read();
            if (snap.Error != null || !snap.IconsVisible) { whyNot = "读不到桌面图标"; return false; }
            var icon = snap.Icons.FirstOrDefault(i => string.Equals(i.ParsingName, path, StringComparison.OrdinalIgnoreCase));
            if (icon == null) { whyNot = "桌面上找不到这个快捷方式"; return false; }
            var area = Placement.FindArea(icon.IconRect, WorkAreas());
            var petArea = Placement.FindArea(ToIntRect(pet.Bounds), WorkAreas());
            if (area == null || petArea == null || area.X != petArea.X || area.Y != petArea.Y) { whyNot = "快捷方式在另一块屏幕上"; return false; }
            var spot = IconHands.ClickSpot(icon.IconRect, click.TargetPoint, _cache.FitNow(click, pet.CharPx), pet.CharPx, pet.BubbleH, area);
            if (spot == null) { whyNot = "快捷方式旁边站不下"; return false; }
            string by;
            if (DesktopIcons.IsCovered(icon.IconRect, snap.ListView, OwnPid, out by)) { whyNot = "快捷方式被窗口挡住了"; return false; }
            var ask = SafeAnim(pet, "ask_permission");
            if (!pet.StartIconOpen(icon.ParsingName, icon.IconRect, spot, click, ask, gate.Verdict == GateVerdict.Ask, area, Now)) { whyNot = "她现在走不开"; return false; }
            _tripExplorer[pet.Key] = new KeyValuePair<IntPtr, int>(snap.ListView, snap.ExplorerPid);
            _openWho[pet.Key] = who;
            Log.Info("icon open start " + pet.Instance.AgentType + (gate.Verdict == GateVerdict.Ask ? " (will ask)" : " (auto-open)"));
            return true;
        }

        private void OnAskNeeded(PetWindow pet)
        {
            var name = NameOf(pet.IconTripTarget);
            var card = new AskCard("可以打开「" + name + "」吗？", pet, 45);
            card.Answered += allow =>
            {
                _askCards.Remove(pet.Key);
                Log.Info("open asked: " + (allow ? "allowed" : "refused"));
                pet.AnswerAsk(allow);
            };
            _askCards[pet.Key] = card;
            card.ShowNear(pet);
        }

        private bool OnOpenNow(PetWindow pet)
        {
            var path = pet.IconTripTarget;
            if (DesktopOpsPaused) return false;
            OpInitiator who;
            if (!_openWho.TryGetValue(pet.Key, out who)) who = OpInitiator.User;
            // Re-check now: revoked meanwhile, or the answer card said yes (that only counts for this one time).
            var gate = DesktopGate.Check(Ops, _deviceId, DesktopOp.Open, path, who);
            if (gate.Verdict == GateVerdict.Ask && pet.AnsweredYes) gate = DesktopGate.Confirmed(Ops, _deviceId, path);
            if (gate.Verdict != GateVerdict.Allow) { Log.Info("open refused at click: " + gate.Reason); return false; }
            var snap = DesktopIcons.Read();
            if (snap.Error != null || !snap.Icons.Any(i => string.Equals(i.ParsingName, path, StringComparison.OrdinalIgnoreCase))) { Log.Info("open refused: shortcut gone"); return false; }
            var err = DesktopIconWriter.Open(gate.Ticket, path);
            Log.Info("open " + (err == null ? "ok" : "failed: " + err) + (who == OpInitiator.Autonomous ? " (free roam)" : ""));
            if (err == null && who == OpInitiator.Autonomous)
            {
                _lastFreeOpenUtc = DateTime.UtcNow;
                pet.Say(LookLines[_rng.Next(LookLines.Length)], Now, 3000);
            }
            return err == null;
        }

        private string NameOf(string path)
        {
            var g = Ops.GrantFor(path);
            if (g != null && !string.IsNullOrEmpty(g.Name)) return g.Name;
            try { return Path.GetFileNameWithoutExtension(path); } catch (ArgumentException) { return "快捷方式"; }
        }

        // ---------------- 自由活动 ----------------
        private DateTime _lastFreeOpenUtc = DateTime.MinValue;
        private static readonly string[] LookLines = { "我看看里面有什么～", "打开看一眼！", "嘿嘿，偷偷看一下", "这个我好奇很久了", "看看看～" };

        /// <summary>
        /// 自由活动: an idle pet picks one item from YOUR whitelist and pushes it (if it may be moved) or opens it
        /// (only if ticked "打开时不用问", at most once per OpenCooldownMinutes). Every choice still goes through the gate.
        /// </summary>
        private bool TryFreeRoam(PetWindow pet, string why)
        {
            if (!Ops.FreeRoam || DesktopOpsPaused) return false;
            var choices = new List<KeyValuePair<DesktopOp, string>>();
            bool openReady = DateTime.UtcNow - _lastFreeOpenUtc >= TimeSpan.FromMinutes(Ops.OpenCooldownMinutes);
            foreach (var g in Ops.Grants)
            {
                if (g.Move && DesktopGate.Check(Ops, _deviceId, DesktopOp.Move, g.Path, OpInitiator.Autonomous).Verdict == GateVerdict.Allow)
                    choices.Add(new KeyValuePair<DesktopOp, string>(DesktopOp.Move, g.Path));
                if (openReady && DesktopGate.Check(Ops, _deviceId, DesktopOp.Open, g.Path, OpInitiator.Autonomous).Verdict == GateVerdict.Allow)
                    choices.Add(new KeyValuePair<DesktopOp, string>(DesktopOp.Open, g.Path));
            }
            // Someone else is already on it: leave that item alone.
            choices.RemoveAll(c => _pets.Values.Any(p => p != pet && p.OnIconTrip && string.Equals(p.IconTripTarget, c.Value, StringComparison.OrdinalIgnoreCase)));
            for (int tries = 0; tries < 3 && choices.Count > 0; tries++)
            {
                var c = choices[_rng.Next(choices.Count)];
                choices.Remove(c);
                string no;
                bool ok = c.Key == DesktopOp.Move ? TryIconPush(pet, c.Value, OpInitiator.Autonomous, why, out no) : TryIconOpen(pet, c.Value, OpInitiator.Autonomous, out no);
                if (ok) { Log.Info("free roam " + pet.Instance.AgentType + ": " + (c.Key == DesktopOp.Move ? "push" : "open")); return true; }
                if (_settings.TraceEvents) Log.Info("free roam skipped " + (c.Key == DesktopOp.Move ? "push" : "open") + ": " + no);
            }
            return false;
        }

        private void ToggleFreeRoam()
        {
            bool on = !Ops.FreeRoam;
            Ops.PushAutonomous = on && Ops.CountMove > 0;
            Ops.OpenAutonomous = on && Ops.Grants.Any(g => g.AutoOpen);
            SaveSettings();
            Log.Info("free roam " + (on ? "on" : "off"));
        }

        // ---------------- restore ----------------
        private void RestoreIcons(List<IconMoveRecord> which, bool quietIfNone)
        {
            if (which.Count == 0) { if (!quietIfNone) MessageBox.Show("没有需要恢复的图标。", "date and ai"); return; }
            if (_pushRuns.Count > 0) { MessageBox.Show("有角色正在推图标，等她推完再恢复。", "date and ai"); return; }
            var snap = DesktopIcons.Read();
            if (snap.Error != null) { MessageBox.Show("读不到桌面：" + snap.Error, "date and ai"); return; }
            if (snap.AutoArrange) { MessageBox.Show("桌面开着“自动排列图标”，没法放回指定位置。先在桌面右键 → 查看里关掉它。", "date and ai"); return; }
            var report = new List<string>();
            foreach (var r in which)
            {
                var cur = snap.Icons.FirstOrDefault(i => string.Equals(i.ParsingName, r.Path, StringComparison.OrdinalIgnoreCase));
                var others = snap.Icons.Where(i => i != cur).Select(i => new[] { i.ViewX, i.ViewY }).ToList();
                var check = IconJournal.CheckRestore(r, cur == null ? null : new[] { cur.ViewX, cur.ViewY }, others, snap.SpacingX, snap.SpacingY);
                if (check == RestoreCheck.Gone) { report.Add(r.Name + "：桌面上找不到了，没有恢复"); continue; }
                if (check == RestoreCheck.AlreadyHome) { _journal.MarkRestored(r, "已经在原位", DateTime.UtcNow); report.Add(r.Name + "：已经在原位"); continue; }
                if (check == RestoreCheck.MovedSince || check == RestoreCheck.HomeTaken)
                {
                    var q = check == RestoreCheck.MovedSince
                        ? "「" + r.Name + "」在角色推过之后又被挪动过（可能是你自己）。\n仍然放回角色第一次推之前的位置吗？"
                        : "「" + r.Name + "」原来的位置现在有别的图标。\n仍然放回去吗？（两个图标会叠在一起）";
                    if (MessageBox.Show(q, "恢复图标位置", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    { report.Add(r.Name + "：保留现在的位置"); continue; }
                }
                var res = DesktopIconWriter.Move(DesktopGate.ForRestore(r), r.Path, r.OrigX, r.OrigY);
                if (res.Ok) { _journal.MarkRestored(r, "已恢复", DateTime.UtcNow); report.Add(r.Name + "：已放回原位"); }
                else { r.Note = "恢复失败：" + res.Error; _journal.Save(); report.Add(r.Name + "：恢复失败（" + res.Error + "）"); }
                Log.Info("icon restore " + (res.Ok ? "ok" : "failed: " + res.Error));
            }
            MessageBox.Show(string.Join("\n", report), "恢复图标位置");
        }

        private void ShowIconLog()
        {
            var rows = _journal.Records.OrderByDescending(r => r.UpdatedUtc).Take(30).Select(r =>
                r.UpdatedUtc.ToLocalTime().ToString("MM-dd HH:mm") + "  " + r.Name + "  " + StateLabel(r.State) + (string.IsNullOrEmpty(r.Note) ? "" : "（" + r.Note + "）")).ToList();
            MessageBox.Show(rows.Count == 0 ? "还没有图标操作记录。" : string.Join("\n", rows), "桌面图标操作记录");
        }

        private static string StateLabel(string s)
        {
            return s == IconJournal.Moved ? "已移动，可恢复" : s == IconJournal.Moving ? "移动中" : s == IconJournal.Restored ? "已恢复" : s == IconJournal.RolledBack ? "已回滚" : s;
        }

        // ---------------- permissions UI ----------------
        private void OpenDesktopConsent()
        {
            var snap = DesktopIcons.Read();
            using (var f = new DesktopConsentForm(Ops, snap, _deviceId))
            {
                if (f.ShowDialog() != DialogResult.OK) return;
                f.Apply(Ops);
                Ops.Normalize();
                if (Ops.CountMove + Ops.CountOpen == 0) DesktopGate.RevokeAll(Ops);
                SaveSettings();
                Log.Info("desktop grants: " + SettingsTransfer.Describe(Ops) + (Ops.PushAutonomous ? ", autonomous push on" : ""));
            }
        }

        private void RevokeDesktopOps()
        {
            DesktopGate.RevokeAll(Ops);
            SaveSettings();
            // Anything not yet done stops now: pushes end at their next step, asks are closed.
            foreach (var pet in _pets.Values.Where(p => p.OnIconTrip && p.IconTripKind != IconTripKind.Visit).ToList()) pet.CancelTrip(Now, "权限收回了，不动了");
            Log.Info("desktop grants revoked (journal kept: " + _journal.Open.Count + " restorable)");
            var open = _journal.Open.Count;
            MessageBox.Show("已撤销全部桌面操作权限，现在是只读模式。" + (open > 0 ? "\n有 " + open + " 个图标被挪动过，可以在“恢复被挪动的图标”里放回原位。" : ""), "date and ai");
        }

        private ToolStripMenuItem BuildDesktopOpsMenu()
        {
            bool active = Ops.Consented && string.Equals(Ops.DeviceId, _deviceId, StringComparison.OrdinalIgnoreCase);
            var m = new ToolStripMenuItem("桌面图标操作：" + (active ? "已授权（移动 " + Ops.CountMove + " · 打开 " + Ops.CountOpen + "）" : "只读"));
            m.DropDownItems.Add(new ToolStripMenuItem(active ? "修改授权…" : "授权移动 / 打开指定图标…", null, (s, e) => OpenDesktopConsent()));
            var revoke = new ToolStripMenuItem("立即撤销全部桌面操作权限", null, (s, e) => RevokeDesktopOps()) { Enabled = Ops.Consented || Ops.Grants.Count > 0 };
            m.DropDownItems.Add(revoke);
            if (active && (Ops.CountMove > 0 || Ops.Grants.Any(g => g.AutoOpen)))
            {
                var auto = new ToolStripMenuItem("自由活动（自己推一推、打开勾了“不用问”的看看）", null, (s, e) => ToggleFreeRoam()) { Checked = Ops.FreeRoam };
                m.DropDownItems.Add(auto);
            }
            m.DropDownItems.Add(new ToolStripSeparator());
            var open = _journal == null ? new List<IconMoveRecord>() : _journal.Open;   // the first menu is built before the journal is loaded
            m.DropDownItems.Add(new ToolStripMenuItem("恢复被挪动的图标（" + open.Count + "）", null, (s, e) => RestoreIcons(_journal.Open, false)) { Enabled = open.Count > 0 });
            m.DropDownItems.Add(new ToolStripMenuItem("查看操作记录", null, (s, e) => ShowIconLog()));
            if (Ops.Consented && !active) m.DropDownItems.Add(new ToolStripMenuItem("（授权来自另一台设备或旧设置，需要重新确认才生效）") { Enabled = false });
            return m;
        }

        /// <summary>Pet menu entries: push / open the items she is allowed to (only those).</summary>
        private void AddDesktopOpsItems(ToolStripMenuItem iconMenu, PetWindow pet)
        {
            bool active = Ops.Consented && string.Equals(Ops.DeviceId, _deviceId, StringComparison.OrdinalIgnoreCase);
            if (!active) { iconMenu.DropDownItems.Add(new ToolStripMenuItem("（移动 / 打开图标需要先在托盘里授权）") { Enabled = false }); return; }
            iconMenu.DropDownItems.Add(new ToolStripSeparator());
            foreach (var g in Ops.Grants.Where(x => x.Move))
            {
                var path = g.Path;
                iconMenu.DropDownItems.Add(new ToolStripMenuItem("推一推「" + g.Name + "」", null, (s, e) =>
                {
                    string why;
                    if (!TryIconPush(pet, path, OpInitiator.User, "menu", out why)) pet.Say("推不了：" + why, Now, 3200);
                }) { Enabled = pet.CanTrip });
            }
            foreach (var g in Ops.Grants.Where(x => x.Open))
            {
                var path = g.Path;
                iconMenu.DropDownItems.Add(new ToolStripMenuItem("去打开「" + g.Name + "」" + (g.AutoOpen ? "" : "（会先问你）"), null, (s, e) =>
                {
                    string why;
                    if (!TryIconOpen(pet, path, OpInitiator.User, out why)) pet.Say("打不开：" + why, Now, 3200);
                }) { Enabled = pet.CanTrip });
            }
        }
    }
}
