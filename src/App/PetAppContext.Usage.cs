using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using AgentPet.Core;

namespace AgentPet.App
{
    /// <summary>
    /// 余额 / 限额: reads what each agent exposes, shows it in the menus, reports it now and then while she works,
    /// and warns once when a limit is close or the balance is low.
    ///   Claude  — our Claude Code status line writes usage\claude.json (5-hour / weekly windows);
    ///   Codex   — the newest ~/.codex/sessions rollout file (its token_count events carry the rate limits);
    ///   DeepSeek — the DSH plugin sends the account balance and each task's tokens over the event pipe.
    /// </summary>
    internal partial class PetAppContext
    {
        public static readonly string[] UsageSources = { "claude", "codex", "deepseek" };

        private UsageBook _usageBook;
        private UsageAlerts _usageAlerts;
        private UsageReporter _usageReporter;
        private long _nextUsageTick, _nextCodexScan, _nextUsageSave;
        private bool _usageDirty;
        private DateTime _claudeFileTime;
        private string _codexFile;
        private DateTime _codexFileTime;
        private long _codexFileLen = -1;

        private string UsageStatePath { get { return Path.Combine(Path.GetDirectoryName(_settingsPath), "usage-state.json"); } }

        private void EnsureUsage()
        {
            if (_usageBook != null) return;
            _usageBook = new UsageBook();
            _usageAlerts = new UsageAlerts();
            _usageReporter = new UsageReporter(DateTime.UtcNow);
            try
            {
                if (File.Exists(UsageStatePath))
                {
                    var d = Json.ParseObject(File.ReadAllText(UsageStatePath, Encoding.UTF8));
                    _usageBook.Load(d);
                    _usageAlerts.Load(d);
                }
            }
            catch (Exception ex) { Log.Error("usage state: " + ex.Message); }
        }

        private void ApplyUsageSettings()
        {
            _usageAlerts.WarnPercent = _settings.UsageWarnPercent;
            _usageAlerts.CriticalPercent = Math.Max(_settings.UsageWarnPercent, 95);
            _usageAlerts.LowBalance = (decimal)_settings.DeepSeekLowBalance;
            _usageAlerts.CriticalBalance = Math.Min(1m, (decimal)_settings.DeepSeekLowBalance);
            _usageReporter.IntervalMinutes = _settings.UsageReportMinutes;
        }

        /// <summary>DeepSeek plugin: balance and/or a finished task's tokens.</summary>
        private void OnUsageEvent(AgentEvent e)
        {
            EnsureUsage();
            if (e.Source != "deepseek") return;
            var snap = new UsageSnapshot
            {
                Source = "deepseek", UpdatedUtc = DateTime.UtcNow,
                Balances = e.Balances, Bonus = e.Balances != null ? (e.Bonus ?? new List<UsageMoney>()) : null,
                LastTurnTokens = e.Tokens
            };
            var merged = _usageBook.Apply(snap, DateTime.Now);
            if (_settings.TraceEvents || e.Balances != null) Log.Info("usage deepseek: " + (UsageText.Summary(merged, DateTime.UtcNow) ?? "-") + (e.Tokens > 0 ? " tokens+" + e.Tokens : ""));
            AfterUsageUpdate("deepseek");
        }

        /// <summary>Every second from the main tick; does real work every 5 s.</summary>
        private void TickUsage(long now)
        {
            if (now < _nextUsageTick || _exiting) return;
            _nextUsageTick = now + 5000;
            EnsureUsage();
            ApplyUsageSettings();
            var utc = DateTime.UtcNow;
            ReadClaudeUsage();
            if (now >= _nextCodexScan) { _nextCodexScan = now + 15000; ReadCodexUsage(); }
            if (!_settings.HiddenAll)
            {
                foreach (var src in UsageSources)
                {
                    var pet = PetForUsage(src);
                    if (pet == null) continue;
                    bool working = pet.Status == PetStatus.Working || pet.Status == PetStatus.Thinking;
                    var snap = _usageBook.Get(src);
                    if (!_usageReporter.Due(src, working, snap, utc)) continue;
                    var line = UsageText.Report(snap, utc);
                    if (line != null && pet.Say(line, now, 5500)) Log.Info("usage report " + src + ": " + line);
                }
            }
            if (_usageDirty && now >= _nextUsageSave) { _nextUsageSave = now + 30000; SaveUsageState(); }
        }

        /// <summary>Codex just did something: look at its session file on the next tick.</summary>
        private void PokeCodexUsage() { _nextCodexScan = 0; _nextUsageTick = Math.Min(_nextUsageTick, Now + 2000); }

        private void ReadClaudeUsage()
        {
            try
            {
                var f = new FileInfo(UsageFiles.ClaudePath);
                if (!f.Exists || f.LastWriteTimeUtc == _claudeFileTime) return;
                _claudeFileTime = f.LastWriteTimeUtc;
                var s = UsageFiles.Read(f.FullName);
                if (s == null) return;
                s.Source = "claude";
                _usageBook.Apply(s, DateTime.Now);
                AfterUsageUpdate("claude");
            }
            catch (Exception ex) { Log.Error("claude usage: " + ex.Message); }
        }

