using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AgentPet.Core
{
    public class SavedPosition
    {
        public int X { get; set; }
        public int Y { get; set; }
    }

    /// <summary>Persisted settings. Contains no prompts, chat text, code or credentials.</summary>
    public class PetSettings
    {
        public int Version { get; set; }
        public string AssetRoot { get; set; }
        /// <summary>Character display width in logical px at 100% scaling (frames are 512px).</summary>
        public int DisplaySize { get; set; }
        public int PollIntervalMs { get; set; }
        public List<AgentRule> Rules { get; set; }
        /// <summary>Agent type -> character folder id in the asset package.</summary>
        public Dictionary<string, string> CharacterMap { get; set; }
        /// <summary>"agentType#slot" -> last window position (physical px).</summary>
        public Dictionary<string, SavedPosition> Positions { get; set; }
        /// <summary>"auto" rotates the three idles; otherwise a fixed idle state id.</summary>
        public string IdleMode { get; set; }
        public Dictionary<string, double> IdleWeights { get; set; }
        public bool HiddenAll { get; set; }
        public bool LockPosition { get; set; }
        public bool ShowSimulatedTag { get; set; }
        /// <summary>Idle walk: after WalkMinIdleSeconds–WalkMaxIdleSeconds of idling, start with WalkProbability.</summary>
        public bool WalkEnabled { get; set; }
        /// <summary>"stay" 原地待命, "wander" 到处走动 (default), "follow" 跟随鼠标. Replaces WalkEnabled.</summary>
        public string MoveMode { get; set; }
        /// <summary>Per-character override (agent type → move mode). Missing = use <see cref="MoveMode"/>.</summary>
        public Dictionary<string, string> MoveModeByAgent { get; set; }

        /// <summary>Per-character idle choice ("auto" or a fixed idle that character has). Missing = <see cref="IdleMode"/>.</summary>
        public Dictionary<string, string> IdleModeByAgent { get; set; }
        /// <summary>Sleep (idle_sleep) as a rare long idle; any real status wakes the pet at once.</summary>
        public bool SleepEnabled { get; set; }
        /// <summary>One pet finishes → it celebrates and the others cheer (v4 assets).</summary>
        public bool CelebrationsEnabled { get; set; }
        /// <summary>Idle pets sometimes walk over to a working companion and cheer them on (v4 assets).</summary>
        public bool EncourageEnabled { get; set; }
        /// <summary>Share of idle walks that become an encouragement visit when someone is working.</summary>
        public double EncourageShare { get; set; }
        /// <summary>Share of greetings (and bumps) that become a high-five (interact_highfive) instead of a wave.</summary>
        public double HighFiveShare { get; set; }

        /// <summary>Idle pets sometimes go and sit on the chat input box in their own agent's window.</summary>
        public bool InputBoxEnabled { get; set; }
        /// <summary>Share of idle walks that become a visit to the input box (when it can be found).</summary>
        public double InputBoxShare { get; set; }
        /// <summary>Auto: her agent window opened and kept open this many seconds → she may come to peek.</summary>
        public bool InputBoxAutoEnabled { get; set; }
        /// <summary>Shake her left-right while held → dizzy (drawn pack); Gentle = shorter, no shake frames.</summary>
        public bool ShakeDizzyEnabled { get; set; }
        /// <summary>Log every status event (source, event name, session id prefix only) for troubleshooting.</summary>
        public bool TraceEvents { get; set; }
        public bool ShakeDizzyGentle { get; set; }
        /// <summary>Read the running marks in the Claude window, so work in the cloud shows too (<see cref="WindowActivity"/>).</summary>
        public bool ClaudeWindowStatus { get; set; }
        public int InputBoxAutoSeconds { get; set; }
        public double InputBoxAutoChance { get; set; }

        public string IdleModeFor(string agentType)
        {
            string m;
            if (agentType != null && IdleModeByAgent != null && IdleModeByAgent.TryGetValue(agentType, out m) && !string.IsNullOrEmpty(m)) return m;
            return string.IsNullOrEmpty(IdleMode) ? "auto" : IdleMode;
        }

        /// <summary>The move mode that applies to one character.</summary>
        public string ModeFor(string agentType)
        {
            string m;
            if (agentType != null && MoveModeByAgent != null && MoveModeByAgent.TryGetValue(agentType, out m) && MoveModes.IsValid(m)) return m;
            return MoveModes.IsValid(MoveMode) ? MoveMode : MoveModes.Wander;
        }
        public double WalkProbability { get; set; }
        public int WalkMinIdleSeconds { get; set; }
        public int WalkMaxIdleSeconds { get; set; }
        /// <summary>Multiplier on the asset walking speed (24 px/s at 256 px). Default 1.5 → 36 px/s.</summary>
        public double WalkSpeedScale { get; set; }
        /// <summary>Idle pets say a line now and then (every 20–60 s, 60% chance).</summary>
        public bool IdleChatEnabled { get; set; }
        /// <summary>No walking and no pair interactions (idle rotation stays in place).</summary>
        public bool ReduceMotion { get; set; }
        /// <summary>Also reduce motion when Windows "animation effects" are turned off.</summary>
        public bool FollowSystemReduceMotion { get; set; }
        /// <summary>Pair interactions: probability per qualifying occurrence and per-pair cooldown.</summary>
        public bool InteractionsEnabled { get; set; }
        public double InteractionProbability { get; set; }
        public int PairCooldownSeconds { get; set; }
        public bool IconInteractionsEnabled { get; set; }
        /// <summary>Agent type → chosen desktop item (full path). Missing or empty = the agent's own shortcut, if any.</summary>
        public Dictionary<string, string> IconTargets { get; set; }
        /// <summary>Share of idle walks that go to the target icon instead (if it is visible).</summary>
        public double IconVisitShare { get; set; }
        /// <summary>Chance to visit the icon right after the agent finishes a task.</summary>
        public double IconOnDoneProbability { get; set; }
        /// <summary>Calibration added to the computed spot (physical px), for other icon sizes.</summary>
        public int IconOffsetX { get; set; }
        public int IconOffsetY { get; set; }
        public bool LaunchAtStartup { get; set; }

        /// <summary>Agent type → role whose character it shares (antigravity → gemini). Shared agents show ONE character.</summary>
        public Dictionary<string, string> SharedRoles { get; set; }
        /// <summary>Explicit model id prefix → character role table for Antigravity sessions. Unlisted models stay on the host character.</summary>
        public List<ModelRoleRule> ModelRoleMap { get; set; }
        /// <summary>Chat window: working folder for tasks, and whether the conversation log is kept on disk.</summary>
        public string ChatWorkDir { get; set; }
        public bool ChatKeepHistory { get; set; }
        /// <summary>true: replies stay in the dialog instead of the speech bubble over the character's head.</summary>
        public bool ChatRepliesInDialog { get; set; }
        /// <summary>Minutes without a message from you before a character @s you in the chat dialog to ask for new work. 0 = never.</summary>
        public int ChatNudgeMinutes { get; set; }
        public string ChatHotkey { get; set; }
        /// <summary>While working, a character reports her quota at most this often (minutes). 0 = never.</summary>
        public int UsageReportMinutes { get; set; }
        /// <summary>Warn when a rate-limit window reaches this percentage (a second warning at 95%).</summary>
        public int UsageWarnPercent { get; set; }
        /// <summary>DeepSeek: warn when the balance falls to this amount (CNY); a second warning at ¥1.</summary>
        public double DeepSeekLowBalance { get; set; }
        /// <summary>Quota warnings also @ you in the chat dialog (not only the bubble).</summary>
        public bool UsageAlertsInDialog { get; set; }

        // ---------------- phase 3 ----------------
        /// <summary>Desktop icon operations (move / open). Default and after any upgrade: read-only, nothing granted.</summary>
        public DesktopOpsSettings DesktopOps { get; set; }
        /// <summary>Model-written idle banter (off by default; only the connection the user picked; see AutoTalk).</summary>
        public bool ModelTalkEnabled { get; set; }
        /// <summary>"claude" or "codex" (the agent CLI used for banter, in a separate tool-less one-shot run). Empty = none chosen.</summary>
        public string ModelTalkProvider { get; set; }
        /// <summary>Model id passed to that CLI; empty = the provider default (Claude: haiku).</summary>
        public string ModelTalkModel { get; set; }
        /// <summary>At most one model call per this many minutes.</summary>
        public int ModelTalkMinutes { get; set; }
        /// <summary>At most this many model calls per day (local time).</summary>
        public int ModelTalkDailyCap { get; set; }
        public int ModelTalkTimeoutSeconds { get; set; }
        /// <summary>"全部暂停": no walking, visits, pair scenes, idle chatter, model calls or desktop operations.</summary>
        public bool PauseAll { get; set; }
        /// <summary>Hide the pets while a full-screen app (game, video, slideshow) is in front.</summary>
        public bool HideInFullscreen { get; set; }
        /// <summary>Copies of settings.json kept in the backups folder (one per start, newest kept).</summary>
        public int SettingsBackups { get; set; }

        /// <summary>Scalar defaults live here so fields missing from a loaded file keep them.</summary>
        public const int CurrentVersion = 7;

        public PetSettings()
        {
            Version = CurrentVersion;
            DisplaySize = 256;
            PollIntervalMs = 2000;
            IdleMode = "auto";
            ShowSimulatedTag = true;
            InteractionsEnabled = true;
            InteractionProbability = 0.2;
            PairCooldownSeconds = 60;
            IconInteractionsEnabled = true;
            WalkEnabled = true;
            MoveMode = MoveModes.Wander;
            SleepEnabled = true;
            CelebrationsEnabled = true;
            EncourageEnabled = true;
            EncourageShare = 0.5;
            HighFiveShare = 0.5;
            InputBoxEnabled = true;
            InputBoxShare = 0.3;
            InputBoxAutoEnabled = true;
            ClaudeWindowStatus = true;
            ShakeDizzyEnabled = true;
            InputBoxAutoSeconds = 20;
            InputBoxAutoChance = 0.6;
            WalkProbability = 0.5;
            WalkMinIdleSeconds = 10;
            WalkMaxIdleSeconds = 30;
            WalkSpeedScale = 1.5;
            IdleChatEnabled = true;
            IconVisitShare = 0.3;
            IconOnDoneProbability = 0.3;
            FollowSystemReduceMotion = true;
            ChatKeepHistory = true;
            ChatNudgeMinutes = 60;
            ChatHotkey = "Ctrl+Alt+Space";
            UsageReportMinutes = 20;
            UsageWarnPercent = 80;
            DeepSeekLowBalance = 5;
            UsageAlertsInDialog = true;
            DesktopOps = new DesktopOpsSettings();
            ModelTalkProvider = "";
            ModelTalkModel = "";
            ModelTalkMinutes = 15;
            ModelTalkDailyCap = 24;
            ModelTalkTimeoutSeconds = 120;
            HideInFullscreen = true;
            SettingsBackups = 10;
        }

        public static PetSettings CreateDefault()
        {
            var s = new PetSettings();
            s.Rules = DefaultRules.Create();
            s.CharacterMap = DefaultCharacterMap();
            s.Positions = new Dictionary<string, SavedPosition>();
            s.IconTargets = new Dictionary<string, string>();
            s.MoveModeByAgent = new Dictionary<string, string>();
            s.IdleModeByAgent = new Dictionary<string, string>();
            s.IdleWeights = DefaultIdleWeights();
            s.SharedRoles = new Dictionary<string, string> { { "antigravity", "gemini" } };
            s.ModelRoleMap = ModelRoles.Defaults();
            s.ChatWorkDir = DefaultChatDir();
            return s;
        }

        public static Dictionary<string, string> DefaultCharacterMap()
        {
            return new Dictionary<string, string>
            {
                { "codex", "codex" }, { "claude", "claude" }, { "deepseek", "deepseek" }, { "gemini", "gemini" }
            };
        }

        /// <summary>The project folder (E:\date and ai) when the pet runs from it, else Documents.</summary>
        public static string DefaultChatDir()
        {
            try
            {
                var d = new System.IO.DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
                for (int i = 0; d != null && i < 4; i++, d = d.Parent)
                    if (System.IO.Directory.Exists(System.IO.Path.Combine(d.FullName, "app", "src"))) return d.FullName;
            }
            catch (Exception) { }
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        public static Dictionary<string, double> DefaultIdleWeights()
        {
            return new Dictionary<string, double> { { "idle_breathe", 0.70 }, { "idle_look", 0.12 }, { "idle_bounce", 0.18 } };
        }

        /// <summary>Fills anything missing or invalid after loading an older / hand-edited file.</summary>
        public void Normalize()
        {
            var d = CreateDefault();
            if (Version <= 0) Version = 1;
            if (Version < 2)
            {
                // v1 defaults made pets stand and turn left/right far more often than they walked. Only values
                // still at the old defaults are changed; anything the user picked stays.
                double look;
                if (IdleWeights != null && IdleWeights.TryGetValue("idle_look", out look) && Math.Abs(look - 0.25) < 1e-9
                    && IdleWeights.ContainsKey("idle_breathe") && Math.Abs(IdleWeights["idle_breathe"] - 0.60) < 1e-9)
                    IdleWeights = DefaultIdleWeights();
                if (Math.Abs(WalkProbability - 0.3) < 1e-9) WalkProbability = d.WalkProbability;
                if (WalkMinIdleSeconds == 15 && WalkMaxIdleSeconds == 45) { WalkMinIdleSeconds = d.WalkMinIdleSeconds; WalkMaxIdleSeconds = d.WalkMaxIdleSeconds; }
                Version = 2;
            }
            if (Version < 3)
            {
                // v3: the walk on/off switch became the move mode; walking off means stay in place.
                if (!WalkEnabled) MoveMode = MoveModes.Stay;
                Version = 3;
            }
            if (Version < 4)
            {
                // v4 (phase 2): new default process rules (Antigravity) are added; existing rules stay as edited.
                if (Rules != null)
                    foreach (var r in d.Rules) if (!Rules.Any(x => x != null && x.RuleId == r.RuleId)) Rules.Add(r);
                Version = 4;
            }
            if (Version < 5)
            {
                // v5: characters ask for new work after a long quiet spell (on by default, 60 min).
                ChatNudgeMinutes = d.ChatNudgeMinutes;
                Version = 5;
            }
            if (Version < 6)
            {
                // v6: Claude family names (opus / sonnet / haiku) as model prefixes; the user's own rows stay.
                if (ModelRoleMap != null && ModelRoleMap.Count > 0)
                    foreach (var r in d.ModelRoleMap)
                        if (!ModelRoleMap.Any(x => x != null && string.Equals(x.Prefix, r.Prefix, StringComparison.OrdinalIgnoreCase))) ModelRoleMap.Add(r);
                Version = 6;
            }
            if (Version < 7)
            {
                // v7 (phase 3): desktop operations and model banter are new and start switched off; an older file can
                // never carry a desktop grant in.
                DesktopOps = new DesktopOpsSettings();
                ModelTalkEnabled = false;
                HideInFullscreen = d.HideInFullscreen;
                Version = 7;
            }
            if (DesktopOps == null) DesktopOps = new DesktopOpsSettings();
            DesktopOps.Normalize();
            if (ModelTalkProvider == null) ModelTalkProvider = "";
            if (ModelTalkModel == null) ModelTalkModel = "";
            if (!AutoTalk.IsProvider(ModelTalkProvider)) { ModelTalkProvider = ""; ModelTalkEnabled = false; }
            if (ModelTalkMinutes < 3 || ModelTalkMinutes > 24 * 60) ModelTalkMinutes = d.ModelTalkMinutes;
            if (ModelTalkDailyCap < 1 || ModelTalkDailyCap > 500) ModelTalkDailyCap = d.ModelTalkDailyCap;
            if (ModelTalkTimeoutSeconds < 20 || ModelTalkTimeoutSeconds > 600) ModelTalkTimeoutSeconds = d.ModelTalkTimeoutSeconds;
            if (SettingsBackups < 0 || SettingsBackups > 100) SettingsBackups = d.SettingsBackups;
            if (ChatNudgeMinutes < 0) ChatNudgeMinutes = 0;
            if (UsageReportMinutes < 0) UsageReportMinutes = 0;
            if (UsageWarnPercent < 10 || UsageWarnPercent > 99) UsageWarnPercent = d.UsageWarnPercent;
            if (DeepSeekLowBalance < 0 || double.IsNaN(DeepSeekLowBalance)) DeepSeekLowBalance = d.DeepSeekLowBalance;
            if (SharedRoles == null) SharedRoles = d.SharedRoles;
            if (ModelRoleMap == null || ModelRoleMap.Count == 0) ModelRoleMap = d.ModelRoleMap;
            ModelRoleMap.RemoveAll(r => r == null || string.IsNullOrEmpty(r.Prefix) || string.IsNullOrEmpty(r.Role));
            if (string.IsNullOrEmpty(ChatWorkDir)) ChatWorkDir = d.ChatWorkDir;
            if (ChatHotkey == null) ChatHotkey = d.ChatHotkey;
            if (!MoveModes.IsValid(MoveMode)) MoveMode = MoveModes.Wander;
            if (MoveModeByAgent == null) MoveModeByAgent = new Dictionary<string, string>();
            if (IdleModeByAgent == null) IdleModeByAgent = new Dictionary<string, string>();
            if (EncourageShare < 0 || EncourageShare > 1) EncourageShare = d.EncourageShare;
            if (HighFiveShare < 0 || HighFiveShare > 1) HighFiveShare = d.HighFiveShare;
            if (InputBoxShare < 0 || InputBoxShare > 1) InputBoxShare = d.InputBoxShare;
            if (InputBoxAutoChance < 0 || InputBoxAutoChance > 1) InputBoxAutoChance = d.InputBoxAutoChance;
            if (InputBoxAutoSeconds < 1 || InputBoxAutoSeconds > 3600) InputBoxAutoSeconds = d.InputBoxAutoSeconds;
            foreach (var k in MoveModeByAgent.Where(kv => !MoveModes.IsValid(kv.Value)).Select(kv => kv.Key).ToList()) MoveModeByAgent.Remove(k);
            if (DisplaySize < 96 || DisplaySize > 640) DisplaySize = d.DisplaySize;
            if (PollIntervalMs < 500 || PollIntervalMs > 60000) PollIntervalMs = d.PollIntervalMs;
            if (Rules == null || Rules.Count == 0) Rules = d.Rules;
            foreach (var r in Rules)
            {
                if (r.ExeNames == null) r.ExeNames = new List<string>();
                if (r.PathContains == null) r.PathContains = new List<string>();
                if (r.ExcludeArgs == null) r.ExcludeArgs = new List<string>();
            }
            if (CharacterMap == null) CharacterMap = d.CharacterMap;
            foreach (var kv in d.CharacterMap) if (!CharacterMap.ContainsKey(kv.Key)) CharacterMap[kv.Key] = kv.Value;
            if (Positions == null) Positions = new Dictionary<string, SavedPosition>();
            if (IconTargets == null) IconTargets = new Dictionary<string, string>();
            if (IconVisitShare < 0 || IconVisitShare > 1) IconVisitShare = d.IconVisitShare;
            if (IconOnDoneProbability < 0 || IconOnDoneProbability > 1) IconOnDoneProbability = d.IconOnDoneProbability;
            if (string.IsNullOrEmpty(IdleMode)) IdleMode = "auto";
            if (IdleWeights == null || IdleWeights.Count == 0) IdleWeights = d.IdleWeights;
            if (InteractionProbability < 0 || InteractionProbability > 1) InteractionProbability = d.InteractionProbability;
            if (PairCooldownSeconds < 0) PairCooldownSeconds = d.PairCooldownSeconds;
            if (WalkProbability < 0 || WalkProbability > 1) WalkProbability = d.WalkProbability;
            if (WalkSpeedScale < 0.25 || WalkSpeedScale > 5) WalkSpeedScale = d.WalkSpeedScale;
            if (WalkMinIdleSeconds < 1) WalkMinIdleSeconds = d.WalkMinIdleSeconds;
            if (WalkMaxIdleSeconds < WalkMinIdleSeconds) WalkMaxIdleSeconds = Math.Max(WalkMinIdleSeconds, d.WalkMaxIdleSeconds);
        }
    }

    public static class SettingsStore
    {
        public static string DefaultPath()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentDesktopPet");
            return Path.Combine(dir, "settings.json");
        }

        public static PetSettings Load(string path)
        {
            PetSettings s = null;
            if (File.Exists(path))
            {
                try
                {
                    var text = File.ReadAllText(path, Encoding.UTF8);
                    var ser = Json.CreateSerializer();
                    // A JSON object at the root is required; anything else (or a corrupt file) falls back to defaults.
                    if (ser.DeserializeObject(text) is Dictionary<string, object>)
                        s = ser.Deserialize<PetSettings>(text);
                }
                catch (Exception)
                {
                    try { File.Copy(path, path + ".corrupt", true); } catch (IOException) { }
                    s = null;
                }
            }
            if (s == null) s = PetSettings.CreateDefault();
            s.Normalize();
            return s;
        }

        /// <summary>Atomic write: temp file then replace.</summary>
        public static void Save(string path, PetSettings s)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var text = PrettyJson(Json.CreateSerializer().Serialize(s));
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        /// <summary>Indents compact JSON so the settings file stays hand-editable.</summary>
        public static string PrettyJson(string json)
        {
            var sb = new StringBuilder();
            int indent = 0;
            bool inString = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < json.Length) { sb.Append(json[++i]); }
                    else if (c == '"') inString = false;
                    continue;
                }
                switch (c)
                {
                    case '"': inString = true; sb.Append(c); break;
                    case '{':
                    case '[':
                        sb.Append(c);
                        if (i + 1 < json.Length && (json[i + 1] == '}' || json[i + 1] == ']')) { sb.Append(json[++i]); break; }
                        indent++; NewLine(sb, indent); break;
                    case '}':
                    case ']':
                        indent--; NewLine(sb, indent); sb.Append(c); break;
                    case ',': sb.Append(c); NewLine(sb, indent); break;
                    case ':': sb.Append(": "); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        private static void NewLine(StringBuilder sb, int indent)
        {
            sb.Append("\r\n");
            sb.Append(' ', Math.Max(0, indent) * 2);
        }
    }
}
