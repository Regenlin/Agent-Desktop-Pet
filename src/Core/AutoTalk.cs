using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>One pet as the model sees it: id, coarse state and who stands near. Nothing else.</summary>
    public class TalkPet
    {
        public string Id;            // character id: claude / codex / deepseek / gemini
        public string State;         // idle / working / thinking / done
        public bool Free;            // may act now (idle, not dragged, not busy)
        public List<string> Near = new List<string>();
        public int MinutesSinceInteraction = -1;   // -1 = none yet
    }

    /// <summary>A desktop target as the model sees it: an opaque id ("t1") and whose it is. No names, no paths.</summary>
    public class TalkTarget
    {
        public string Id;
        public string Owner;     // character id the shortcut belongs to
        public bool CanPush;     // the user allowed pets to push it on their own
        public string Path;      // LOCAL ONLY: never serialised into the request
    }

    public class TalkRequest
    {
        public List<TalkPet> Pets = new List<TalkPet>();
        public List<TalkTarget> Targets = new List<TalkTarget>();
        public string TimeOfDay;     // morning / afternoon / evening / night
        public List<string> Actions = new List<string>();
    }

    public class TalkLine
    {
        public string Role, Text, Action, To, Target;
    }

    /// <summary>
    /// Model-written idle banter: the request (minimal structured state), the strict reply protocol and its
    /// validation. A reply that doesn't validate is dropped whole or line by line; the local rules keep running
    /// either way. The model only proposes: every action is checked again by the app when it is played, and desktop
    /// actions go through DesktopGate like any other.
    /// </summary>
    public static class AutoTalk
    {
        public static readonly string[] Providers = { "claude", "codex" };
        public static bool IsProvider(string p) { return string.IsNullOrEmpty(p) || Providers.Contains(p); }

        public static string ProviderLabel(string p)
        {
            return p == "claude" ? "Claude Code CLI" : p == "codex" ? "Codex CLI" : "（未选择）";
        }

        public static string DefaultModel(string provider) { return provider == "claude" ? "haiku" : ""; }

        public class ActionInfo
        {
            public string Id, Anim, Fallback, Description;
            public int DurationMs;
            public bool NeedsPartner, NeedsTarget;
        }

        /// <summary>The whitelist. Anything else in a reply is rejected.</summary>
        public static readonly ActionInfo[] Actions =
        {
            new ActionInfo { Id = "none", Description = "只说话" },
            new ActionInfo { Id = "wave", Anim = "interact_wave", Fallback = "idle_bounce", Description = "挥手", DurationMs = 2400 },
            new ActionInfo { Id = "cheer", Anim = "interact_cheer", Fallback = "idle_bounce", Description = "加油打气", DurationMs = 2400 },
            new ActionInfo { Id = "celebrate", Anim = "celebrate_self", Fallback = "idle_bounce", Description = "庆祝", DurationMs = 2600 },
            new ActionInfo { Id = "bounce", Anim = "idle_bounce", Fallback = "idle_bounce", Description = "开心地跳", DurationMs = 1800 },
            new ActionInfo { Id = "look_around", Anim = "idle_look", Fallback = "idle_look", Description = "左右张望", DurationMs = 2200 },
            new ActionInfo { Id = "ponder", Anim = "thinking", Fallback = "thinking", Description = "想一想", DurationMs = 2400 },
            new ActionInfo { Id = "question", Anim = "reaction_question", Fallback = "idle_look", Description = "疑惑", DurationMs = 2000 },
            new ActionInfo { Id = "surprised", Anim = "reaction_surprised", Fallback = "idle_bounce", Description = "吃惊", DurationMs = 2000 },
            new ActionInfo { Id = "talk", Anim = "speaking", Fallback = "idle_breathe", Description = "说话", DurationMs = 2600 },
            new ActionInfo { Id = "highfive", Description = "走过去和同伴击掌（to 填同伴 id）", NeedsPartner = true },
            new ActionInfo { Id = "visit_icon", Description = "走到桌面图标旁看看（target 填目标 id）", NeedsTarget = true },
            new ActionInfo { Id = "push_icon", Description = "把允许推的图标推一推（target 填 canPush 的目标 id）", NeedsTarget = true },
        };

        public static ActionInfo Action(string id) { return Actions.FirstOrDefault(a => a.Id == id); }

        public const int MaxLines = 2, MaxChars = 28;

        public static string TimeOfDay(int hour)
        {
            return hour >= 5 && hour < 12 ? "morning" : hour >= 12 && hour < 18 ? "afternoon" : hour >= 18 && hour < 23 ? "evening" : "night";
        }

        /// <summary>The JSON the model receives (exactly what is sent; logged nowhere).</summary>
        public static string RequestJson(TalkRequest r)
        {
            var pets = r.Pets.Select(p => (object)new Dictionary<string, object>
            {
                { "id", p.Id }, { "state", p.State }, { "free", p.Free }, { "near", p.Near.ToArray() },
                { "minutesSinceInteraction", p.MinutesSinceInteraction },
            }).ToList();
            var targets = r.Targets.Select(t => (object)new Dictionary<string, object> { { "id", t.Id }, { "owner", t.Owner }, { "canPush", t.CanPush } }).ToList();
            var d = new Dictionary<string, object>
            {
                { "pets", pets }, { "targets", targets }, { "timeOfDay", r.TimeOfDay }, { "allowedActions", r.Actions.ToArray() },
            };
            return Json.CreateSerializer().Serialize(d);
        }

        public const string Persona =
            "claude：温柔细心的橘发女孩；codex：冷静的白色小龙娘；deepseek：勤快爱吃的蓝发女仆；gemini：好奇的紫色猫耳星星少女。";

        /// <summary>Instructions for the model. Fixed text plus the request JSON; nothing from the user's work.</summary>
        public static string Prompt(TalkRequest r)
        {
            var acts = string.Join("；", Actions.Where(a => r.Actions.Contains(a.Id)).Select(a => a.Id + "=" + a.Description));
            return "你在给 Windows 桌面上的 Q 版桌宠写一两句轻松的闲聊台词。角色：" + Persona + "\n"
                + "下面的 JSON 是桌宠当前状态（只有状态，没有任何用户内容）。只给 free=true 的角色写台词，最多 " + MaxLines + " 句，"
                + "每句不超过 " + MaxChars + " 个字，中文，口语、可爱、不要重复套话，不要提到电脑文件、代码或用户隐私。\n"
                + "可用动作（只能从这里选）：" + acts + "。\n"
                + "只输出一个 JSON 对象，不要解释、不要代码块：{\"lines\":[{\"role\":\"角色id\",\"text\":\"台词\",\"action\":\"动作id\",\"to\":\"user 或同伴id 或 null\",\"target\":\"目标id 或 null\"}]}\n"
                + "状态：" + RequestJson(r);
        }

        /// <summary>JSON schema for CLIs that can enforce structured output (Codex --output-schema).</summary>
        public static string Schema(TalkRequest r)
        {
            var line = new Dictionary<string, object>
            {
                { "type", "object" }, { "additionalProperties", false },
                { "required", new[] { "role", "text", "action", "to", "target" } },
                { "properties", new Dictionary<string, object>
                    {
                        { "role", new Dictionary<string, object> { { "type", "string" }, { "enum", r.Pets.Select(p => p.Id).ToArray() } } },
                        { "text", new Dictionary<string, object> { { "type", "string" }, { "maxLength", MaxChars } } },
                        { "action", new Dictionary<string, object> { { "type", "string" }, { "enum", r.Actions.ToArray() } } },
                        { "to", new Dictionary<string, object> { { "type", new[] { "string", "null" } } } },
                        { "target", new Dictionary<string, object> { { "type", new[] { "string", "null" } } } },
                    } },
            };
            var root = new Dictionary<string, object>
            {
                { "type", "object" }, { "additionalProperties", false }, { "required", new[] { "lines" } },
                { "properties", new Dictionary<string, object> { { "lines", new Dictionary<string, object> { { "type", "array" }, { "maxItems", MaxLines }, { "items", line } } } } },
            };
            return Json.CreateSerializer().Serialize(root);
        }

        private static readonly HashSet<string> LineKeys = new HashSet<string> { "role", "text", "action", "to", "target" };

        /// <summary>
        /// Strict validation of a reply. Returns the lines that passed (possibly none) and, when the reply as a whole
        /// is unusable, an error. Each line: a free pet of the request, 1–MaxChars chars of plain text, a whitelisted
        /// action that the request offered, a partner that is present for highfive, a request target for icon actions
        /// (and one marked canPush for push_icon), and no other keys.
        /// </summary>
        public static List<TalkLine> Parse(string raw, TalkRequest req, out string error)
        {
            error = null;
            var result = new List<TalkLine>();
            if (string.IsNullOrWhiteSpace(raw)) { error = "empty"; return result; }
            int a = raw.IndexOf('{'), b = raw.LastIndexOf('}');
            if (a < 0 || b <= a) { error = "no json"; return result; }
            Dictionary<string, object> j;
            try { j = Json.ParseObject(raw.Substring(a, b - a + 1)); }
            catch (Exception) { error = "bad json"; return result; }
            var lines = Json.Arr(j, "lines");
            if (lines == null) { error = "no lines"; return result; }
            var used = new HashSet<string>();
            foreach (var o in lines)
            {
                if (result.Count >= MaxLines) break;
                var d = o as Dictionary<string, object>;
                if (d == null || d.Keys.Any(k => !LineKeys.Contains(k))) continue;
                var line = new TalkLine
                {
                    Role = d.ContainsKey("role") ? d["role"] as string : null,
                    Text = d.ContainsKey("text") ? d["text"] as string : null,
                    Action = d.ContainsKey("action") ? (d["action"] as string ?? "none") : "none",
                    To = d.ContainsKey("to") ? d["to"] as string : null,
                    Target = d.ContainsKey("target") ? d["target"] as string : null,
                };
                if (line.To == "null" || line.To == "") line.To = null;
                if (line.Target == "null" || line.Target == "") line.Target = null;
                var pet = req.Pets.FirstOrDefault(p => p.Id == line.Role);
                if (pet == null || !pet.Free || !used.Add(pet.Id)) continue;
                line.Text = CleanText(line.Text);
                if (line.Text == null) continue;
                var act = Action(line.Action);
                if (act == null || !req.Actions.Contains(act.Id)) continue;
                if (line.To != null && line.To != "user" && !req.Pets.Any(p => p.Id == line.To && p.Id != pet.Id)) line.To = null;
                if (act.NeedsPartner && (line.To == null || line.To == "user")) continue;
                if (line.Target != null)
                {
                    var t = req.Targets.FirstOrDefault(x => x.Id == line.Target);
                    if (t == null) continue;
                    if (act.Id == "push_icon" && !t.CanPush) continue;
                }
                if (act.NeedsTarget && line.Target == null) continue;
                if (!act.NeedsTarget) line.Target = null;
                result.Add(line);
            }
            if (result.Count == 0 && error == null) error = "no valid line";
            return result;
        }

        /// <summary>Plain single-line text, MaxChars at most; null if it looks like a path, link or markup.</summary>
        public static string CleanText(string s)
        {
            if (s == null) return null;
            s = s.Trim().Trim('"', '“', '”');
            if (s.Length == 0 || s.Length > MaxChars) return null;
            if (s.Any(c => char.IsControl(c))) return null;
            var low = s.ToLowerInvariant();
            if (low.Contains("http") || low.Contains("://") || s.Contains("\\") || s.Contains("<") || s.Contains(">") || s.Contains("`")) return null;
            return s;
        }
    }

    // ===================================================================================================
    public class TalkUsage
    {
        public DateTime Utc { get; set; }
        public string Provider { get; set; }
        public string Model { get; set; }
        /// <summary>ok / invalid / timeout / auth / offline / error / limit</summary>
        public string Result { get; set; }
        public int Lines { get; set; }
    }

    /// <summary>
    /// Call budget and pacing for model banter, plus the usage record (autotalk-usage.json: time, provider, model,
    /// result type and line count only; never the request or the generated text).
    /// </summary>
    public class TalkLimiter
    {
        public List<TalkUsage> Usage = new List<TalkUsage>();
        public string FilePath;
        public int ConsecutiveFailures;

        public static TalkLimiter Load(string file)
        {
            var l = new TalkLimiter { FilePath = file };
            try
            {
                if (file != null && File.Exists(file))
                {
                    var list = Json.CreateSerializer().Deserialize<List<TalkUsage>>(File.ReadAllText(file, Encoding.UTF8));
                    if (list != null) l.Usage = list.Where(u => u != null).ToList();
                }
            }
            catch (Exception) { }
            // Failures at the end of the record still count after a restart (no hammering a signed-out CLI).
            foreach (var u in l.Usage.AsEnumerable().Reverse()) { if (u.Result == "ok") break; l.ConsecutiveFailures++; }
            return l;
        }

        public void Record(TalkUsage u)
        {
            Usage.Add(u);
            ConsecutiveFailures = u.Result == "ok" ? 0 : ConsecutiveFailures + 1;
            if (Usage.Count > 1000) Usage.RemoveRange(0, Usage.Count - 1000);
            if (FilePath == null) return;
            try
            {
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, Json.CreateSerializer().Serialize(Usage), new UTF8Encoding(false));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
            }
            catch (Exception ex) { Log.Error("autotalk usage save failed: " + ex.Message); }
        }

        public int CallsToday(DateTime nowLocal)
        {
            return Usage.Count(u => u.Utc.ToLocalTime().Date == nowLocal.Date);
        }

        public DateTime LastCallUtc { get { return Usage.Count == 0 ? DateTime.MinValue : Usage[Usage.Count - 1].Utc; } }

        /// <summary>
        /// Minutes to wait after the last call: the configured interval, doubled per consecutive failure (max 6 h);
        /// a sign-in problem waits 6 h straight away.
        /// </summary>
        public double WaitMinutes(int intervalMinutes)
        {
            if (Usage.Count > 0 && Usage[Usage.Count - 1].Result == "auth") return 360;
            double m = intervalMinutes * Math.Pow(2, Math.Min(6, ConsecutiveFailures));
            return Math.Min(360, m);
        }

        /// <summary>Null when a call may be made now, else why not.</summary>
        public string Blocked(DateTime nowUtc, int intervalMinutes, int dailyCap)
        {
            if (CallsToday(nowUtc.ToLocalTime()) >= dailyCap) return "今天的调用次数用完了（" + dailyCap + " 次）";
            var wait = WaitMinutes(intervalMinutes);
            if ((nowUtc - LastCallUtc).TotalMinutes < wait) return "间隔未到";
            return null;
        }
    }

    /// <summary>Drops repeated lines and repeated actions (per role) so banter never loops on the same thing.</summary>
    public class TalkDedupe
    {
        private readonly LinkedList<string> _recent = new LinkedList<string>();
        private readonly Dictionary<string, DateTime> _lastAction = new Dictionary<string, DateTime>();
        public int Keep = 60;
        public TimeSpan ActionCooldown = TimeSpan.FromMinutes(10);

        public static string Norm(string s) { return new string((s ?? "").Where(c => !char.IsPunctuation(c) && !char.IsWhiteSpace(c) && !char.IsSymbol(c)).ToArray()); }

        /// <summary>Filters lines in place: repeated text dropped, a repeated action (same role, within the cooldown) becomes "none".</summary>
        public List<TalkLine> Filter(List<TalkLine> lines, DateTime utc)
        {
            var r = new List<TalkLine>();
            foreach (var l in lines)
            {
                var n = Norm(l.Text);
                if (n.Length == 0 || _recent.Contains(n)) continue;
                DateTime last;
                if (l.Action != "none" && _lastAction.TryGetValue(l.Role + "/" + l.Action, out last) && utc - last < ActionCooldown) { l.Action = "none"; l.Target = null; l.To = l.To == "user" ? "user" : null; }
                r.Add(l);
            }
            return r;
        }

        public void Played(TalkLine l, DateTime utc)
        {
            _recent.AddLast(Norm(l.Text));
            while (_recent.Count > Keep) _recent.RemoveFirst();
            if (l.Action != "none") _lastAction[l.Role + "/" + l.Action] = utc;
        }
    }
}