        private void ReadCodexUsage()
        {
            try
            {
                var f = CodexUsage.Newest(CodexUsage.SessionsRoot(), DateTime.Now);
                if (f == null) return;
                if (f.FullName == _codexFile && f.LastWriteTimeUtc == _codexFileTime && f.Length == _codexFileLen) return;
                _codexFile = f.FullName; _codexFileTime = f.LastWriteTimeUtc; _codexFileLen = f.Length;
                var s = CodexUsage.Latest(CodexUsage.Tail(f.FullName));
                if (s == null) return;
                var old = _usageBook.Get("codex");
                if (old != null && old.UpdatedUtc >= s.UpdatedUtc && old.HasLimits) return;   // nothing newer
                _usageBook.Apply(s, DateTime.Now);
                AfterUsageUpdate("codex");
            }
            catch (Exception ex) { Log.Error("codex usage: " + ex.Message); }
        }

        private void AfterUsageUpdate(string source)
        {
            _usageDirty = true;
            ApplyUsageSettings();
            var utc = DateTime.UtcNow;
            var snap = _usageBook.Get(source);
            // A reading older than a day says little about now: show it, but don't warn about it.
            if (snap == null || utc - snap.UpdatedUtc > TimeSpan.FromDays(1)) return;
            foreach (var a in _usageAlerts.Check(snap, utc)) SpeakUsageAlert(a);
        }

        private void SpeakUsageAlert(UsageAlert a)
        {
            var now = Now;
            var target = ChatTargets.Find(a.Source);
            Log.Info("usage alert " + a.Source + " level " + a.Level + ": " + a.Line);
            _usageReporter.Reported(a.Source, DateTime.UtcNow);
            var pet = PetForUsage(a.Source);
            if (pet != null && !_settings.HiddenAll) { pet.Emote("！", now); pet.Say(a.Line, now, 7000); }
            if (_settings.UsageAlertsInDialog && target != null)
            {
                if (_chat == null || _chat.IsDisposed) EnsureChat();
                if (_chat != null && !_chat.IsDisposed) _chat.AddUsageNote(target, a.Line);
            }
        }

        private PetWindow PetForUsage(string source)
        {
            var t = ChatTargets.Find(source);
            return t == null ? null : PetForChat(t, null, null);
        }

        private void SaveUsageState()
        {
            try
            {
                _usageDirty = false;
                _usageAlerts.Prune(DateTime.UtcNow);
                var d = new Dictionary<string, object>();
                _usageBook.Save(d);
                _usageAlerts.Save(d);
                var tmp = UsageStatePath + ".tmp";
                File.WriteAllText(tmp, Json.CreateSerializer().Serialize(d), new UTF8Encoding(false));
                if (File.Exists(UsageStatePath)) File.Replace(tmp, UsageStatePath, null);
                else File.Move(tmp, UsageStatePath);
            }
            catch (Exception ex) { Log.Error("usage save: " + ex.Message); }
        }

        // ---------------- menus ----------------
        private static string UsageAgentName(string src) { return src == "claude" ? "Claude" : src == "codex" ? "Codex" : "DeepSeek"; }

        /// <summary>Why there is nothing to show yet, per agent.</summary>
        private static string UsageMissingNote(string src)
        {
            switch (src)
            {
                case "claude": return "还没有数据：在终端里用一次 Claude Code（状态栏会带出 5 小时 / 每周额度）";
                case "codex": return "还没有数据：Codex 跑一次任务后就有";
                default: return "还没有数据：需要已登录 DeepSeek 账号的 DeepSeek Harness（装好新插件并重启 DSH）";
            }
        }

