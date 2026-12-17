using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// Phase 3, model banter (默认关闭): now and then, the model the user picked writes one or two short lines for idle
    /// pets and picks whitelisted actions. Local rules keep running regardless; this only adds to them.
    /// </summary>
    internal partial class PetAppContext
    {
        private TalkLimiter _talkLimiter;
        private readonly TalkDedupe _talkDedupe = new TalkDedupe();
        private int _talkBusy;
        private long _lastTalkCheck;
        private bool _talkForce;
        private string _talkLast = "还没有调用过";
        private readonly Queue<KeyValuePair<long, Action>> _talkQueue = new Queue<KeyValuePair<long, Action>>();
        private readonly Dictionary<string, DateTime> _lastInteraction = new Dictionary<string, DateTime>();

        private TalkLimiter TalkLimiter
        {
            get
            {
                if (_talkLimiter == null) _talkLimiter = TalkLimiter.Load(Path.Combine(Path.GetDirectoryName(_settingsPath), "autotalk-usage.json"));
                return _talkLimiter;
            }
        }

        private void NoteInteraction(PetWindow p) { if (p != null) _lastInteraction[p.Key] = DateTime.UtcNow; }

        /// <summary>A pet that may act on a model line right now.</summary>
        private static bool FreeForTalk(PetWindow p)
        {
            return p.Visible && !p.IsClosing && !p.IsBusy && !p.IsDragging && (p.Status == PetStatus.Running || p.Status == PetStatus.Done);
        }

        private void TickAutoTalk(long now)
        {
            // Queued lines (the second line comes a little after the first).
            while (_talkQueue.Count > 0 && _talkQueue.Peek().Key <= now)
            {
                var a = _talkQueue.Dequeue().Value;
                try { a(); } catch (Exception ex) { Log.Error("autotalk line: " + ex.Message); }
            }
            if (now - _lastTalkCheck < 5000) return;
            _lastTalkCheck = now;
            bool force = _talkForce; _talkForce = false;
            if (!_settings.ModelTalkEnabled || string.IsNullOrEmpty(_settings.ModelTalkProvider) || _settings.PauseAll || MotionReduced) return;
            if (Thread.VolatileRead(ref _talkBusy) == 1) return;
            // Waiting for confirmation / an error on screen: no banter at all until it is dealt with.
            if (_pets.Values.Any(p => p.Status == PetStatus.Waiting || p.Status == PetStatus.Error)) return;
            if (!_pets.Values.Any(FreeForTalk)) return;
            var blocked = TalkLimiter.Blocked(DateTime.UtcNow, force ? 0 : _settings.ModelTalkMinutes, _settings.ModelTalkDailyCap);
            if (blocked != null && !(force && blocked == "间隔未到")) return;

            Dictionary<string, PetWindow> byId;
            var req = BuildTalkRequest(out byId);
            var provider = _settings.ModelTalkProvider;
            var model = string.IsNullOrEmpty(_settings.ModelTalkModel) ? AutoTalk.DefaultModel(provider) : _settings.ModelTalkModel;
            int timeout = _settings.ModelTalkTimeoutSeconds;
            Interlocked.Exchange(ref _talkBusy, 1);
            Log.Info("autotalk call " + provider + (string.IsNullOrEmpty(model) ? "" : "/" + model) + " pets=" + req.Pets.Count(p => p.Free) + "/" + req.Pets.Count + " targets=" + req.Targets.Count);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                AutoTalkRunner.Result r;
                try { r = AutoTalkRunner.Run(provider, model, req, timeout); }
                catch (Exception ex) { r = new AutoTalkRunner.Result { Kind = "error", Detail = ex.GetType().Name }; }
                if (_invoker.IsHandleCreated && !_exiting) _invoker.BeginInvoke((Action)(() => ApplyTalk(r, req, byId, provider, model)));
                else Interlocked.Exchange(ref _talkBusy, 0);
            });
        }

        /// <summary>The minimal state the model gets: ids, coarse state, who is near, minutes since the last interaction, opaque target ids.</summary>
        private TalkRequest BuildTalkRequest(out Dictionary<string, PetWindow> byId)
        {
            var req = new TalkRequest { TimeOfDay = AutoTalk.TimeOfDay(DateTime.Now.Hour) };
            byId = new Dictionary<string, PetWindow>();
            var pets = _pets.Values.Where(p => p.Visible && !p.IsClosing).ToList();
            foreach (var p in pets)
            {
                var id = p.Character.Id;
                for (int n = 2; byId.ContainsKey(id); n++) id = p.Character.Id + n;
                byId[id] = p;
            }
            var utc = DateTime.UtcNow;
            foreach (var kv in byId)
            {
                var p = kv.Value;
                DateTime last;
                var tp = new TalkPet
                {
                    Id = kv.Key,
                    State = p.Status == PetStatus.Working ? "working" : p.Status == PetStatus.Thinking ? "thinking" : p.Status == PetStatus.Done ? "done" : "idle",
                    Free = FreeForTalk(p),
                    MinutesSinceInteraction = _lastInteraction.TryGetValue(p.Key, out last) ? (int)Math.Min(999, (utc - last).TotalMinutes) : -1,
                };
                foreach (var o in byId)
                {
                    if (o.Value == p) continue;
                    double dx = (o.Value.Left + o.Value.Width / 2.0) - (p.Left + p.Width / 2.0), dy = o.Value.Bottom - p.Bottom;
                    if (Math.Sqrt(dx * dx + dy * dy) < p.CharPx * 1.6) tp.Near.Add(o.Key);
                }
                req.Pets.Add(tp);
            }
            // Desktop targets: only each pet's own icon target, as an opaque id; the path stays here.
            if (_settings.IconInteractionsEnabled)
            {
                var snap = DesktopIcons.Read();
                if (snap.Error == null && snap.IconsVisible)
                {
                    int n = 1;
                    foreach (var kv in byId)
                    {
                        string configured;
                        _settings.IconTargets.TryGetValue(kv.Value.Instance.AgentType, out configured);
                        var icon = IconTargets.Resolve(kv.Value.Instance.AgentType, configured, snap.Icons);
                        if (icon == null || req.Targets.Any(t => t.Path == icon.ParsingName)) continue;
                        bool push = DesktopGate.Check(Ops, _deviceId, DesktopOp.Move, icon.ParsingName, OpInitiator.Model).Verdict == GateVerdict.Allow
                            && _catalog.HasAnimation(kv.Value.Character.Id, "push_icon");
                        req.Targets.Add(new TalkTarget { Id = "t" + (n++), Owner = kv.Key, CanPush = push, Path = icon.ParsingName });
                    }
                }
            }
            foreach (var a in AutoTalk.Actions)
            {
                if (a.Id == "highfive" && (byId.Count < 2 || !_settings.InteractionsEnabled)) continue;
                if (a.Id == "visit_icon" && req.Targets.Count == 0) continue;
                if (a.Id == "push_icon" && !req.Targets.Any(t => t.CanPush)) continue;
                req.Actions.Add(a.Id);
            }
            return req;
        }

        private void ApplyTalk(AutoTalkRunner.Result r, TalkRequest req, Dictionary<string, PetWindow> byId, string provider, string model)
        {
            Interlocked.Exchange(ref _talkBusy, 0);
            var utc = DateTime.UtcNow;
            List<TalkLine> lines = new List<TalkLine>();
            string kind = r.Kind;
            if (r.Kind == "ok")
            {
                string err;
                lines = AutoTalk.Parse(r.Raw, req, out err);
                if (err != null) kind = "invalid";
                lines = _talkDedupe.Filter(lines, utc);
            }
            TalkLimiter.Record(new TalkUsage { Utc = utc, Provider = provider, Model = model, Result = kind, Lines = lines.Count });
            _talkLast = DateTime.Now.ToString("HH:mm") + " " + TalkResultLabel(kind) + (kind == "ok" ? "（" + lines.Count + " 句）" : "");
            Log.Info("autotalk result " + kind + (r.Detail != null ? " (" + r.Detail + ")" : "") + " lines=" + lines.Count);
            if (_settings.ModelTalkEnabled == false || _settings.PauseAll) return;
            long at = Now;
            foreach (var l in lines)
            {
                var line = l;
                _talkQueue.Enqueue(new KeyValuePair<long, Action>(at, () => PlayTalkLine(line, req, byId)));
                at += 3200;
            }
        }

        private static string TalkResultLabel(string kind)
        {
            switch (kind)
            {
                case "ok": return "成功";
                case "invalid": return "回复格式不对，已丢弃";
                case "timeout": return "超时";
                case "auth": return "需要登录（6 小时后再试）";
                case "limit": return "额度用完";
                case "offline": return "网络不通";
                case "notinstalled": return "没找到 CLI";
                default: return "出错";
            }
        }

        /// <summary>Plays one validated line, checking everything again now (the pet may be busy or dragged by now).</summary>
        private void PlayTalkLine(TalkLine l, TalkRequest req, Dictionary<string, PetWindow> byId)
        {
            PetWindow pet;
            if (!byId.TryGetValue(l.Role, out pet) || !_pets.ContainsValue(pet) || !FreeForTalk(pet)) return;
            if (!_settings.ModelTalkEnabled || _settings.PauseAll || MotionReduced) return;
            if (_pets.Values.Any(p => p.Status == PetStatus.Waiting || p.Status == PetStatus.Error)) return;
            long now = Now;
            var act = AutoTalk.Action(l.Action) ?? AutoTalk.Action("none");
            bool acted = false;
            if (act.Id == "highfive")
            {
                PetWindow other = null;
                if (l.To != null && byId.TryGetValue(l.To, out other) && _pets.ContainsValue(other) && FreeForTalk(other)) acted = TryHighFive(pet, other, "model");
                if (acted) NoteInteraction(other);
            }
            else if (act.Id == "visit_icon" || act.Id == "push_icon")
            {
                var t = req.Targets.FirstOrDefault(x => x.Id == l.Target);
                if (t != null && t.Owner == l.Role)
                {
                    if (act.Id == "visit_icon") acted = TryIconTrip(pet, "model");
                    else { string no; acted = TryIconPush(pet, t.Path, OpInitiator.Model, "model", out no); if (!acted) Log.Info("model push not done: " + no); }
                }
            }
            else if (act.Anim != null)
            {
                var anim = _catalog.HasAnimation(pet.Character.Id, act.Anim) ? act.Anim : act.Fallback;
                bool mirror = false;
                PetWindow other;
                if (l.To != null && l.To != "user" && byId.TryGetValue(l.To, out other)) mirror = other.Left + other.Width / 2 < pet.Left + pet.Width / 2;
                acted = pet.PlayScript(new List<Beat> { new Beat { AtMs = 0, DurationMs = act.DurationMs, Anim = anim, Mirror = mirror && act.Id != "look_around", Bubble = l.Text, BubbleMs = 3200 } }, now);
                if (acted) { _talkDedupe.Played(l, DateTime.UtcNow); NoteInteraction(pet); return; }
            }
            pet.Say(l.Text, now, 3200);
            _talkDedupe.Played(l, DateTime.UtcNow);
            NoteInteraction(pet);
            if (_settings.TraceEvents) Log.Info("autotalk line " + l.Role + " action=" + act.Id + (acted ? "" : " (said only)"));
        }

        // ---------------- menu ----------------
        private ToolStripMenuItem BuildAutoTalkMenu()
        {
            var on = _settings.ModelTalkEnabled && !string.IsNullOrEmpty(_settings.ModelTalkProvider);
            var m = new ToolStripMenuItem("模型自主互动：" + (on ? "开（" + AutoTalk.ProviderLabel(_settings.ModelTalkProvider) + "）" : "关"));
            var toggle = new ToolStripMenuItem(on ? "关闭模型自主互动（立即停止调用）" : "打开模型自主互动…", null, (s, e) => ToggleAutoTalk());
            m.DropDownItems.Add(toggle);
            var prov = new ToolStripMenuItem("使用的模型连接");
            foreach (var p in AutoTalk.Providers)
            {
                var pp = p;
                var label = AutoTalk.ProviderLabel(pp) + (pp == "claude" ? "（haiku，一次性、无工具）" : "（只读沙箱、无会话）");
                prov.DropDownItems.Add(new ToolStripMenuItem(label, null, (s, e) => ChooseTalkProvider(pp)) { Checked = _settings.ModelTalkProvider == pp });
            }
            m.DropDownItems.Add(prov);
            var freq = new ToolStripMenuItem("最多多久调用一次：" + _settings.ModelTalkMinutes + " 分钟");
            foreach (var v in new[] { 5, 10, 15, 30, 60, 120 })
            {
                int vv = v;
                freq.DropDownItems.Add(new ToolStripMenuItem(vv + " 分钟", null, (s, e) => { _settings.ModelTalkMinutes = vv; SaveSettings(); }) { Checked = _settings.ModelTalkMinutes == vv });
            }
            m.DropDownItems.Add(freq);
            var cap = new ToolStripMenuItem("每天最多：" + _settings.ModelTalkDailyCap + " 次");
            foreach (var v in new[] { 5, 10, 24, 50, 100 })
            {
                int vv = v;
                cap.DropDownItems.Add(new ToolStripMenuItem(vv + " 次", null, (s, e) => { _settings.ModelTalkDailyCap = vv; SaveSettings(); }) { Checked = _settings.ModelTalkDailyCap == vv });
            }
            m.DropDownItems.Add(cap);
            m.DropDownItems.Add(new ToolStripSeparator());
            m.DropDownItems.Add(new ToolStripMenuItem("今天已调用 " + TalkLimiter.CallsToday(DateTime.Now) + " / " + _settings.ModelTalkDailyCap + " 次；上次：" + _talkLast) { Enabled = false });
            m.DropDownItems.Add(new ToolStripMenuItem("现在试一次", null, (s, e) => { _talkForce = true; _lastTalkCheck = 0; }) { Enabled = on && Thread.VolatileRead(ref _talkBusy) == 0 });
            m.DropDownItems.Add(new ToolStripMenuItem("发给模型的只有：角色 id、状态、谁在旁边、多久没互动、可用动作和匿名图标编号") { Enabled = false });
            return m;
        }

        private void ChooseTalkProvider(string provider)
        {
            _settings.ModelTalkProvider = provider;
            _settings.ModelTalkModel = "";
            SaveSettings();
        }

        private void ToggleAutoTalk()
        {
            if (_settings.ModelTalkEnabled) { _settings.ModelTalkEnabled = false; SaveSettings(); Log.Info("autotalk off"); return; }
            if (string.IsNullOrEmpty(_settings.ModelTalkProvider))
            {
                MessageBox.Show("先在“模型自主互动 → 使用的模型连接”里选一个（Claude Code CLI 或 Codex CLI），再打开。", "date and ai");
                return;
            }
            var msg = "打开后，空闲的角色偶尔会用 " + AutoTalk.ProviderLabel(_settings.ModelTalkProvider) + " 生成一两句台词和白名单里的小动作。\n\n"
                + "• 每次调用会用掉一点你在这个服务上的额度；最多 " + _settings.ModelTalkMinutes + " 分钟一次、每天 " + _settings.ModelTalkDailyCap + " 次。\n"
                + "• 发出去的只有：角色 id、工作/空闲状态、谁站在旁边、多久没互动、可用动作 id、匿名图标编号（t1、t2）。"
                + "不发屏幕、聊天记录、代码、文件名或路径、账号信息。\n"
                + "• 调用和你的 Agent 工作完全分开：单独起一个一次性进程，不带工具，不保存会话，工作目录是空的临时文件夹。\n"
                + "• 模型只能提议，所有动作仍要通过本地检查；它不能打开程序，也不能推你没授权的图标。\n"
                + "• 本地只记录调用时间、模型名、结果类型和句数，不记录内容。\n\n确定打开吗？";
            if (MessageBox.Show(msg, "打开模型自主互动", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _settings.ModelTalkEnabled = true;
            SaveSettings();
            Log.Info("autotalk on: " + _settings.ModelTalkProvider);
        }
    }
}