        private IEnumerable<ToolStripItem> UsageLines(string src)
        {
            EnsureUsage();
            var s = _usageBook.Get(src);
            var utc = DateTime.UtcNow;
            var sum = UsageText.Summary(s, utc);
            if (sum == null)
            {
                yield return new ToolStripMenuItem(UsageMissingNote(src)) { Enabled = false };
                yield break;
            }
            if (s.HasLimits)
                foreach (var w in s.Windows)
                {
                    var when = w.ResetsUtc.HasValue && w.ResetsUtc.Value > utc ? "，" + UsageText.When(w.ResetsUtc, DateTime.Now) + " 重置" : "";
                    yield return new ToolStripMenuItem(UsageText.WindowLabel(w) + "额度：已用 " + Math.Round(w.EffectivePercent(utc)) + "%" + when) { Enabled = false };
                }
            if (s.HasBalance)
            {
                var bonus = s.Bonus != null && s.Bonus.Any(b => b.Amount > 0) ? "（含赠送 " + string.Join(" + ", s.Bonus.Where(b => b.Amount > 0).Select(UsageText.Money).ToArray()) + "）" : "";
                yield return new ToolStripMenuItem("账户余额：" + UsageText.Money(s.Available()) + bonus) { Enabled = false };
            }
            if (src == "deepseek" && s.TodayTokens > 0 && s.TodayDate == DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                yield return new ToolStripMenuItem("今天用了 " + UsageText.Tokens(s.TodayTokens) + " token（上一个任务 " + UsageText.Tokens(s.LastTurnTokens) + "）") { Enabled = false };
            if (src == "codex" && s.SessionTokens > 0)
                yield return new ToolStripMenuItem("最近一次会话用了 " + UsageText.Tokens(s.SessionTokens) + " token") { Enabled = false };
            if (s.LimitReached) yield return new ToolStripMenuItem("⚠ 上次已经撞到限额") { Enabled = false };
            var t = s.UpdatedUtc.ToLocalTime();
            yield return new ToolStripMenuItem("更新于 " + (t.Date == DateTime.Today ? t.ToString("HH:mm") : t.ToString("M月d日 HH:mm"))) { Enabled = false };
        }

        /// <summary>Right-click menu of a character: her own quota, and “说说用量”.</summary>
        private void AddPetUsageMenu(ContextMenuStrip m, PetWindow pet)
        {
            var src = UsageSources.FirstOrDefault(x => x == pet.Instance.AgentType);
            if (src == null) return;
            var u = new ToolStripMenuItem("用量 / 余额");
            foreach (var it in UsageLines(src)) u.DropDownItems.Add(it);
            u.DropDownItems.Add(new ToolStripSeparator());
            u.DropDownItems.Add(new ToolStripMenuItem("让她说说现在的用量", null, (s, e) =>
            {
                var line = UsageText.Report(_usageBook.Get(src), DateTime.UtcNow);
                pet.Say(line ?? "我还不知道自己的用量呢……" , Now, 5500);
            }));
            m.Items.Add(u);
        }

        private ToolStripMenuItem BuildUsageTrayMenu()
        {
            var m = new ToolStripMenuItem("用量与余额");
            foreach (var src in UsageSources)
            {
                var sub = new ToolStripMenuItem(UsageAgentName(src) + "：" + (UsageText.Summary(_usageBook == null ? null : _usageBook.Get(src), DateTime.UtcNow) ?? "暂无数据"));
                foreach (var it in UsageLines(src)) sub.DropDownItems.Add(it);
                m.DropDownItems.Add(sub);
            }
            m.DropDownItems.Add(new ToolStripSeparator());
            var rep = new ToolStripMenuItem("工作时偶尔汇报" + (_settings.UsageReportMinutes > 0 ? "（每 " + _settings.UsageReportMinutes + " 分钟最多一次）" : "")) { Checked = _settings.UsageReportMinutes > 0 };
            foreach (var n in new[] { 10, 20, 30, 60 })
            {
                int v = n;
                rep.DropDownItems.Add(new ToolStripMenuItem("每 " + n + " 分钟最多一次", null, (s, e) => { _settings.UsageReportMinutes = v; SaveSettings(); }) { Checked = _settings.UsageReportMinutes == n });
            }
            rep.DropDownItems.Add(new ToolStripMenuItem("不汇报", null, (s, e) => { _settings.UsageReportMinutes = 0; SaveSettings(); }) { Checked = _settings.UsageReportMinutes <= 0 });
            m.DropDownItems.Add(rep);
            var warn = new ToolStripMenuItem("额度用到 " + _settings.UsageWarnPercent + "% 时提醒（95% 再提醒一次）");
            foreach (var n in new[] { 70, 80, 90 })
            {
                int v = n;
                warn.DropDownItems.Add(new ToolStripMenuItem(n + "%", null, (s, e) => { _settings.UsageWarnPercent = v; SaveSettings(); }) { Checked = _settings.UsageWarnPercent == n });
            }
            m.DropDownItems.Add(warn);
            var bal = new ToolStripMenuItem("DeepSeek 余额低于 ¥" + _settings.DeepSeekLowBalance.ToString("0.##", CultureInfo.InvariantCulture) + " 时提醒");
            foreach (var n in new[] { 2.0, 5.0, 10.0, 20.0 })
            {
                double v = n;
                bal.DropDownItems.Add(new ToolStripMenuItem("¥" + n, null, (s, e) => { _settings.DeepSeekLowBalance = v; SaveSettings(); }) { Checked = Math.Abs(_settings.DeepSeekLowBalance - n) < 0.001 });
            }
            m.DropDownItems.Add(bal);
            var dlg = new ToolStripMenuItem("提醒时也在对话框里 @我", null, (s, e) => { _settings.UsageAlertsInDialog = !_settings.UsageAlertsInDialog; SaveSettings(); }) { Checked = _settings.UsageAlertsInDialog };
            m.DropDownItems.Add(dlg);
            return m;
        }
    }
}
