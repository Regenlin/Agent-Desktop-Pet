using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using AgentPet.Core;
using Microsoft.Win32;

namespace AgentPet.App
{
    /// <summary>Owns all pets, the tray icon, the process monitor and settings.</summary>
    internal partial class PetAppContext : ApplicationContext
    {
        private static readonly string[] AgentOrder = { "claude", "codex", "deepseek", "gemini" };
        private static readonly Dictionary<string, string> AgentNames = new Dictionary<string, string>
        {
            { "claude", "Claude Code" }, { "codex", "GPT Codex" }, { "deepseek", "DeepSeek Harness" }, { "gemini", "Gemini" }, { "antigravity", "Antigravity" }
        };
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "AgentDesktopPet";

        private readonly string _settingsPath;
        private readonly PetSettings _settings;
        private readonly AssetCatalog _catalog;
        private readonly FrameCache _cache = new FrameCache();
        private readonly Random _rng = new Random();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<string, PetWindow> _pets = new Dictionary<string, PetWindow>();
        private readonly InstanceTracker _tracker = new InstanceTracker();
        private readonly ProcessScanner _scanner = new ProcessScanner();
        private readonly List<AgentInstance> _simulated = new List<AgentInstance>();
        private readonly PresenceHub _hub = new PresenceHub();
        private readonly ReactionGate _reactGate = new ReactionGate();
        private long _lastHubTick;
        private static readonly int OwnPidValue = Process.GetCurrentProcess().Id;
        private int _nextSimId = 1;

        private readonly NotifyIcon _tray;
        private readonly System.Windows.Forms.Timer _animTimer;
        private System.Threading.Timer _monitorTimer;
        private readonly Control _invoker;
        private int _scanBusy;
        private bool _exiting;
        private CommandWindow _commands;
        private EventPipeServer _events;
        private long _lastStatusCheck;
        private DateTime _lastUnmatchedLog = DateTime.MinValue;
        private readonly InteractionCoordinator _pairs;
        private bool _systemReducedMotion;
        private long _lastMotionCheck = -100000;

        public PetAppContext(string settingsPath, PetSettings settings, AssetCatalog catalog)
        {
            _settingsPath = settingsPath;
            _settings = settings;
            _catalog = catalog;
            _pairs = new InteractionCoordinator(_rng);
            _hub.RoleOfAgent = new Dictionary<string, string>(_settings.SharedRoles);
            _hub.SharedAgents = new HashSet<string>(_settings.SharedRoles.Keys.Concat(_settings.SharedRoles.Values));
            _hub.ModelRules = _settings.ModelRoleMap;

            _invoker = new Control();
            _invoker.CreateControl();
            _commands = new CommandWindow(HandleCommand);
            if (!string.IsNullOrEmpty(_settings.ChatHotkey))
            {
                // The configured key may already belong to another program: then try a couple of spares, and say which one works.
                foreach (var key in new[] { _settings.ChatHotkey }.Concat(ChatHotkeySpares.Where(k => k != _settings.ChatHotkey)))
                {
                    if (_commands.RegisterChatHotkey(key)) { _chatHotkey = key; break; }
                    Log.Info("chat hotkey " + key + " not registered (taken or invalid)");
                }
                if (_chatHotkey != null && _chatHotkey != _settings.ChatHotkey) Log.Info("chat hotkey: using " + _chatHotkey + " instead");
            }
            _events = new EventPipeServer(EventPipe.PipeName, OnEventLine);

            _tray = new NotifyIcon();
            _tray.Icon = BuildTrayIcon();
            _tray.Text = "date and ai";
            _tray.ContextMenuStrip = new ContextMenuStrip();
            _tray.ContextMenuStrip.Opening += (s, e) => RebuildTrayMenu();
            _tray.DoubleClick += (s, e) => SetAllHidden(!_settings.HiddenAll);
            RebuildTrayMenu();
            _tray.Visible = true;
            InitDesktopOps();
            InitPolish();

            _animTimer = new System.Windows.Forms.Timer();
            _animTimer.Interval = 33;
            _animTimer.Tick += (s, e) => TickAll();
            _animTimer.Start();

            // First scan right away: agents that were already running before the pet started are found here.
            _monitorTimer = new System.Threading.Timer(_ => ScanInBackground(), null, 0, _settings.PollIntervalMs);
            Log.Info("started; assets=" + _catalog.Root);
        }

        private long Now { get { return _clock.ElapsedMilliseconds; } }

        /// <summary>Commands from a second launch / script (see RemoteCommands).</summary>
        public void HandleCommand(int code)
        {
            if (_exiting) return;
            if (code == RemoteCommands.Show) SetAllHidden(false);
            else if (code == RemoteCommands.Hide) SetAllHidden(true);
            else if (code == RemoteCommands.Exit) ExitApp();
            else if (code == RemoteCommands.Chat) OpenChat();
            else if (code == RemoteCommands.DismissSimulated) { foreach (var i in _simulated.ToList()) DismissSimulated(i); }
            else if (code >= RemoteCommands.SimulateBase && code < RemoteCommands.SimulateBase + RemoteCommands.AgentOrder.Length)
                SummonSimulated(RemoteCommands.AgentOrder[code - RemoteCommands.SimulateBase]);
            else if (code >= RemoteCommands.InputBoxBase && code < RemoteCommands.InputBoxBase + RemoteCommands.AgentOrder.Length)
            {
                var type = RemoteCommands.AgentOrder[code - RemoteCommands.InputBoxBase];
                foreach (var p in _pets.Values.Where(p => p.Instance.AgentType == type && !p.Instance.Simulated).ToList()) TryInputBox(p, true);
            }
            else if (code >= RemoteCommands.HighFiveBase && code < RemoteCommands.HighFiveBase + RemoteCommands.AgentOrder.Length)
            {
                var type = RemoteCommands.AgentOrder[code - RemoteCommands.HighFiveBase];
                var me = _pets.Values.Where(p => p.Instance.AgentType == type && p.Visible).OrderByDescending(p => p.Instance.Simulated).FirstOrDefault();
                var other = me == null ? null : _pets.Values.Where(p => p != me && p.Visible && !p.IsClosing && HighFive.MenuBlock(p.Status, p.Unavailable) == null && HighFive.WhoWalks(me.Status, p.Status) != 0)
                    .OrderBy(p => Math.Abs(p.Left - me.Left) + Math.Abs(p.Top - me.Top)).FirstOrDefault();
                if (me != null && other != null && !TryHighFive(me, other, "menu")) Log.Info("high five command: " + type + " can't go now");
            }
            else if (code >= RemoteCommands.PushIconBase && code < RemoteCommands.OpenIconBase + RemoteCommands.AgentOrder.Length)
            {
                bool push = code < RemoteCommands.OpenIconBase;
                var type = RemoteCommands.AgentOrder[code - (push ? RemoteCommands.PushIconBase : RemoteCommands.OpenIconBase)];
                var me = _pets.Values.FirstOrDefault(p => p.Instance.AgentType == type && p.Visible && !p.IsClosing);
                string no = "no such pet";
                bool ok = me != null && (push ? TryIconPush(me, null, OpInitiator.User, "menu", out no) : TryIconOpen(me, null, OpInitiator.User, out no));
                Log.Info((push ? "push" : "open") + " icon command: " + type + (ok ? " started" : " not started: " + no));
            }
            else if (code == RemoteCommands.TalkNow) { _talkForce = true; _lastTalkCheck = 0; }
        }

        // ---------------- process monitor ----------------
        private readonly Dictionary<string, bool> _ourChildren = new Dictionary<string, bool>();

        /// <summary>True if this pid descends from the pet app (cached per pid; scans run on one thread at a time).</summary>
        private bool StartedByUs(AgentInstance inst)
        {
            bool ours;
            int pid = inst.Pid;
            var key = pid + ":" + inst.StartTime.Ticks;   // pids get reused
            lock (_ourChildren)
            {
                if (_ourChildren.TryGetValue(key, out ours)) return ours;
                if (_ourChildren.Count > 500) _ourChildren.Clear();
            }
            try { ours = ProcessTree.Chain(pid, 24).Skip(1).Any(r => r.Pid == OwnPidValue || TaskHostClient.IsHost(r.Pid)); } catch (Exception) { ours = false; }
            lock (_ourChildren) _ourChildren[key] = ours;
            if (ours) Log.Info("ignored agent process started by the chat dialog pid=" + pid);
            return ours;
        }

        private void ScanInBackground()
        {
            if (Interlocked.Exchange(ref _scanBusy, 1) == 1) return;
            try
            {
                var rules = _settings.Rules;
                bool changed;
                var snap = _scanner.Scan(ProcessMatcher.ExeNamesOf(rules), out changed);
                if (!changed) return;
                var instances = ProcessMatcher.FindMainInstances(snap, rules);
                // Agents the chat dialog started itself (e.g. headless DeepSeek Harness, which runs as "DeepSeek Harness.exe")
                // are not a new character: the dialog already shows them on the agent's own character.
                instances = instances.Where(i => !StartedByUs(i)).ToList();
                if (_invoker.IsHandleCreated && !_exiting) _invoker.BeginInvoke((Action)(() => ApplyReal(instances)));
            }
            catch (Exception ex)
            {
                Log.Error("scan failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _scanBusy, 0);
            }
        }

        private void ApplyReal(List<AgentInstance> instances)
        {
            if (_exiting) return;
            var diff = _tracker.Update(instances);
            foreach (var gone in diff.Exited)
            {
                Log.Info("exited " + gone.AgentType + " pid=" + gone.Pid);
                ApplyChanges(_hub.InstanceExited(gone), null);
            }
            foreach (var inst in diff.Appeared)
            {
                Log.Info("appeared " + inst.AgentType + " pid=" + inst.Pid + " rule=" + inst.RuleId);
                ApplyChanges(_hub.InstanceAppeared(inst), AgentName(inst.AgentType) + " 已启动");
            }
        }

        // ---------------- pets ----------------
        private static string AgentName(string type)
        {
            string n;
            return AgentNames.TryGetValue(type, out n) ? n : type;
        }

        /// <summary>Applies avatar bookkeeping: new characters first, then identity changes, states, removals.</summary>
        private void ApplyChanges(PresenceChanges ch, string greeting)
        {
            foreach (var a in ch.Created) AddPet(a, greeting ?? GreetingFor(a));
            foreach (var a in ch.PrimaryChanged)
            {
                PetWindow pet;
                if (!_pets.TryGetValue(a.Key, out pet)) continue;
                RefreshIdentity(pet, a);
                if (greeting != null && !ch.Created.Contains(a)) pet.ShowBubble(greeting, Now, 3000);
            }
            foreach (var x in ch.Applies)
            {
                PetWindow pet;
                if (_pets.TryGetValue(x.AvatarKey, out pet)) ApplyEvent(pet, x.Kind, x.BoardKey, false, null, x.EventTimeUtc);
            }
            foreach (var a in ch.Removed) RemovePet(a.Key);
            // A member joined / left a shared character: keep its pid set current.
            foreach (var a in _hub.Avatars)
            {
                PetWindow pet;
                if (_pets.TryGetValue(a.Key, out pet) && pet.MemberPids.Count != a.Members.Count) RefreshIdentity(pet, a);
            }
        }

        private string GreetingFor(Avatar a)
        {
            if (a.Primary != null) return AgentName(a.Primary.AgentType) + " 已启动";
            var d = _hub.DelegationsOn(a.Key).FirstOrDefault();
            if (d != null && d.Owner == "dialog") return "我来接任务啦";
            if (d != null) return "来帮 " + AgentName(d.Source) + " 干活啦";
            return AgentName(a.Role);
        }

        /// <summary>The window shows the avatar's role; its Instance is a view of the primary process (Pid 0 = delegated only).</summary>
        private static AgentInstance ViewOf(Avatar a)
        {
            var p = a.Primary;
            if (p == null) return new AgentInstance { AgentType = a.Role, RuleId = "delegated", Pid = 0, StartTime = DateTime.Now, Simulated = a.Simulated };
            return new AgentInstance { AgentType = a.Role, RuleId = p.RuleId, Pid = p.Pid, StartTime = p.StartTime, Simulated = a.Simulated };
        }

        private void RefreshIdentity(PetWindow pet, Avatar a)
        {
            pet.Instance = ViewOf(a);
            pet.MemberPids = new HashSet<int>(a.Members.Select(m => m.Pid));
            pet.HasStatusSource = a.Members.Any(m => m.AgentType == "antigravity");
            pet.AgentDisplayName = a.Members.Count == 0 ? AgentName(a.Role) + "（被召唤）"
                : string.Join(" + ", a.Members.Select(m => AgentName(m.AgentType)).Distinct().ToArray());
        }

        private void AddPet(Avatar avatar, string greeting)
        {
            if (_pets.ContainsKey(avatar.Key)) return;
            var inst = ViewOf(avatar);
            string charId;
            if (!_settings.CharacterMap.TryGetValue(inst.AgentType, out charId)) charId = inst.AgentType;
            CharacterInfo character;
            if (!_catalog.Characters.TryGetValue(charId, out character))
            {
                Log.Error("no character '" + charId + "' for agent " + inst.AgentType);
                return;
            }
            var slot = NextSlot(inst.AgentType);
            var pet = new PetWindow(inst, character, inst.AgentType + "#" + slot, _catalog, _cache, _settings, _rng);
            pet.Key = avatar.Key;
            RefreshIdentity(pet, avatar);
            pet.MenuFactory = BuildPetMenu;
            pet.DragFinished += OnDragFinished;
            pet.AreaProvider = p => Placement.FindArea(ToIntRect(p.Bounds), WorkAreas()) ?? ToIntRect(Screen.PrimaryScreen.WorkingArea);
            pet.MotionAllowed = () => !MotionReduced;
            pet.WalkFinished += p => { SavePosition(p); SaveSettings(); };
            pet.Clock = () => Now;
            pet.IconTripRequest = p => TryIconTrip(p, "walk");
            pet.FollowTarget = FollowGoalFor;
            pet.IconTripEnded += (p, why) => Log.Info("icon visit " + why + " " + p.Instance.AgentType + " pid=" + p.Instance.Pid);
            pet.Neighbors = p => _pets.Values;
            pet.Bumped += OnBumped;
            HookDesktopOps(pet);
            pet.VisitRequest = p => TryEncourage(p) || TryInputBox(p);
            pet.VisitArrived += OnVisitArrived;
            pet.WheelResize += (p, dir) => SetDisplaySize(NextSize(_settings.DisplaySize, dir));
            pet.FadeOutComplete += p => { p.Close(); p.Dispose(); };

            var start = InitialPosition(pet, slot);
            pet.Location = start;
            pet.ApplyLayout(new Point(start.X + 1, start.Y + 1));
            // Size may change with DPI; clamp again to the monitor's work area.
            pet.Location = ClampToScreens(new Rectangle(start, pet.Size)).Location;
            _pets[avatar.Key] = pet;
            pet.StartFadeIn(Now);
            pet.ShowBubble(inst.Simulated ? greeting + "（模拟）" : greeting, Now, 3500);
            if (!_settings.HiddenAll) pet.Show();
        }

        private void RemovePet(string key)
        {
            PetWindow pet;
            if (!_pets.TryGetValue(key, out pet)) return;
            _pets.Remove(key);
            SavePosition(pet);
            if (pet.Visible) pet.StartFadeOut(Now);
            else { pet.Close(); pet.Dispose(); }
        }

        private int NextSlot(string agentType)
        {
            var used = new HashSet<string>(_pets.Values.Select(p => p.SlotKey));
            for (int i = 0; ; i++) if (!used.Contains(agentType + "#" + i)) return i;
        }

        private Point InitialPosition(PetWindow pet, int slot)
        {
            SavedPosition saved;
            if (_settings.Positions.TryGetValue(pet.SlotKey, out saved))
            {
                var areas = WorkAreas();
                var probe = new IntRect(saved.X, saved.Y, Math.Max(64, pet.Width), Math.Max(64, pet.Height));
                if (Placement.FindArea(probe, areas) != null) return new Point(saved.X, saved.Y);
            }
            var primary = Screen.PrimaryScreen.WorkingArea;
            double scale = Native.ScaleAt(new Point(primary.X + 1, primary.Y + 1));
            int w = (int)Math.Round(_settings.DisplaySize * scale);
            int h = w + (int)Math.Round(w * 0.30);
            int globalIndex = _pets.Count;
            var r = Placement.DefaultSlot(ToIntRect(primary), w, h, globalIndex);
            return new Point(r.X, r.Y);
        }

        private static List<IntRect> WorkAreas()
        {
            return Screen.AllScreens.Select(s => ToIntRect(s.WorkingArea)).ToList();
        }

        private static IntRect ToIntRect(Rectangle r) { return new IntRect(r.X, r.Y, r.Width, r.Height); }

        private static Rectangle ClampToScreens(Rectangle r)
        {
            var area = Placement.FindArea(ToIntRect(r), WorkAreas()) ?? ToIntRect(Screen.PrimaryScreen.WorkingArea);
            var c = Placement.Clamp(ToIntRect(r), area);
            return new Rectangle(c.X, c.Y, c.Width, c.Height);
        }

        private void OnDragFinished(PetWindow pet)
        {
            // Re-evaluate DPI when dropped on another monitor, then keep it on-screen.
            var centre = new Point(pet.Left + pet.Width / 2, pet.Top + pet.Height / 2);
            pet.ApplyLayout(centre);
            pet.Location = ClampToScreens(new Rectangle(pet.Location, pet.Size)).Location;
            pet.ForceRedraw();
            SavePosition(pet);
            SaveSettings();
        }

        private void SavePosition(PetWindow pet)
        {
            _settings.Positions[pet.SlotKey] = new SavedPosition { X = pet.Left, Y = pet.Top };
        }

        // ---------------- agent status events ----------------
        /// <summary>Pipe thread: parse, resolve the sender's process chain while it is still alive, then hop to UI.</summary>
        private void OnEventLine(string line)
        {
            var e = AgentEvent.FromWire(line);
            if (e == null) return;
            if (e.Chain.Count == 0 && e.SenderPid > 0 && !e.Simulated)
            {
                try { e.Chain = ProcessTree.Chain(e.SenderPid, 32); }
                catch (Exception ex) { Log.Error("chain: " + ex.Message); }
            }
            if (_invoker.IsHandleCreated && !_exiting) _invoker.BeginInvoke((Action)(() => RouteEvent(e)));
        }

        private readonly Dictionary<string, string> _sessionOwners = new Dictionary<string, string>();

        /// <summary>Every detected process (real identities, not the character views).</summary>
        private IEnumerable<AgentInstance> LiveMembers { get { return _hub.Avatars.SelectMany(a => a.Members); } }

        private void RouteEvent(AgentEvent e)
        {
            if (_exiting) return;
            if (e.Kind == EventKind.Usage) { OnUsageEvent(e); return; }   // a quota reading, never a state
            if (e.Source == "codex" && !e.Simulated) PokeCodexUsage();
            // Started by our own chat window: the chat connection already reports this session's state.
            if (!e.Simulated && e.Chain.Any(c => c.Pid == OwnPidValue || TaskHostClient.IsHost(c.Pid)))
            {
                if (_settings.TraceEvents) Log.Info("event from a chat-window session ignored (connector drives it): " + e.Source + "/" + EventName(e));
                return;
            }
            if (e.Source == "antigravity") { RouteAntigravity(e); return; }
            if (e.Kind == EventKind.React) return;   // pet_react is only offered to Antigravity
            var inst = EventRouter.Match(e, LiveMembers, _sessionOwners);
            if (inst == null)
            {
                // Never redirect to another character; just note it (rate-limited).
                if (DateTime.UtcNow - _lastUnmatchedLog > TimeSpan.FromSeconds(10))
                {
                    _lastUnmatchedLog = DateTime.UtcNow;
                    Log.Info("unmatched event " + e.Source + "/" + EventName(e) + (e.Simulated
                        ? " [simulated] — needs --target-pid of a live " + e.Source + " pet"
                        : " — no live " + e.Source + " instance in the sender's process chain: " + DescribeChain(e)));
                }
                return;
            }
            PetWindow pet;
            var avatar = _hub.AvatarOfInstance(inst.Key);
            if (avatar != null && _pets.TryGetValue(avatar.Key, out pet)) ApplyEvent(pet, e.Kind, e.Session, e.Simulated, e.RawName, e.Simulated ? (DateTime?)null : e.TimeUtc);
        }

        /// <summary>
        /// Antigravity: identity = the Antigravity process (or none found, e.g. the agy CLI in a terminal);
        /// character = the model's role, or the shared Gemini character for Gemini / unknown models.
        /// </summary>
        private readonly Dictionary<string, string> _agModels = new Dictionary<string, string>();

        private void RouteAntigravity(AgentEvent e)
        {
            var inst = EventRouter.Match(e, LiveMembers, _sessionOwners);
            if (e.Simulated && inst == null) { Log.Info("unmatched simulated antigravity event — needs --target-pid of a live antigravity instance"); return; }
            var owner = inst != null ? inst.Key : "";
            var hostRole = _hub.RoleOf("antigravity");
            if (e.Kind == EventKind.React) { React(e, owner); return; }
            // Which character a model maps to (model id and session only — both allowed in the log): once per session and change.
            string lastModel;
            if (!e.Simulated && e.Model != null && (!_agModels.TryGetValue(e.Session ?? "", out lastModel) || lastModel != e.Model))
            {
                _agModels[e.Session ?? ""] = e.Model;
                var mapped = ModelRoles.Resolve(e.Model, _hub.ModelRules);
                Log.Info("antigravity model " + (ModelNames.Sanitize(e.Model) ?? "(unreadable)") + " session=" + e.ShortSession + " -> " + (mapped ?? "not in the table: shared Gemini character"));
            }
            var ch = _hub.Drive("antigravity", owner, e.Session, hostRole, e.Model, e.Kind, DateTime.UtcNow, e.Simulated ? (DateTime?)null : e.TimeUtc, e.Simulated);
            if (_settings.TraceEvents || ch.Created.Count > 0 || ch.Removed.Count > 0 || ch.Applies.Select(x => x.AvatarKey).Distinct().Count() > 1)
                Log.Info("antigravity " + EventName(e) + " session=" + e.ShortSession + " model=" + (e.Model ?? "-") + " owner=" + (inst != null ? "pid " + inst.Pid : "none")
                         + " -> " + string.Join(",", ch.Applies.Select(x => x.AvatarKey + ":" + x.Kind).ToArray()));
            ApplyChanges(ch, null);
        }

        private Supervisor _supervisor;
        /// <summary>Spare chat hotkeys tried when the configured one is taken; the one that works is shown in the tray menu.</summary>
        public static readonly string[] ChatHotkeySpares = { "Ctrl+Alt+Space", "Ctrl+Alt+P", "Ctrl+Shift+Alt+Space" };
        private string _chatHotkey;

        /// <summary>Helpers Antigravity summoned for another model (not her own Gemini role).</summary>
        private List<Delegation> SummonedHelpers()
        {
            return _hub.Delegations.Where(d => d.Source == "antigravity" && d.Owner != "dialog" && d.Role != d.HostRole && _pets.ContainsKey(d.AvatarKey)).ToList();
        }

        /// <summary>The shared Gemini character of the Antigravity process that summoned this helper.</summary>
        private PetWindow HostOf(Delegation d)
        {
            var host = _hub.Avatars.FirstOrDefault(a => a.Members.Any(m => m.Key == d.Owner))
                    ?? _hub.Avatars.FirstOrDefault(a => a.Members.Any(m => m.AgentType == "antigravity"));
            PetWindow pet;
            return host != null && host.Key != d.AvatarKey && _pets.TryGetValue(host.Key, out pet) ? pet : null;
        }

        /// <summary>Summon animation once per new helper; while helpers work, a cheer or a soft-ribbon wave with “快点做快点做”.</summary>
        private void TickSupervisor(long now)
        {
            if (_supervisor == null) _supervisor = new Supervisor(_rng);
            var helpers = SummonedHelpers();
            foreach (var key in _supervisor.NewlySummoned(helpers.Select(d => d.Key)))
            {
                var d = helpers.First(x => x.Key == key);
                var host = HostOf(d);
                if (host == null) continue;
                // She flashes over to the character doing the work (magic smoke), then summons there.
                PetWindow helper;
                if (_pets.TryGetValue(d.AvatarKey, out helper)) PoofBeside(host, helper, now);
                if (host.PlayReaction(Supervisor.SummonAnim, now)) Log.Info("summon animation " + host.Instance.AgentType + " -> " + d.Role);
            }
            var working = helpers.Where(d =>
            {
                PetWindow p;
                return _pets.TryGetValue(d.AvatarKey, out p) && (p.Status == PetStatus.Thinking || p.Status == PetStatus.Working);
            }).ToList();
            if (!_supervisor.Due(now, working.Count > 0)) return;
            var boss = HostOf(working[0]);
            if (boss == null) return;
            boss.WakeUp(now);   // nobody supervises in her sleep
            PetWindow worker;
            if (_pets.TryGetValue(working[0].AvatarKey, out worker)) PoofBeside(boss, worker, now);   // wandered off: back again
            if (boss.IsBusy || boss.SpeechActive) return;
            var move = _supervisor.PickMove(boss.HasAnimation);
            if (move != null && boss.PlayReaction(move, now)) { boss.Say(Supervisor.SuperviseLine, now, 2200); if (_settings.TraceEvents) Log.Info("supervise " + move); }
        }

        /// <summary>Gemini flashes (magic smoke) to stand right beside the character doing her work, unless already there.</summary>
        private bool PoofBeside(PetWindow host, PetWindow helper, long now)
        {
            if (host == helper || host.IsPoofing || !helper.Visible) return false;
            var area = Screen.FromControl(helper).WorkingArea;
            int gap = (int)(helper.Width * 0.62);
            int right = helper.Left + gap, left = helper.Left - gap;
            // The side she is already on, if it fits on the screen; else the other one.
            bool preferRight = host.Left >= helper.Left;
            int x = preferRight ? (right + host.Width <= area.Right ? right : left) : (left >= area.Left ? left : right);
            x = Math.Max(area.Left, Math.Min(area.Right - host.Width, x));
            int y = helper.Bottom - host.Height;
            y = Math.Max(area.Top, Math.Min(area.Bottom - host.Height, y));
            if (Math.Abs(host.Left - x) < helper.Width * 0.35 && Math.Abs(host.Top - y) < helper.Height * 0.25) return false;
            if (!host.PoofTo(x, y, now)) return false;
            Log.Info("poof " + host.Instance.AgentType + " -> beside " + helper.Instance.AgentType);
            return true;
        }

        /// <summary>Model-chosen reaction: whitelisted, rate limited, never over waiting / error.</summary>
        private void React(AgentEvent e, string owner)
        {
            var d = _hub.FindForReaction("antigravity", e.Simulated ? owner : (owner == "" ? null : owner), e.Session);
            PetWindow pet = null;
            if (d != null) _pets.TryGetValue(d.AvatarKey, out pet);
            var verdict = pet == null ? ReactionGate.Verdict.NoSession
                : _reactGate.Check(e.Action, d.Key, d.LastEvent, pet.Status, DateTime.UtcNow);
            if (verdict == ReactionGate.Verdict.Play)
            {
                var r = PetReactions.Get(e.Action);
                var anim = _catalog.HasAnimation(pet.Character.Id, r.Anim) ? r.Anim : r.Fallback;
                bool ok = !pet.IsBusy && pet.PlayScript(new List<Beat> { new Beat { AtMs = 0, DurationMs = r.DurationMs, Anim = anim } }, Now);
                Log.Info("react " + e.Action + " -> " + pet.Instance.AgentType + (ok ? "" : " (busy, skipped)") + (e.Simulated ? " [simulated]" : ""));
            }
            else Log.Info("react " + e.Action + " ignored: " + verdict + (e.Simulated ? " [simulated]" : ""));
        }

        /// <summary>Process names and pids only (no command lines), for diagnosing routing.</summary>
        private static string DescribeChain(AgentEvent e)
        {
            return string.Join(" < ", e.Chain.Select(c =>
            {
                string n;
                try { n = Process.GetProcessById(c.Pid).ProcessName; } catch (Exception) { n = "?"; }
                return n + "#" + c.Pid;
            }));
        }

        private static string EventName(AgentEvent e) { return AgentEvent.KindName(e.Kind) + (e.RawName != null ? "(" + e.RawName + ")" : ""); }

        private void ApplyEvent(PetWindow pet, EventKind kind, string session, bool simulated, string rawName, DateTime? eventTimeUtc = null)
        {
            bool applied = pet.Board.Apply(kind, session, DateTime.UtcNow, simulated, eventTimeUtc);
            if (_settings.TraceEvents)
                Log.Info("event " + pet.Instance.AgentType + " " + (rawName ?? AgentEvent.KindName(kind)) + " session=" + Short(session) + (applied ? "" : " (dropped: late)") + " | " + pet.Board.Describe(DateTime.UtcNow));
            if (!applied) return; // late, out-of-order arrival
            var before = pet.Status;
            pet.SetStatus(pet.Board.Effective(DateTime.UtcNow), Now);
            // Turn tracking for the group celebration: activity arms a turn, its first done fires once.
            if (kind == EventKind.Thinking || kind == EventKind.Working || kind == EventKind.Waiting) _turns.Activity(pet.Key, session);
            else if (kind == EventKind.Done && _turns.IsNewTurn(pet.Key, session)) StartCelebration(pet);
            if (pet.Status != before)
                Log.Info("status " + pet.Instance.AgentType + " pid=" + pet.Instance.Pid + " " + before + " -> " + pet.Status
                    + " via " + AgentEvent.KindName(kind) + "(" + (rawName ?? "-") + ") session=" + Short(session) + (simulated ? " [simulated]" : ""));
        }

        private static string Short(string s) { return string.IsNullOrEmpty(s) ? "-" : (s.Length > 8 ? s.Substring(0, 8) : s); }

        private static string StatusSourceNote(PetWindow pet)
        {
            if (pet.Board.HasRealEvents) return "（来自状态事件）";
            if (pet.Instance.AgentType == "gemini" && !pet.HasStatusSource) return "（Gemini 桌面端没有状态接口）";
            if (pet.Board.SessionCount > 0) return "（模拟）";
            return "（还没收到状态事件）";
        }

        private void TickAll()
        {
            long now = Now;
            if (now - _lastStatusCheck > 500)
            {
                // Expiry of done/error and stale sessions.
                _lastStatusCheck = now;
                var utc = DateTime.UtcNow;
                foreach (var pet in _pets.Values)
                {
                    var before = pet.Status;
                    pet.SetStatus(pet.Board.Effective(utc), now);
                    if (pet.Status != before) Log.Info("status " + pet.Instance.AgentType + " pid=" + pet.Instance.Pid + " " + before + " -> " + pet.Status + " (timeout)");
                }
                EvaluatePairs(utc, now);
                ValidateVisits(now);
                ValidateBoxVisits(now);
                WatchAgentWindows(now);
                WatchClaudeWindow(now);
                // Right after a task finishes (and after the pair rules had their chance), maybe visit the icon.
                foreach (var pet in _pets.Values)
                {
                    if (pet.Status != PetStatus.Done) { _doneHandled.Remove(pet.Key); continue; }
                    if (!_doneHandled.Add(pet.Key)) continue;
                    if (!pet.IsBusy && _settings.ModeFor(pet.Instance.AgentType) == MoveModes.Wander && _rng.NextDouble() < _settings.IconOnDoneProbability) TryIconTrip(pet, "done");
                }
            }
            if (now - _lastHubTick > 1000) { _lastHubTick = now; ApplyChanges(_hub.Tick(DateTime.UtcNow), null); }
            if (now - _lastSeparation > 1000) { _lastSeparation = now; SeparateOverlaps(now); }
            if (now - _lastTripCheck > 1000) { _lastTripCheck = now; ValidateIconTrips(now); }
            WatchBoxSends(now);
            TickNudges(now);
            TickUsage(now);
            TickSupervisor(now);
            TickAutoTalk(now);
            TickFullscreen(now);
            TickPerf(now);
            TickReturns(now);
            foreach (var pet in _pets.Values.ToList()) pet.Tick(now);
            TickSpeech(now);
            // Pets fading out are no longer in _pets; keep ticking them until closed.
            foreach (Form f in Application.OpenForms.Cast<Form>().ToList())
            {
                var p = f as PetWindow;
                if (p != null && p.IsClosing && !p.IsDisposed) p.Tick(now);
            }
        }

        // ---------------- autonomy ----------------
        /// <summary>"减少动态" from the menu, or Windows animation effects turned off (checked every 5 s).</summary>
        private bool MotionReduced
        {
            get
            {
                if (_settings.ReduceMotion || _settings.PauseAll) return true;   // 全部暂停 also stops all autonomous movement
                if (!_settings.FollowSystemReduceMotion) return false;
                long now = Now;
                if (now - _lastMotionCheck > 5000)
                {
                    _lastMotionCheck = now;
                    _systemReducedMotion = !Native.SystemAnimationsEnabled();
                }
                return _systemReducedMotion;
            }
        }

        private void EvaluatePairs(DateTime utc, long now)
        {
            _pairs.Enabled = _settings.InteractionsEnabled && !MotionReduced;
            _pairs.DoneRuleEnabled = !CelebrationsOn;   // the group show handles "someone finished" when it can
            _pairs.Probability = _settings.InteractionProbability;
            _pairs.CooldownSeconds = _settings.PairCooldownSeconds;
            var snaps = _pets.Values.Select(p => new PetSnapshot
            {
                Key = p.Key,
                Status = p.Status,
                StatusCapable = p.Instance.Simulated || p.Instance.AgentType != "gemini" || p.HasStatusSource,
                Busy = p.IsBusy,
                CenterX = p.Left + p.Width / 2.0,
                Bottom = p.Bottom,
                Width = p.CharPx,
            }).ToList();
            foreach (var plan in _pairs.Evaluate(snaps, utc))
            {
                PetWindow a, b;
                if (!_pets.TryGetValue(plan.KeyA, out a) || !_pets.TryGetValue(plan.KeyB, out b)) continue;
                if (plan.Rule == PairRule.IdleGreeting && _rng.NextDouble() < _settings.HighFiveShare && TryHighFive(a, b, "greeting")) continue;
                bool okA = a.PlayScript(plan.BeatsA, now);
                bool okB = b.PlayScript(plan.BeatsB, now);
                NoteInteraction(a); NoteInteraction(b);
                Log.Info("interaction " + plan.Rule + " " + a.Instance.AgentType + "#" + a.Instance.Pid + " & " + b.Instance.AgentType + "#" + b.Instance.Pid
                    + (okA && okB ? "" : " (partly skipped)"));
            }
        }

        // ---------------- v4 group celebration & encouragement ----------------
        private readonly DoneTurnTracker _turns = new DoneTurnTracker();
        private GroupCelebration _celebration;
        private readonly EncouragePlanner _encourage = new EncouragePlanner();
        private class VisitState { public EncourageVisit Plan; public bool Cheering; }
        private readonly Dictionary<string, VisitState> _visits = new Dictionary<string, VisitState>();   // visitor key -> visit

        private bool CatalogHas(string anim) { return _catalog.Characters.Values.Any(c => c.AnimationConfigs.ContainsKey(anim)); }
        private bool CelebrationsOn { get { return _settings.CelebrationsEnabled && !MotionReduced && CatalogHas("celebrate_self"); } }

        /// <summary>A real (deduplicated) finished turn: the finisher celebrates, everyone else who can cheers.</summary>
        private void StartCelebration(PetWindow leader)
        {
            if (!CelebrationsOn) return;
            if (_celebration == null) _celebration = new GroupCelebration(_rng);
            var members = _pets.Values.Select(p => new CelebrationMember
            {
                Key = p.Key,
                Status = p.Status,
                Available = !p.Unavailable,
                HasCelebrate = _catalog.HasAnimation(p.Character.Id, "celebrate_self"),
                HasCheer = _catalog.HasAnimation(p.Character.Id, "interact_cheer"),
            }).ToList();
            var plan = _celebration.OnDone(leader.Key, members, DateTime.UtcNow);
            if (plan == null) return;
            long now = Now;
            foreach (var kv in plan.Scripts)
            {
                PetWindow p;
                if (!_pets.TryGetValue(kv.Key, out p)) continue;
                EndVisitOf(p, now);          // the show wins over a pair visit (one scheduler per pet at a time)
                p.CancelTrip(now, null);
                p.PlayScript(kv.Value, now);
            }
            Log.Info("celebration " + (plan.Merged ? "merged " : "") + leader.Instance.AgentType + " pid=" + leader.Instance.Pid + " with " + (plan.Scripts.Count - (plan.Scripts.ContainsKey(leader.Key) ? 1 : 0)) + " cheering");
        }

        private static VisitPet ToVisitPet(PetWindow p)
        {
            return new VisitPet
            {
                Key = p.Key, Status = p.Status,
                StatusCapable = p.Instance.Simulated || p.Instance.AgentType != "gemini" || p.HasStatusSource,
                Available = !p.Unavailable, X = p.Left, Y = p.Top, Width = p.Width, Height = p.Height, CharPx = p.CharPx,
            };
        }

        /// <summary>Called when an idle walk is about to start: maybe walk over to a working companion instead.</summary>
        private bool TryEncourage(PetWindow visitor)
        {
            if (!_settings.EncourageEnabled || MotionReduced || !_catalog.HasAnimation(visitor.Character.Id, "encourage_work")) return false;
            if (_rng.NextDouble() >= _settings.EncourageShare) return false;
            var area = Placement.FindArea(ToIntRect(visitor.Bounds), WorkAreas());
            var plan = _encourage.Plan(ToVisitPet(visitor), _pets.Values.Select(ToVisitPet).ToList(), area, DateTime.UtcNow);
            if (plan == null) return false;
            if (!visitor.StartVisit(plan.X, plan.Y, Now)) return false;
            _encourage.Begin(plan, DateTime.UtcNow);
            _visits[visitor.Key] = new VisitState { Plan = plan };
            Log.Info("encourage start " + visitor.Instance.AgentType + " -> " + ShortKey(plan.TargetKey));
            return true;
        }

        private string ShortKey(string key)
        {
            PetWindow p;
            return _pets.TryGetValue(key, out p) ? p.Instance.AgentType + " pid=" + p.Instance.Pid : key;
        }

        // ---------------- sitting on the agent's own input box ----------------
        private class BoxVisit
        {
            public IntPtr Window; public IntRect WindowRect, Box; public bool Sitting; public long CheckedMs;
            /// <summary>Card padding above the editable area (px), fixed when the visit starts.</summary>
            public int Pad;
            /// <summary>The box's UI Automation element and the background re-read of its bounds.</summary>
            public System.Windows.Automation.AutomationElement Element; public bool Tracking; public long TrackedMs;
            public long SatMs, LastTypingMs = -1; public bool Leaving;
            public readonly TypingDetector Typing = new TypingDetector();
            public readonly SendKeyWatch Send = new SendKeyWatch();
        }

        /// <summary>Every frame while she sits on a box: Enter in her agent's window means the message went out — she climbs out right away.</summary>
        private void WatchBoxSends(long now)
        {
            if (_boxVisits.Count == 0) return;
            bool enter = AgentWindows.EnterDown(), shift = enter && AgentWindows.ShiftDown();
            foreach (var kv in _boxVisits.ToList())
            {
                var v = kv.Value;
                if (!v.Sitting || v.Leaving) continue;
                if (!v.Send.Update(enter, shift, AgentWindows.IsForeground(v.Window))) continue;
                PetWindow pet;
                if (_pets.TryGetValue(kv.Key, out pet)) ClimbOut(pet, v, "message sent", now);
            }
        }

        /// <summary>Leaves the box now: she rises back to full height, then the visit ends.</summary>
        private void ClimbOut(PetWindow pet, BoxVisit v, string why, long now)
        {
            if (v.Leaving) return;
            v.Leaving = true;
            pet.SetPeekTyping(false, now);
            pet.EndPeek(now);
            if (why == "message sent") pet.Say("发出去啦～", now, 2200);
            Log.Info("input box climbing out " + pet.Instance.AgentType + " (" + why + ")");
        }

        /// <summary>A message for her from the chat dialog: if she is peeking over a box, she comes out to listen.</summary>
        private void ClimbOutFor(PetWindow pet)
        {
            BoxVisit v;
            if (pet != null && _boxVisits.TryGetValue(pet.Key, out v) && v.Sitting) ClimbOut(pet, v, "chat message", Now);
        }
        /// <summary>She stays at least MinStay, leaves after IdleLeave without typing, and never longer than MaxStay.</summary>
        public const int BoxMinStayMs = 20000, BoxIdleLeaveMs = 20000, BoxMaxStayMs = 180000;
        private readonly Dictionary<string, BoxVisit> _boxVisits = new Dictionary<string, BoxVisit>();
        private readonly Dictionary<string, long> _boxNextMs = new Dictionary<string, long>();
        private readonly HashSet<string> _boxLocating = new HashSet<string>();
        public const int BoxCooldownMs = 120000;

        /// <summary>
        /// Called when an idle walk is about to start: maybe go and sit on the chat box of her own agent's window.
        /// The box is looked up in the background; the walk starts when (and if) it is found.
        /// </summary>
        private bool TryInputBox(PetWindow pet) { return TryInputBox(pet, false); }

        /// <param name="now_">From the pet menu or --input-box: ignores the chance, cooldown and on/off switch.</param>
        private bool TryInputBox(PetWindow pet, bool now_)
        {
            var key = pet.Key;
            // Asked for right now: a short greeting / chat script gives way.
            if (now_ && pet.Status == PetStatus.Running && pet.InScript && !_boxVisits.ContainsKey(key)) { EndVisitOf(pet, Now); pet.CancelVisit(Now); }
            if ((!_settings.InputBoxEnabled && !now_) || MotionReduced || pet.Instance.Simulated || pet.Instance.Pid <= 0 || !pet.CanWander)
            {
                if (now_) Log.Info("input box skipped " + pet.Instance.AgentType + ": not idle in wander mode, or motion reduced");
                return false;
            }
            long now = Now, next;
            if (_boxLocating.Contains(key) || (!now_ && _boxNextMs.TryGetValue(key, out next) && now < next)) return false;
            if (!now_ && _rng.NextDouble() >= _settings.InputBoxShare) return false;
            _boxNextMs[key] = now + BoxCooldownMs;
            var pids = new HashSet<int>(pet.MemberPids);
            if (pids.Count == 0) pids.Add(pet.Instance.Pid);
            try
            {
                var parents = ProcessTree.ParentMap();
                bool grew = true;
                while (grew)
                {
                    grew = false;
                    foreach (var kv in parents) if (pids.Contains(kv.Value) && pids.Add(kv.Key)) grew = true;
                }
            }
            catch (Exception) { }
            _boxLocating.Add(key);
            int minWidth = (int)(pet.CharPx * 0.6);
            AgentWindows.LocateAsync(pids, minWidth, a => { if (pet.IsHandleCreated && !pet.IsDisposed) pet.BeginInvoke(a); }, f =>
            {
                _boxLocating.Remove(key);
                string why = null;
                if (f.Box == null) why = "input box not found (" + f.Note + ")";
                else if (!_pets.ContainsKey(key) || !pet.CanWander || pet.IsBusy) why = "busy now";
                string by;
                if (why == null && AgentWindows.IsCovered(f.Box, f.Window, OwnPid, out by)) why = "input box covered by a window (" + by + ")";
                double[] spot = null;
                if (why == null)
                {
                    var area = Placement.FindArea(ToIntRect(pet.Bounds), WorkAreas());
                    spot = InputBoxes.Spot(f.Box, pet.CharPx, pet.BubbleH, pet.Width, pet.Height, area);
                    if (spot == null) why = "no room to sit on the input box";
                }
                if (why == null && !pet.StartVisit(spot[0], spot[1], Now)) why = "can't walk there";
                if (why != null) { Log.Info("input box skipped " + pet.Instance.AgentType + " pid=" + pet.Instance.Pid + ": " + why); return; }
                _boxVisits[key] = new BoxVisit { Window = f.Window, WindowRect = f.WindowRect, Box = f.Box, Pad = InputBoxes.Pad(f.Box), Element = f.Element };
                Log.Info("input box visit " + pet.Instance.AgentType + " pid=" + pet.Instance.Pid + " box=(" + f.Box.X + "," + f.Box.Y + " " + f.Box.Width + "x" + f.Box.Height + ")");
            });
            return true;
        }

        // ---------------- auto: you opened her window and kept it open ----------------
        private class WindowWatch { public readonly WindowOpenTrigger Trigger = new WindowOpenTrigger(); public HashSet<int> Pids; public long PidsAtMs = -100000, CheckedMs; }
        private readonly Dictionary<string, WindowWatch> _windowWatch = new Dictionary<string, WindowWatch>();

        private HashSet<int> AgentPids(PetWindow pet)
        {
            var pids = new HashSet<int>(pet.MemberPids);
            if (pids.Count == 0) pids.Add(pet.Instance.Pid);
            try
            {
                var parents = ProcessTree.ParentMap();
                bool grew = true;
                while (grew)
                {
                    grew = false;
                    foreach (var kv in parents) if (pids.Contains(kv.Value) && pids.Add(kv.Key)) grew = true;
                }
            }
            catch (Exception) { }
            return pids;
        }

        /// <summary>Once a second per pet: her agent's window opened and kept open 20 s → 60% she comes to peek.</summary>
        private void WatchAgentWindows(long now)
        {
            foreach (var pet in _pets.Values.ToList())
            {
                var key = pet.Key;
                if (pet.Instance.Simulated || pet.Instance.Pid <= 0) continue;
                WindowWatch w;
                if (!_windowWatch.TryGetValue(key, out w)) _windowWatch[key] = w = new WindowWatch();
                if (now - w.CheckedMs < 1000) continue;
                w.CheckedMs = now;
                w.Trigger.DelayMs = Math.Max(1, _settings.InputBoxAutoSeconds) * 1000;
                w.Trigger.Chance = _settings.InputBoxAutoChance;
                if (w.Pids == null || now - w.PidsAtMs > 30000) { w.Pids = AgentPids(pet); w.PidsAtMs = now; }
                IntRect wr;
                var h = AgentWindows.MainWindow(w.Pids, out wr);
                bool open = h != IntPtr.Zero, front = open && AgentWindows.IsForeground(h);
                bool free = _settings.InputBoxAutoEnabled && !MotionReduced && pet.CanWander && !pet.IsBusy
                            && !_boxVisits.ContainsKey(key) && !_boxLocating.Contains(key);
                bool wasPending = w.Trigger.Pending;
                if (w.Trigger.Update(now, open, front, free, () => _rng.NextDouble()))
                {
                    Log.Info("input box auto " + pet.Instance.AgentType + ": window open " + _settings.InputBoxAutoSeconds + " s");
                    TryInputBox(pet, true);
                }
                else if (!wasPending && w.Trigger.Pending) Log.Info("input box auto " + pet.Instance.AgentType + ": rolled yes, waiting until she is free");
            }
            foreach (var k in _windowWatch.Keys.Where(k => !_pets.ContainsKey(k)).ToList()) _windowWatch.Remove(k);
        }

        // ---------------- the Claude window's running marks (work in the cloud never reaches the hooks) ----------------
        private class WindowStatus { public readonly WindowActivity Activity = new WindowActivity(); public long NextMs, ScanStartMs; public bool Scanning; }
        private readonly Dictionary<string, WindowStatus> _windowStatus = new Dictionary<string, WindowStatus>();
        private const int WindowScanMs = 2000, WindowScanStuckMs = 15000;

        private void WatchClaudeWindow(long now)
        {
            foreach (var pet in _pets.Values.ToList())
            {
                if (pet.Instance.Simulated || pet.Instance.AgentType != "claude" || pet.Instance.Pid <= 0) continue;
                WindowStatus s;
                if (!_windowStatus.TryGetValue(pet.Key, out s)) _windowStatus[pet.Key] = s = new WindowStatus();
                if (now < s.NextMs) continue;
                s.NextMs = now + WindowScanMs;
                if (s.Scanning)
                {
                    if (now - s.ScanStartMs > WindowScanStuckMs) OnWindowMark(pet, s, false);   // the app hangs: don't keep an old state
                    continue;
                }
                WindowWatch w;
                IntRect wr;
                var h = _settings.ClaudeWindowStatus && _windowWatch.TryGetValue(pet.Key, out w) && w.Pids != null ? AgentWindows.MainWindow(w.Pids, out wr) : IntPtr.Zero;
                if (h == IntPtr.Zero) { OnWindowMark(pet, s, false); continue; }
                s.Scanning = true; s.ScanStartMs = now;
                var p = pet; var st = s;
                AgentWindows.ScanRunningAsync(h, mark =>
                {
                    if (_exiting || !_invoker.IsHandleCreated) return;
                    try { _invoker.BeginInvoke((Action)(() => { st.Scanning = false; OnWindowMark(p, st, mark == true); })); }
                    catch (InvalidOperationException) { }
                });
            }
            foreach (var k in _windowStatus.Keys.Where(k => !_pets.ContainsKey(k)).ToList()) _windowStatus.Remove(k);
        }

        private void OnWindowMark(PetWindow pet, WindowStatus s, bool mark)
        {
            PetWindow live;
            if (_exiting || !_pets.TryGetValue(pet.Key, out live) || live != pet) return;
            var kind = s.Activity.Update(Now, mark && _settings.ClaudeWindowStatus, pet.Board.BusyOrRecent(WindowActivity.Session, DateTime.UtcNow, WindowActivity.HookGrace));
            if (kind != null) ApplyEvent(pet, kind.Value, WindowActivity.Session, false, "window");
        }

        private void SitOnBox(PetWindow pet, BoxVisit v)
        {
            // Peeking pose: breathing, now and then looking around (upper body only shows above the box).
            var beats = new List<Beat>();
            for (int at = 0; at < BoxMaxStayMs + 5000; at += 4000)
                beats.Add(new Beat { AtMs = at, DurationMs = 4000, Anim = (at / 4000) % 3 == 1 ? "idle_look" : "idle_breathe" });
            beats[0].Bubble = pet.Lines.Pick(LineKind.InputBox, pet.Character.Id); beats[0].BubbleMs = 2600;
            if (pet.PlayScript(beats, Now))
            {
                v.Sitting = true; v.SatMs = Now; v.Send.Reset();
                pet.BeginPeek(v.Box.Y - v.Pad, Now);
                Log.Info("input box peek " + pet.Instance.AgentType);
            }
            else EndBoxVisit(pet, "can't sit");
        }

        private void EndBoxVisit(PetWindow pet, string why)
        {
            BoxVisit v;
            if (!_boxVisits.TryGetValue(pet.Key, out v)) return;
            _boxVisits.Remove(pet.Key);
            if (why != null) { pet.CancelVisit(Now); Log.Info("input box leave " + pet.Instance.AgentType + ": " + why); }
            else Log.Info("input box done " + pet.Instance.AgentType);
        }

        /// <summary>Every 0.5 s: leave when her window moves, resizes, minimises or gets covered, or she gets busy.</summary>
        private void ValidateBoxVisits(long now)
        {
            foreach (var kv in _boxVisits.ToList())
            {
                PetWindow pet;
                if (!_pets.TryGetValue(kv.Key, out pet)) { _boxVisits.Remove(kv.Key); continue; }
                var v = kv.Value;
                string why = null;
                if (pet.Status != PetStatus.Running) why = "status " + pet.Status;
                else if (pet.IsDragging) why = "dragged";
                else if (!v.Sitting && !pet.IsVisiting) why = "walk interrupted";
                else if (v.Sitting && !pet.InScript) { EndBoxVisit(pet, null); continue; }
                else if (v.Leaving)
                {
                    if (pet.PeekRiseDone) { pet.CancelVisit(now); EndBoxVisit(pet, null); }
                    continue;
                }
                else if (now - v.CheckedMs >= 1000)
                {
                    v.CheckedMs = now;
                    var wr = AgentWindows.WindowRect(v.Window);
                    string by;
                    if (wr == null) why = "window minimised or closed";
                    else if (!InputBoxes.SameRect(wr, v.WindowRect, 2)) why = "window moved";
                    else if (AgentWindows.IsCovered(v.Box, v.Window, OwnPid, out by)) why = "covered by " + by;
                }
                if (why == null && v.Sitting)
                {
                    // Typing into her agent? Foreground window + key activity only; what you type is never read.
                    var cur = System.Windows.Forms.Cursor.Position;
                    bool typing = v.Typing.Sample(now, AgentWindows.IsForeground(v.Window), AgentWindows.LastInputTick(), cur.X, cur.Y);
                    if (typing) v.LastTypingMs = now;
                    pet.SetPeekTyping(typing, now);
                    if (!v.Tracking && now - v.TrackedMs >= BoxTrackMs) TrackBox(pet, v, now);
                    long quietSince = Math.Max(v.SatMs, v.LastTypingMs);
                    if (now - v.SatMs >= BoxMaxStayMs || (now - v.SatMs >= BoxMinStayMs && now - quietSince >= BoxIdleLeaveMs))
                    {
                        v.Leaving = true;
                        pet.SetPeekTyping(false, now);
                        pet.EndPeek(now);
                        Log.Info("input box climbing out " + pet.Instance.AgentType + (v.LastTypingMs >= 0 ? " (saw typing)" : ""));
                    }
                }
                if (why != null)
                {
                    // A status change already ended her script; just forget the visit then (and never leave her cut in half).
                    if (pet.Status != PetStatus.Running) { _boxVisits.Remove(kv.Key); pet.ClearPeekNow(); Log.Info("input box leave " + pet.Instance.AgentType + ": " + why); }
                    else EndBoxVisit(pet, why);
                }
            }
        }

        /// <summary>How often the box she sits on is re-read (it grows when what you type wraps onto more lines).</summary>
        public const int BoxTrackMs = 400;

        private void TrackBox(PetWindow pet, BoxVisit v, long now)
        {
            v.Tracking = true; v.TrackedMs = now;
            int minWidth = (int)(pet.CharPx * 0.6);
            AgentWindows.TrackAsync(v.Window, v.WindowRect, v.Element, minWidth, a => { if (pet.IsHandleCreated && !pet.IsDisposed) pet.BeginInvoke(a); else v.Tracking = false; }, f =>
            {
                v.Tracking = false;
                BoxVisit cur;
                if (!_boxVisits.TryGetValue(pet.Key, out cur) || cur != v || !v.Sitting || v.Leaving || f.Box == null) return;
                if (f.Element != null) v.Element = f.Element;
                var area = Placement.FindArea(ToIntRect(pet.Bounds), WorkAreas());
                int edge; bool leave;
                var spot = InputBoxes.Follow(v.Box, f.Box, v.Pad, 2, pet.CharPx, pet.BubbleH, pet.Width, pet.Height, area, out edge, out leave);
                if (leave) { v.Box = f.Box; ClimbOut(pet, v, "input box grew too tall", Now); return; }
                if (spot == null) return;
                Log.Info("input box resized " + pet.Instance.AgentType + " box=(" + f.Box.X + "," + f.Box.Y + " " + f.Box.Width + "x" + f.Box.Height + ") edge=" + edge);
                v.Box = f.Box;
                pet.MovePeek(spot[0], spot[1], edge, Now);
            });
        }

        // ---------------- high five (interact_highfive) ----------------
        private class HighFiveWalk { public string TargetKey; public long UntilMs; public bool Menu; }
        private readonly Dictionary<string, HighFiveWalk> _highFives = new Dictionary<string, HighFiveWalk>();   // visitor key -> walk

        private bool CanHighFive(PetWindow p) { return _catalog.HasAnimation(p.Character.Id, HighFive.Anim); }

        /// <summary>
        /// The visitor walks over to stand beside the target (who waits, facing her), then they high-five.
        /// <paramref name="why"/> is for the log; "menu" ignores the on/off switch and interrupts what they do on their own.
        /// </summary>
        private bool TryHighFive(PetWindow visitor, PetWindow target, string why)
        {
            long now = Now;
            foreach (var k in _highFives.Where(kv => now > kv.Value.UntilMs).Select(kv => kv.Key).ToList()) _highFives.Remove(k);
            bool menu = why == "menu";
            if ((!menu && !_settings.InteractionsEnabled) || MotionReduced || visitor == target || !CanHighFive(visitor) || !CanHighFive(target)) return false;
            if (menu)
            {
                if (HighFive.MenuBlock(visitor.Status, visitor.Unavailable) != null || HighFive.MenuBlock(target.Status, target.Unavailable) != null) return false;
                int who = HighFive.WhoWalks(visitor.Status, target.Status);
                if (who == 0) return false;
                if (who == 2) { var t = visitor; visitor = target; target = t; }
                FreeForHighFive(visitor, now);
                FreeForHighFive(target, now);
            }
            else
            {
                if (_highFives.ContainsKey(visitor.Key) || _highFives.Values.Any(h => h.TargetKey == visitor.Key || h.TargetKey == target.Key)) return false;
                if (target.Status != PetStatus.Running || target.IsBusy || target.IsDragging) return false;
            }
            if (!(menu ? visitor.CanMove : visitor.CanWander)) return false;
            var area = Placement.FindArea(ToIntRect(target.Bounds), WorkAreas());
            var spot = HighFive.Spot(visitor.Left, visitor.Width, visitor.Height, target.Left, target.Top, target.Width, target.Height, target.CharPx, area);
            if (spot == null || !visitor.StartVisit(spot[0], spot[1], now, menu)) { Log.Info("high five skipped " + visitor.Instance.AgentType + " -> " + target.Instance.AgentType + ": no spot / can't walk"); return false; }
            double dist = Math.Sqrt((spot[0] - visitor.Left) * (spot[0] - visitor.Left) + (spot[1] - visitor.Top) * (spot[1] - visitor.Top));
            int waitMs = (int)Math.Min(20000, 2500 + dist / Math.Max(60.0, visitor.CharPx * 0.5) * 1000);
            _highFives[visitor.Key] = new HighFiveWalk { TargetKey = target.Key, UntilMs = now + waitMs + 3000, Menu = menu };
            int toVisitor = visitor.Left + visitor.Width / 2.0 < target.Left + target.Width / 2.0 ? -1 : 1;
            if (target.Status == PetStatus.Running)   // at work she stays put anyway and keeps working until the clap
                target.PlayScript(HighFive.WaitFor(toVisitor, waitMs, dist > target.CharPx ? "过来过来～" : null), now);
            Log.Info("high five walk " + visitor.Instance.AgentType + "#" + visitor.Instance.Pid + " -> " + target.Instance.AgentType + "#" + target.Instance.Pid + " (" + why + ")");
            return true;
        }

        /// <summary>You picked her in the menu: end her peek, visit, trip, walk, nap or an earlier high-five first.</summary>
        private void FreeForHighFive(PetWindow p, long now)
        {
            foreach (var kv in _highFives.Where(kv => kv.Key == p.Key || kv.Value.TargetKey == p.Key).ToList())
            {
                _highFives.Remove(kv.Key);
                PetWindow other;
                if (_pets.TryGetValue(kv.Key == p.Key ? kv.Value.TargetKey : kv.Key, out other)) other.CancelVisit(now);
            }
            if (_boxVisits.ContainsKey(p.Key)) EndBoxVisit(p, "high five");
            EndVisitOf(p, now);
            p.FreeUp(now);
        }

        /// <summary>Both play interact_highfive right where they stand: the one on the left as drawn, the right one mirrored.</summary>
        private void HighFiveNow(PetWindow a, PetWindow b, long now)
        {
            bool aLeft = a.Left + a.Width / 2.0 <= b.Left + b.Width / 2.0;
            var left = aLeft ? a : b; var right = aLeft ? b : a;
            List<Beat> lb, rb;
            HighFive.Scripts(HighFive.Calls[_rng.Next(HighFive.Calls.Length)], HighFive.Answers[_rng.Next(HighFive.Answers.Length)], out lb, out rb);
            left.PlayScript(lb, now);
            right.PlayScript(rb, now);
        }

        private bool ArriveHighFive(PetWindow visitor)
        {
            HighFiveWalk h;
            if (!_highFives.TryGetValue(visitor.Key, out h)) return false;
            _highFives.Remove(visitor.Key);
            PetWindow target;
            long now = Now;
            if (!_pets.TryGetValue(h.TargetKey, out target) || target.IsDragging
                || (h.Menu ? HighFive.MenuBlock(target.Status, target.Unavailable) != null : target.Status != PetStatus.Running)) { visitor.CancelVisit(now); return true; }
            double gap = Math.Abs((target.Left + target.Width / 2.0) - (visitor.Left + visitor.Width / 2.0));
            if (Math.Abs(gap - HighFive.Gap * target.CharPx) > target.CharPx * 0.35 || Math.Abs(target.Bottom - visitor.Bottom) > target.CharPx * 0.3)
            {
                // The partner wandered off meanwhile: just wave over.
                int to = target.Left > visitor.Left ? 1 : -1;
                visitor.PlayScript(new List<Beat> { HighFive.Wave(0, to, "诶，跑掉啦～") }, now);
                Log.Info("high five missed " + visitor.Instance.AgentType + " -> " + target.Instance.AgentType);
                return true;
            }
            HighFiveNow(visitor, target, now);
            Log.Info("high five " + visitor.Instance.AgentType + "#" + visitor.Instance.Pid + " & " + target.Instance.AgentType + "#" + target.Instance.Pid);
            return true;
        }

        private void OnVisitArrived(PetWindow visitor)
        {
            BoxVisit bv;
            if (_boxVisits.TryGetValue(visitor.Key, out bv)) { SitOnBox(visitor, bv); return; }
            if (ArriveHighFive(visitor)) return;
            VisitState v;
            if (!_visits.TryGetValue(visitor.Key, out v)) return;
            PetWindow target;
            if (!_pets.TryGetValue(v.Plan.TargetKey, out target) || target.Status != PetStatus.Working && target.Status != PetStatus.Thinking)
            { EndVisitOf(visitor, Now); return; }
            // Face the worker: encourage_work faces right, so mirror when the worker is on the left.
            bool mirror = target.Left + target.Width / 2.0 < visitor.Left + visitor.Width / 2.0;
            var line = EncouragePlanner.Lines[_rng.Next(EncouragePlanner.Lines.Length)];
            if (visitor.PlayScript(EncouragePlanner.Script(mirror, line), Now)) v.Cheering = true;
            else EndVisitOf(visitor, Now);
            Log.Info("encourage cheer " + visitor.Instance.AgentType + " -> " + target.Instance.AgentType + (mirror ? " (mirrored)" : ""));
        }

        private void EndVisitOf(PetWindow visitor, long now)
        {
            VisitState v;
            if (!_visits.TryGetValue(visitor.Key, out v)) return;
            _visits.Remove(visitor.Key);
            _encourage.End(v.Plan.TargetKey);
            if (visitor.IsVisiting || (v.Cheering && visitor.InScript)) visitor.CancelVisit(now);
        }

        /// <summary>Every 0.5 s: a visit ends when the worker stops working (done / error / waiting), either pet is dragged or gone, or the visitor got a task.</summary>
        private void ValidateVisits(long now)
        {
            foreach (var kv in _visits.ToList())
            {
                PetWindow visitor, target;
                _pets.TryGetValue(kv.Key, out visitor);
                _pets.TryGetValue(kv.Value.Plan.TargetKey, out target);
                string why = null;
                if (visitor == null) why = "visitor gone";
                else if (target == null) why = "worker gone";
                else if (target.Status != PetStatus.Working && target.Status != PetStatus.Thinking) why = "worker is " + target.Status;
                else if (visitor.Status != PetStatus.Running) why = "visitor is " + visitor.Status;
                else if (visitor.IsDragging || target.IsDragging) why = "dragged";
                else if (!kv.Value.Cheering && !visitor.IsVisiting) why = "walk interrupted";
                else if (kv.Value.Cheering && !visitor.InScript) why = null;   // finished normally
                else continue;
                if (visitor != null)
                {
                    if (why != null) { visitor.CancelVisit(now); Log.Info("encourage cancel " + visitor.Instance.AgentType + ": " + why); }
                    else Log.Info("encourage end " + visitor.Instance.AgentType);
                }
                _visits.Remove(kv.Key);
                _encourage.End(kv.Value.Plan.TargetKey);
            }
        }

        // ---------------- move mode ----------------
        /// <summary>Follow mode: a spot beside the cursor, one slot per following pet.</summary>
        private Dictionary<string, int> _followSlots;

        private FollowGoal FollowGoalFor(PetWindow pet)
        {
            if (_settings.ModeFor(pet.Instance.AgentType) != MoveModes.Follow) return null;
            var cur = Cursor.Position;
            var area = Placement.FindArea(new IntRect(cur.X, cur.Y, 1, 1), WorkAreas()) ?? ToIntRect(Screen.FromPoint(cur).WorkingArea);
            // Only pets that follow share the spots. Spots go by the pets' left-to-right order so paths never
            // cross, and are kept while any of them is walking (re-sorting mid-walk would swap goals).
            var followers = _pets.Values.Where(p => p.Visible && _settings.ModeFor(p.Instance.AgentType) == MoveModes.Follow).ToList();
            var xs = followers.Select(p => new KeyValuePair<string, double>(p.Key, p.Body.X + p.Body.Width / 2.0)).ToList();
            bool anyWalking = followers.Any(p => p.IsFollowing);
            if (_followSlots == null || !anyWalking || followers.Any(p => !_followSlots.ContainsKey(p.Key)) || _followSlots.Count != followers.Count)
                _followSlots = FollowPlanner.AssignSlots(xs);
            int slot;
            if (!_followSlots.TryGetValue(pet.Key, out slot)) slot = 0;
            var t = FollowPlanner.Target(cur.X, cur.Y, slot, pet.CharPx, pet.BubbleH, pet.Width, pet.Height, area);
            return new FollowGoal { X = t[0], Y = t[1], Area = area };
        }

        /// <summary>Tray: one mode for every character (clears the per-character choices).</summary>
        private void SetMoveModeAll(string mode)
        {
            if (!MoveModes.IsValid(mode)) return;
            _settings.MoveMode = mode;
            _settings.MoveModeByAgent.Clear();
            _settings.WalkEnabled = mode != MoveModes.Stay;
            SaveSettings();
            Log.Info("move mode (all) -> " + mode);
            foreach (var p in _pets.Values) p.StopMoving(Now);
        }

        /// <summary>Pet menu: this character only. null = back to the common setting.</summary>
        private void SetMoveModeFor(PetWindow pet, string mode)
        {
            var key = pet.Instance.AgentType;
            if (mode == null) _settings.MoveModeByAgent.Remove(key);
            else if (MoveModes.IsValid(mode)) _settings.MoveModeByAgent[key] = mode;
            else return;
            SaveSettings();
            Log.Info("move mode " + key + " -> " + (mode ?? "common (" + _settings.MoveMode + ")"));
            foreach (var p in _pets.Values.Where(p => p.Instance.AgentType == key)) p.StopMoving(Now);
        }

        private ToolStripMenuItem BuildMoveModeMenu()
        {
            bool mixed = _settings.MoveModeByAgent.Any(kv => kv.Value != _settings.MoveMode);
            var m = new ToolStripMenuItem("行动模式（全部角色）：" + (mixed ? "各自设置" : MoveModes.Label(_settings.MoveMode)));
            foreach (var mode in MoveModes.All)
            {
                var md = mode;
                var item = new ToolStripMenuItem(MoveModes.Label(md), null, (s, e) => SetMoveModeAll(md));
                item.Checked = !mixed && _settings.MoveMode == md;
                m.DropDownItems.Add(item);
            }
            m.DropDownItems.Add(new ToolStripSeparator());
            m.DropDownItems.Add(new ToolStripMenuItem("在这里选会覆盖每个角色单独的设置；单独设置请右键角色") { Enabled = false });
            m.DropDownItems.Add(new ToolStripMenuItem("跟随鼠标时，工作中/等待确认的角色会留在原地显示状态") { Enabled = false });
            return m;
        }

        private ToolStripMenuItem BuildPetMoveModeMenu(PetWindow pet)
        {
            var cur = _settings.ModeFor(pet.Instance.AgentType);
            bool own = _settings.MoveModeByAgent.ContainsKey(pet.Instance.AgentType);
            var m = new ToolStripMenuItem("行动模式：" + MoveModes.Label(cur));
            foreach (var mode in MoveModes.All)
            {
                var md = mode;
                var item = new ToolStripMenuItem(MoveModes.Label(md), null, (s, e) => SetMoveModeFor(pet, md));
                item.Checked = own && cur == md;
                m.DropDownItems.Add(item);
            }
            m.DropDownItems.Add(new ToolStripSeparator());
            var common = new ToolStripMenuItem("跟全部角色一样（" + MoveModes.Label(_settings.MoveMode) + "）", null, (s, e) => SetMoveModeFor(pet, null));
            common.Checked = !own;
            m.DropDownItems.Add(common);
            return m;
        }
        // ---------------- desktop icon visits (stage 4) ----------------
        private readonly HashSet<string> _doneHandled = new HashSet<string>();
        private long _lastTripCheck;
        private static readonly int OwnPid = Process.GetCurrentProcess().Id;
        private DateTime _lastTripSkipLog = DateTime.MinValue;

        private void TripSkip(PetWindow pet, string why)
        {
            if (DateTime.UtcNow - _lastTripSkipLog < TimeSpan.FromSeconds(30)) return;
            _lastTripSkipLog = DateTime.UtcNow;
            Log.Info("icon visit skipped " + pet.Instance.AgentType + " pid=" + pet.Instance.Pid + ": " + why);
        }

        /// <summary>
        /// Reads the desktop (Shell, read-only), resolves this agent's target shortcut, checks it is shown and not
        /// covered by another window, computes the spot from the pose's iconAnchor and starts the walk.
        /// </summary>
        private bool TryIconTrip(PetWindow pet, string why)
        {
            if (!_settings.IconInteractionsEnabled || MotionReduced || _settings.PauseAll || !pet.CanTrip) return false;
            // Phase 3, 自由活动: some autonomous visits become a push or an open of an item from your whitelist.
            if (why != "menu" && why != "model" && Ops.FreeRoam && _rng.NextDouble() < Ops.PushShare && TryFreeRoam(pet, why)) return true;
            var snap = DesktopIcons.Read();
            if (snap.Error != null) { TripSkip(pet, "desktop not readable (" + snap.Error + ")"); return false; }
            if (!snap.IconsVisible) { TripSkip(pet, "desktop icons hidden"); return false; }
            string configured;
            _settings.IconTargets.TryGetValue(pet.Instance.AgentType, out configured);
            var icon = IconTargets.Resolve(pet.Instance.AgentType, configured, snap.Icons);
            if (icon == null) { TripSkip(pet, configured == null ? "no matching shortcut on the desktop (choose one in the pet menu)" : "chosen shortcut not on the desktop"); return false; }

            var poseName = _rng.NextDouble() < 0.5 ? "icon_inspect" : "icon_lean";
            AnimationInfo pose;
            try { pose = _catalog.GetAnimation(pet.Character.Id, poseName); } catch (Exception) { return false; }
            if (pose == null || pose.IconAnchor == null || pose.IconAnchor.Rect == null) return false;

            var iconArea = Placement.FindArea(icon.IconRect, WorkAreas());
            var petArea = Placement.FindArea(ToIntRect(pet.Bounds), WorkAreas());
            if (iconArea == null || petArea == null || iconArea.X != petArea.X || iconArea.Y != petArea.Y)
            { TripSkip(pet, "shortcut is on another monitor"); return false; }
            var spot = IconPlacement.Compute(icon.IconRect, pose.IconAnchor.Rect, pose.Width, pet.CharPx, pet.BubbleH, iconArea,
                                             _settings.IconOffsetX, _settings.IconOffsetY);
            if (spot == null) { TripSkip(pet, "no room next to the shortcut"); return false; }
            string by;
            if (DesktopIcons.IsCovered(icon.IconRect, snap.ListView, OwnPid, out by)) { TripSkip(pet, "shortcut covered by a window (" + by + ")"); return false; }
            if (!pet.StartIconTrip(icon.ParsingName, icon.IconRect, spot, pose, iconArea, Now)) return false;
            _tripExplorer[pet.Key] = new KeyValuePair<IntPtr, int>(snap.ListView, snap.ExplorerPid);
            Log.Info("icon visit start " + pet.Instance.AgentType + " pid=" + pet.Instance.Pid + " (" + why + ") pose=" + poseName + (spot.Mirror ? " mirrored" : "")
                + " icon=" + icon.IconRect + " spot=" + (int)spot.X + "," + (int)spot.Y);
            return true;
        }

        private readonly Dictionary<string, KeyValuePair<IntPtr, int>> _tripExplorer = new Dictionary<string, KeyValuePair<IntPtr, int>>();

        /// <summary>
        /// Once a second during a visit: the icon must still be shown, in the same place, uncovered, and Explorer must
        /// be the same instance; otherwise the visit is cancelled (never compensated by reading the screen).
        /// </summary>
        private void ValidateIconTrips(long now)
        {
            var trips = _pets.Values.Where(p => p.OnIconTrip).ToList();
            if (trips.Count == 0) return;
            var snap = DesktopIcons.Read();
            foreach (var pet in trips)
            {
                string reason = null;
                KeyValuePair<IntPtr, int> ex;
                _tripExplorer.TryGetValue(pet.Key, out ex);
                DesktopIcon icon = null;
                if (snap.Error != null) reason = "desktop not readable";
                else if (snap.ExplorerPid != ex.Value || snap.ListView != ex.Key || !DesktopIcons.IsWindowAlive(snap.ListView)) reason = "Explorer restarted";
                else if (!snap.IconsVisible) reason = "icons hidden";
                else if ((icon = snap.Icons.FirstOrDefault(i => string.Equals(i.ParsingName, pet.IconTripTarget, StringComparison.OrdinalIgnoreCase))) == null) reason = "shortcut gone";
                else if (!pet.IconMovingNow && !IconTargets.SamePlace(icon.IconRect, pet.IconTripIcon)) reason = "shortcut moved";
                else
                {
                    string by;
                    if (DesktopIcons.IsCovered(icon.IconRect, snap.ListView, OwnPid, out by)) reason = "covered by a window (" + by + ")";
                }
                if (reason == null) continue;
                Log.Info("icon visit cancel " + pet.Instance.AgentType + " pid=" + pet.Instance.Pid + ": " + reason);
                pet.CancelTrip(now, pet.Lines.Pick(LineKind.IconGone, pet.Character.Id));
            }
        }

        private ToolStripMenuItem BuildIconMenu(PetWindow pet)
        {
            var m = new ToolStripMenuItem("桌面图标互动");
            var go = new ToolStripMenuItem("现在去看看图标", null, (s, e) =>
            {
                if (!TryIconTrip(pet, "menu")) pet.Say("现在去不了…（详见 pet.log）", Now, 2600);
            });
            go.Enabled = _settings.IconInteractionsEnabled && pet.CanTrip;
            m.DropDownItems.Add(go);
            m.DropDownItems.Add(new ToolStripSeparator());

            var snap = DesktopIcons.Read();
            string configured;
            _settings.IconTargets.TryGetValue(pet.Instance.AgentType, out configured);
            var auto = IconTargets.Resolve(pet.Instance.AgentType, null, snap.Icons);
            var autoItem = new ToolStripMenuItem("目标：自动（" + (auto != null ? auto.Name : "桌面上没有对应的快捷方式") + "）", null, (s, e) =>
            {
                _settings.IconTargets.Remove(pet.Instance.AgentType);
                SaveSettings();
            });
            autoItem.Checked = string.IsNullOrEmpty(configured);
            m.DropDownItems.Add(autoItem);

            var pick = new ToolStripMenuItem("选择其他图标");
            if (snap.Error != null) pick.DropDownItems.Add(new ToolStripMenuItem("（读取桌面失败）") { Enabled = false });
            // Shortcuts first, then everything else; only names are shown, nothing is opened.
            foreach (var icon in snap.Icons.OrderBy(i => (i.ParsingName ?? "").EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(i => i.Name).Take(60))
            {
                var path = icon.ParsingName;
                if (string.IsNullOrEmpty(path)) continue;
                var label = icon.Name.Length > 40 ? icon.Name.Substring(0, 40) + "…" : icon.Name;
                var item = new ToolStripMenuItem(label, null, (s, e) =>
                {
                    _settings.IconTargets[pet.Instance.AgentType] = path;
                    SaveSettings();
                });
                item.Checked = string.Equals(configured, path, StringComparison.OrdinalIgnoreCase);
                pick.DropDownItems.Add(item);
            }
            m.DropDownItems.Add(pick);
            AddDesktopOpsItems(m, pet);
            return m;
        }

        // ---------------- collisions ----------------
        private long _lastSeparation;
        private readonly Dictionary<string, long> _lastBump = new Dictionary<string, long>();

        /// <summary>A walker stopped in front of another pet: both react (rate-limited per pair to once per 12 s).</summary>
        private void OnBumped(PetWindow walker, PetWindow other)
        {
            long now = Now;
            var pair = InteractionCoordinator.PairKey(walker.Key, other.Key);
            long last;
            if (_lastBump.TryGetValue(pair, out last) && now - last < 12000) return;
            _lastBump[pair] = now;
            var wl = walker.Lines.Pick(LineKind.Bump, walker.Character.Id);
            var ol = other.Lines.Pick(LineKind.Bump, other.Character.Id);
            if (_settings.InteractionsEnabled && !MotionReduced && !other.IsBusy && other.Status == PetStatus.Running && walker.Status == PetStatus.Running
                && CanHighFive(walker) && CanHighFive(other) && _rng.NextDouble() < _settings.HighFiveShare * 0.8)
            {
                HighFiveNow(walker, other, now);
                Log.Info("bump high five " + walker.Instance.AgentType + "#" + walker.Instance.Pid + " & " + other.Instance.AgentType + "#" + other.Instance.Pid);
                return;
            }
            if (_settings.InteractionsEnabled && !MotionReduced)
            {
                var plan = InteractionCoordinator.BuildBump(walker.Key, walker.Left + walker.Width / 2.0,
                                                            other.Key, other.Left + other.Width / 2.0, wl, ol);
                walker.PlayScript(plan.BeatsA, now);
                // The other one only turns around if it's free; a working / waiting pet keeps its own state.
                if (!other.IsBusy && other.Status == PetStatus.Running) other.PlayScript(plan.BeatsB, now);
            }
            else walker.Say(wl, now);
            Log.Info("bump " + walker.Instance.AgentType + "#" + walker.Instance.Pid + " -> " + other.Instance.AgentType + "#" + other.Instance.Pid);
        }

        /// <summary>
        /// Pets standing inside each other (after a drag, a start-up, a size change) make room: a movable idle one
        /// walks sideways until the bodies no longer overlap.
        /// </summary>
        private void SeparateOverlaps(long now)
        {
            var pets = _pets.Values.Where(p => p.Visible && !p.IsClosing && !p.IsDragging).ToList();
            var moving = new HashSet<PetWindow>(pets.Where(p => p.IsWalking));
            for (int i = 0; i < pets.Count; i++)
                for (int j = i + 1; j < pets.Count; j++)
                {
                    var a = pets[i]; var b = pets[j];
                    if (moving.Contains(a) || moving.Contains(b)) continue;
                    if (!Collision.Overlaps(a.Body, b.Body)) continue;
                    // The one further from the other's centre moves; fall back to whichever can move.
                    PetWindow mover = a.CanMove ? a : (b.CanMove ? b : null);
                    if (a.CanMove && b.CanMove && Math.Abs(b.Left - a.Left) > 0) mover = b.Left > a.Left ? b : a;
                    if (mover == null) continue;
                    var still = mover == a ? b : a;
                    var area = Placement.FindArea(ToIntRect(mover.Bounds), WorkAreas()) ?? ToIntRect(Screen.PrimaryScreen.WorkingArea);
                    double tx = Collision.SeparateX(mover.Left, mover.Top, mover.CharPx, mover.BubbleH, still.Body, area, mover.Width);
                    if (mover.WalkTo(tx, mover.Top, now))
                    {
                        moving.Add(mover);
                        if (_rng.NextDouble() < 0.6) mover.Say(mover.Lines.Pick(LineKind.Squeeze, mover.Character.Id), now, 2000);
                    }
                }
        }

        private static readonly int[] Sizes = { 128, 160, 192, 224, 256, 320, 384, 448, 512 };

        /// <summary>Next preset size up (dir &gt; 0) or down from the current one.</summary>
        private static int NextSize(int current, int dir)
        {
            if (dir > 0) { foreach (var s in Sizes) if (s > current) return s; return Sizes[Sizes.Length - 1]; }
            for (int i = Sizes.Length - 1; i >= 0; i--) if (Sizes[i] < current) return Sizes[i];
            return Sizes[0];
        }

        private ToolStripMenuItem BuildAutonomyMenu()
        {
            var m = new ToolStripMenuItem("自主动作与互动");
            var icons = new ToolStripMenuItem("桌面图标互动（走近、观察、倚靠）", null, (s, e) => { _settings.IconInteractionsEnabled = !_settings.IconInteractionsEnabled; SaveSettings(); });
            icons.Checked = _settings.IconInteractionsEnabled;
            m.DropDownItems.Add(icons);
            if (CatalogHas("celebrate_self"))
            {
                var cel = new ToolStripMenuItem("有人完成任务时大家一起庆祝", null, (s, e) => { _settings.CelebrationsEnabled = !_settings.CelebrationsEnabled; SaveSettings(); });
                cel.Checked = _settings.CelebrationsEnabled;
                m.DropDownItems.Add(cel);
            }
            var box = new ToolStripMenuItem("空闲时去自己的 Agent 窗口趴在输入框上", null, (s, e) => { _settings.InputBoxEnabled = !_settings.InputBoxEnabled; SaveSettings(); });
            box.Checked = _settings.InputBoxEnabled;
            m.DropDownItems.Add(box);
            var auto = new ToolStripMenuItem("打开 Agent 窗口 " + _settings.InputBoxAutoSeconds + " 秒后，" + (int)Math.Round(_settings.InputBoxAutoChance * 100) + "% 过来趴着", null, (s, e) => { _settings.InputBoxAutoEnabled = !_settings.InputBoxAutoEnabled; SaveSettings(); });
            auto.Checked = _settings.InputBoxAutoEnabled;
            m.DropDownItems.Add(auto);
            var cw = new ToolStripMenuItem("看 Claude 窗口的“运行中”标志（云端任务也能显示）", null, (s, e) => { _settings.ClaudeWindowStatus = !_settings.ClaudeWindowStatus; SaveSettings(); });
            cw.Checked = _settings.ClaudeWindowStatus;
            m.DropDownItems.Add(cw);
            var dz = new ToolStripMenuItem("摇晕反馈（拎着左右晃会晕）", null, (s, e) => { _settings.ShakeDizzyEnabled = !_settings.ShakeDizzyEnabled; SaveSettings(); });
            dz.Checked = _settings.ShakeDizzyEnabled;
            m.DropDownItems.Add(dz);
            var dzg = new ToolStripMenuItem("摇晕反馈：轻一点", null, (s, e) => { _settings.ShakeDizzyGentle = !_settings.ShakeDizzyGentle; SaveSettings(); });
            dzg.Checked = _settings.ShakeDizzyGentle; dzg.Enabled = _settings.ShakeDizzyEnabled;
            m.DropDownItems.Add(dzg);
            if (CatalogHas("encourage_work"))
            {
                var enc = new ToolStripMenuItem("空闲时走过去给工作中的同伴加油", null, (s, e) => { _settings.EncourageEnabled = !_settings.EncourageEnabled; SaveSettings(); });
                enc.Checked = _settings.EncourageEnabled;
                m.DropDownItems.Add(enc);
            }
            if (CatalogHas(IdleScheduler.Sleep))
            {
                var sl = new ToolStripMenuItem("待机时偶尔睡觉", null, (s, e) => ToggleSleep());
                sl.Checked = _settings.SleepEnabled;
                m.DropDownItems.Add(sl);
            }
            var chat = new ToolStripMenuItem("待机时说说话", null, (s, e) => { _settings.IdleChatEnabled = !_settings.IdleChatEnabled; SaveSettings(); });
            chat.Checked = _settings.IdleChatEnabled;
            m.DropDownItems.Add(chat);
            var speed = new ToolStripMenuItem("散步速度");
            foreach (var v in new[] { 1.0, 1.5, 2.0, 3.0 })
            {
                var val = v;
                var item = new ToolStripMenuItem(v == 1.0 ? "慢（企划初始速度）" : v == 1.5 ? "中（默认）" : v == 2.0 ? "快" : "很快", null, (s, e) => { _settings.WalkSpeedScale = val; SaveSettings(); });
                item.Checked = Math.Abs(_settings.WalkSpeedScale - val) < 0.01;
                speed.DropDownItems.Add(item);
            }
            m.DropDownItems.Add(speed);

            var pairs = new ToolStripMenuItem("角色间互动", null, (s, e) => { _settings.InteractionsEnabled = !_settings.InteractionsEnabled; SaveSettings(); });
            pairs.Checked = _settings.InteractionsEnabled;
            m.DropDownItems.Add(pairs);

            var prob = new ToolStripMenuItem("互动概率");
            foreach (var v in new[] { 0.1, 0.2, 0.35, 0.5 })
            {
                var val = v;
                var item = new ToolStripMenuItem((int)Math.Round(val * 100) + "%", null, (s, e) => { _settings.InteractionProbability = val; SaveSettings(); });
                item.Checked = Math.Abs(_settings.InteractionProbability - val) < 0.001;
                prob.DropDownItems.Add(item);
            }
            m.DropDownItems.Add(prob);
            var cd = new ToolStripMenuItem("同一对冷却");
            foreach (var v in new[] { 30, 60, 120, 300 })
            {
                var val = v;
                var item = new ToolStripMenuItem(val + " 秒", null, (s, e) => { _settings.PairCooldownSeconds = val; SaveSettings(); });
                item.Checked = _settings.PairCooldownSeconds == val;
                cd.DropDownItems.Add(item);
            }
            m.DropDownItems.Add(cd);
            m.DropDownItems.Add(new ToolStripSeparator());
            var reduce = new ToolStripMenuItem("减少动态（不散步、不互动）", null, (s, e) => { _settings.ReduceMotion = !_settings.ReduceMotion; SaveSettings(); });
            reduce.Checked = _settings.ReduceMotion;
            m.DropDownItems.Add(reduce);
            var follow = new ToolStripMenuItem("跟随 Windows“动画效果”设置", null, (s, e) => { _settings.FollowSystemReduceMotion = !_settings.FollowSystemReduceMotion; _lastMotionCheck = -100000; SaveSettings(); });
            follow.Checked = _settings.FollowSystemReduceMotion;
            m.DropDownItems.Add(follow);
            if (!_settings.ReduceMotion && MotionReduced)
                m.DropDownItems.Add(new ToolStripMenuItem("（Windows 已关闭动画效果，当前不散步、不互动）") { Enabled = false });
            return m;
        }

        // ---------------- simulation ----------------
        private void SummonSimulated(string agentType)
        {
            var inst = new AgentInstance { AgentType = agentType, RuleId = "simulated", Pid = _nextSimId++, StartTime = DateTime.Now, Simulated = true };
            _simulated.Add(inst);
            Log.Info("simulated appear " + agentType + " id=" + inst.Pid);
            ApplyChanges(_hub.InstanceAppeared(inst), AgentName(agentType) + " 已启动");
        }

        private void DismissSimulated(AgentInstance inst)
        {
            _simulated.Remove(inst);
            Log.Info("simulated exit " + inst.AgentType + " id=" + inst.Pid);
            ApplyChanges(_hub.InstanceExited(inst), null);
        }

        // ---------------- visibility ----------------
        private void SetAllHidden(bool hidden)
        {
            _settings.HiddenAll = hidden;
            foreach (var pet in _pets.Values)
            {
                if (hidden) pet.Hide();
                else { pet.Show(); pet.ForceRedraw(); }
            }
            SaveSettings();
        }

        // ---------------- menus ----------------
        private void RebuildTrayMenu()
        {
            var m = _tray.ContextMenuStrip;
            m.Items.Clear();
            var real = _pets.Values.Count(p => !p.Instance.Simulated);
            var sim = _pets.Values.Count(p => p.Instance.Simulated);
            m.Items.Add(new ToolStripMenuItem(string.Format("运行中角色：真实 {0} · 模拟 {1}", real, sim)) { Enabled = false });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(new ToolStripMenuItem("打开对话框" + (_chatHotkey == null ? "" : "（" + _chatHotkey + "）"), null, (s, e) => OpenChat()) { Font = new Font(m.Font, FontStyle.Bold) });
            var nudge = new ToolStripMenuItem("好久没任务时让角色来问我" + (_settings.ChatNudgeMinutes > 0 ? "（" + _settings.ChatNudgeMinutes + " 分钟）" : "")) { Checked = _settings.ChatNudgeMinutes > 0 };
            foreach (var min in new[] { 30, 60, 120, 240 })
            {
                int mm = min;
                nudge.DropDownItems.Add(new ToolStripMenuItem(mm < 60 ? mm + " 分钟没任务" : (mm / 60) + " 小时没任务", null, (s, e) => { _settings.ChatNudgeMinutes = mm; SaveSettings(); }) { Checked = _settings.ChatNudgeMinutes == mm });
            }
            nudge.DropDownItems.Add(new ToolStripMenuItem("不要来问", null, (s, e) => { _settings.ChatNudgeMinutes = 0; SaveSettings(); }) { Checked = _settings.ChatNudgeMinutes <= 0 });
            m.Items.Add(nudge);
            m.Items.Add(BuildUsageTrayMenu());
            m.Items.Add(_settings.HiddenAll ? "显示全部角色" : "隐藏全部角色", null, (s, e) => SetAllHidden(!_settings.HiddenAll));
            m.Items.Add(BuildPauseItem());

            var simMenu = new ToolStripMenuItem("模拟召唤（仅测试，与真实进程区分）");
            foreach (var t in AgentOrder)
            {
                var type = t;
                simMenu.DropDownItems.Add("召唤 " + AgentName(type), null, (s, e) => SummonSimulated(type));
            }
            simMenu.DropDownItems.Add(new ToolStripSeparator());
            foreach (var inst in _simulated.ToList())
            {
                var i = inst;
                simMenu.DropDownItems.Add("收起 " + AgentName(i.AgentType) + " #" + i.Pid, null, (s, e) => DismissSimulated(i));
            }
            var clearSim = new ToolStripMenuItem("收起全部模拟角色", null, (s, e) => { foreach (var i in _simulated.ToList()) DismissSimulated(i); });
            clearSim.Enabled = _simulated.Count > 0;
            simMenu.DropDownItems.Add(clearSim);
            m.Items.Add(simMenu);

            m.Items.Add(BuildIdleMenu());
            m.Items.Add(BuildMoveModeMenu());
            m.Items.Add(BuildAssetMenu());
            m.Items.Add(BuildAutonomyMenu());
            m.Items.Add(BuildAutoTalkMenu());
            m.Items.Add(BuildDesktopOpsMenu());
            m.Items.Add(BuildSettingsMenu());

            var sizeMenu = new ToolStripMenuItem("角色大小");
            sizeMenu.DropDownItems.Add(new ToolStripMenuItem("（也可以把鼠标放在角色上滚动滚轮）") { Enabled = false });
            foreach (var sz in Sizes)
            {
                var size = sz;
                var item = new ToolStripMenuItem(size + " px" + (size == 256 ? "（默认）" : ""), null, (s, e) => SetDisplaySize(size));
                item.Checked = _settings.DisplaySize == size;
                sizeMenu.DropDownItems.Add(item);
            }
            m.Items.Add(sizeMenu);

            var lockItem = new ToolStripMenuItem("锁定位置", null, (s, e) => { _settings.LockPosition = !_settings.LockPosition; SaveSettings(); });
            lockItem.Checked = _settings.LockPosition;
            m.Items.Add(lockItem);

            var startup = new ToolStripMenuItem("开机启动", null, (s, e) => ToggleStartup());
            startup.Checked = IsStartupEnabled();
            m.Items.Add(startup);

            m.Items.Add("立即重新扫描 Agent", null, (s, e) => ThreadPool.QueueUserWorkItem(_ => { _scanner.ForceRefreshEvery = TimeSpan.Zero; ScanInBackground(); _scanner.ForceRefreshEvery = TimeSpan.FromSeconds(30); }));
            m.Items.Add("打开设置文件夹", null, (s, e) => Process.Start("explorer.exe", "\"" + Path.GetDirectoryName(_settingsPath) + "\""));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("退出", null, (s, e) => { if (_chat == null || _chat.IsDisposed || _chat.ConfirmExitWhileBusy()) ExitApp(); });
        }

        private ToolStripMenuItem BuildIdleMenu()
        {
            var idleMenu = new ToolStripMenuItem("待机动作");
            var auto = new ToolStripMenuItem("全部角色：自动轮换（含各自的专属待机）", null, (s, e) => SetIdleMode("auto"));
            auto.Checked = _settings.IdleMode == "auto";
            idleMenu.DropDownItems.Add(auto);
            foreach (var st in _catalog.IdleVariants)
            {
                var state = st;
                var item = new ToolStripMenuItem("全部角色固定：" + IdleLabel(state), null, (s, e) => SetIdleMode(state));
                item.Checked = _settings.IdleMode == state;
                idleMenu.DropDownItems.Add(item);
            }
            return idleMenu;
        }

        /// <summary>Pet menu: this character's own idle pool, named as in the asset manifest.</summary>
        private ToolStripMenuItem BuildPetIdleMenu(PetWindow pet)
        {
            var type = pet.Instance.AgentType;
            var cur = _settings.IdleModeFor(type);
            var m = new ToolStripMenuItem("待机动作");
            var auto = new ToolStripMenuItem("自动轮换", null, (s, e) => SetIdleModeFor(type, "auto"));
            auto.Checked = cur == "auto";
            m.DropDownItems.Add(auto);
            foreach (var st in pet.Character.IdleVariants)
            {
                var state = st;
                var item = new ToolStripMenuItem("固定：" + pet.Character.DisplayName(state), null, (s, e) => SetIdleModeFor(type, state));
                item.Checked = cur == state;
                m.DropDownItems.Add(item);
            }
            if (pet.Character.IdleVariants.Contains(IdleScheduler.Sleep))
            {
                m.DropDownItems.Add(new ToolStripSeparator());
                var sleep = new ToolStripMenuItem("自动轮换时偶尔睡觉（所有角色）", null, (s, e) => ToggleSleep());
                sleep.Checked = _settings.SleepEnabled;
                m.DropDownItems.Add(sleep);
            }
            return m;
        }

        private void SetIdleModeFor(string agentType, string mode)
        {
            if (mode == "auto") _settings.IdleModeByAgent.Remove(agentType);
            else _settings.IdleModeByAgent[agentType] = mode;
            SaveSettings();
            foreach (var p in _pets.Values.Where(p => p.Instance.AgentType == agentType)) p.ResetIdle(Now);
        }

        private void ToggleSleep()
        {
            _settings.SleepEnabled = !_settings.SleepEnabled;
            SaveSettings();
            foreach (var p in _pets.Values) { p.RebuildIdlePool(); if (p.IsSleeping) p.ResetIdle(Now); }
        }

        private ToolStripMenuItem BuildAssetMenu()
        {
            var m = new ToolStripMenuItem("素材版本：v" + (_catalog.Version > 0 ? _catalog.Version : AssetCatalog.VersionOfFolder(_catalog.Root)));
            foreach (var root in AssetCatalog.FindAssetRoots(AppDomain.CurrentDomain.BaseDirectory))
            {
                var r = root;
                var item = new ToolStripMenuItem(Path.GetFileName(r), null, (s, e) => SwitchAssets(r));
                item.Checked = string.Equals(Path.GetFullPath(r), Path.GetFullPath(_catalog.Root), StringComparison.OrdinalIgnoreCase);
                m.DropDownItems.Add(item);
            }
            m.DropDownItems.Add(new ToolStripSeparator());
            m.DropDownItems.Add(new ToolStripMenuItem("切换后桌宠会自动重启一次") { Enabled = false });
            return m;
        }

        /// <summary>Set by the asset switch: Program starts a fresh instance after this one has fully exited.</summary>
        public bool RestartRequested { get; private set; }

        private void SwitchAssets(string root)
        {
            if (string.Equals(Path.GetFullPath(root), Path.GetFullPath(_catalog.Root), StringComparison.OrdinalIgnoreCase)) return;
            _settings.AssetRoot = root;
            SaveSettings();
            Log.Info("asset root -> " + root + " (restarting)");
            RestartRequested = true;
            ExitApp();
        }

        private static string IdleLabel(string state)
        {
            switch (state)
            {
                case "idle_breathe": return "呼吸放松";
                case "idle_look": return "左右张望";
                case "idle_bounce": return "开心轻弹";
                default: return state;
            }
        }

        private ContextMenuStrip BuildPetMenu(PetWindow pet)
        {
            var m = new ContextMenuStrip();
            var avatar = _hub.Get(pet.Key);
            var title = pet.Instance.Pid <= 0 ? pet.Character.Name + "（被召唤，没有自己的进程）"
                : pet.Instance.Simulated
                ? pet.Character.Name + "（模拟 #" + pet.Instance.Pid + "）"
                : pet.Character.Name + "（PID " + pet.Instance.Pid + "）";
            m.Items.Add(new ToolStripMenuItem(title) { Enabled = false });
            if (avatar != null)
            {
                foreach (var mem in avatar.Members)
                    m.Items.Add(new ToolStripMenuItem("· " + AgentName(mem.AgentType) + (mem.Simulated ? "（模拟 #" : "（PID ") + mem.Pid + "）") { Enabled = false });
                foreach (var d in _hub.DelegationsOn(pet.Key))
                    m.Items.Add(new ToolStripMenuItem("· " + (d.Owner == "dialog" ? "对话框会话" : AgentName(d.Source) + " 会话") + " " + Short(d.Session)
                        + (d.Model != null ? "，模型 " + d.Model : "")) { Enabled = false });
            }
            m.Items.Add(new ToolStripMenuItem("状态：" + PetWindow.StatusLabel(pet.Status) + StatusSourceNote(pet)) { Enabled = false });
            AddPetUsageMenu(m, pet);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(BuildPetMoveModeMenu(pet));

            var preview = new ToolStripMenuItem("预览动作");
            var autoItem = new ToolStripMenuItem("恢复自动", null, (s, e) => pet.SetPreview(null, Now));
            autoItem.Checked = pet.PreviewState == null;
            preview.DropDownItems.Add(autoItem);
            foreach (var st in pet.Character.AnimationConfigs.Keys)
            {
                var state = st;
                var item = new ToolStripMenuItem(pet.Character.DisplayName(state) + "（" + state + "）", null, (s, e) => pet.SetPreview(state, Now));
                item.Checked = pet.PreviewState == state;
                preview.DropDownItems.Add(item);
            }
            m.Items.Add(preview);

            var simStatus = new ToolStripMenuItem("模拟状态事件（仅测试）");
            foreach (var pair in new[]
            {
                new KeyValuePair<EventKind, string>(EventKind.Thinking, "思考"),
                new KeyValuePair<EventKind, string>(EventKind.Working, "工作"),
                new KeyValuePair<EventKind, string>(EventKind.Waiting, "等待确认"),
                new KeyValuePair<EventKind, string>(EventKind.Done, "完成"),
                new KeyValuePair<EventKind, string>(EventKind.Error, "报错"),
                new KeyValuePair<EventKind, string>(EventKind.SessionEnd, "清除模拟状态"),
            })
            {
                var kind = pair.Key;
                simStatus.DropDownItems.Add(pair.Value, null, (s, e) => ApplyEvent(pet, kind, "sim-menu", true, "menu"));
            }
            m.Items.Add(simStatus);
            m.Items.Add(BuildIconMenu(pet));
            m.Items.Add(BuildPetIdleMenu(pet));
            if (!pet.Instance.Simulated)
            {
                var sit = new ToolStripMenuItem("去输入框上趴一会儿", null, (s, e) => TryInputBox(pet, true));
                sit.Enabled = pet.CanWander;
                m.Items.Add(sit);
            }
            var others = _pets.Values.Where(o => o != pet && o.Visible && !o.IsClosing).ToList();
            if (others.Count > 0 && CanHighFive(pet))
            {
                var five = new ToolStripMenuItem("去和…击掌");
                var mine = HighFive.MenuBlock(pet.Status, pet.Unavailable);
                foreach (var o in others)
                {
                    var other = o;
                    // Greyed only when it really can't happen, and then the entry says why.
                    var block = mine != null ? "她" + mine : HighFive.MenuBlock(other.Status, other.Unavailable);
                    if (block == null && !CanHighFive(other)) block = "没有击掌动作";
                    if (block == null && HighFive.WhoWalks(pet.Status, other.Status) == 0) block = "两个都在忙";
                    if (block == null && _settings.LockPosition) block = "位置已锁定";
                    if (block == null && MotionReduced) block = "动作已暂停或减少";
                    var item = new ToolStripMenuItem(other.Character.Id + (other.Instance.Simulated ? "（模拟）" : "") + (block != null ? "（" + block + "）" : ""), null, (s, e) =>
                    {
                        if (!TryHighFive(pet, other, "menu")) pet.Say("现在过不去～", Now, 2000);
                    });
                    item.Enabled = block == null;
                    five.DropDownItems.Add(item);
                }
                m.Items.Add(five);
            }
            m.Items.Add("隐藏全部角色", null, (s, e) => SetAllHidden(true));
            if (pet.Instance.Simulated && avatar != null && avatar.Members.Count > 0)
            {
                var members = avatar.Members.ToList();
                m.Items.Add("收起这个模拟角色", null, (s, e) => { foreach (var inst in members) DismissSimulated(_simulated.FirstOrDefault(x => x.Key == inst.Key) ?? inst); });
            }
            m.Closed += (s, e) => _invoker.BeginInvoke((Action)(() => m.Dispose()));
            return m;
        }

        private void SetIdleMode(string mode)
        {
            _settings.IdleMode = mode;
            _settings.IdleModeByAgent.Clear();   // the tray choice applies to every character
            foreach (var p in _pets.Values) p.ResetIdle(Now);
            SaveSettings();
        }

        private void SetDisplaySize(int size)
        {
            if (size == _settings.DisplaySize) return;
            _settings.DisplaySize = size;
            foreach (var p in _pets.Values)
            {
                int bottom = p.Bottom, centreX = p.Left + p.Width / 2;
                p.ApplyLayout(new Point(centreX, bottom - 1));
                // Keep the feet where they were.
                p.Location = ClampToScreens(new Rectangle(centreX - p.Width / 2, bottom - p.Height, p.Width, p.Height)).Location;
                p.ForceRedraw();
                SavePosition(p);
            }
            SaveSettings();
        }

        private static string ExePath { get { return Application.ExecutablePath; } }

        private static bool IsStartupEnabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, false))
            {
                var v = k == null ? null : k.GetValue(RunValue) as string;
                return v != null && v.IndexOf(ExePath, StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        private void ToggleStartup()
        {
            bool enable = !IsStartupEnabled();
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enable) k.SetValue(RunValue, "\"" + ExePath + "\"");
                else k.DeleteValue(RunValue, false);
            }
            _settings.LaunchAtStartup = enable;
            SaveSettings();
            Log.Info("launch at startup = " + enable);
        }

        private void SaveSettings()
        {
            try { SettingsStore.Save(_settingsPath, _settings); }
            catch (Exception ex) { Log.Error("save settings failed: " + ex.Message); }
        }

        private Icon BuildTrayIcon()
        {
            try
            {
                CharacterInfo c;
                if (_catalog.Characters.TryGetValue("codex", out c) || (c = _catalog.Characters.Values.FirstOrDefault()) != null)
                {
                    using (var bmp = FrameCache.LoadScaled(c.BaseFront, 32))
                    {
                        var h = bmp.GetHicon();
                        var icon = (Icon)Icon.FromHandle(h).Clone();
                        Native.DestroyIcon(h);
                        return icon;
                    }
                }
            }
            catch (Exception ex) { Log.Error("tray icon: " + ex.Message); }
            return SystemIcons.Application;
        }

        // ---------------- chat window ----------------
        private ChatForm _chat;

        private void OpenChat()
        {
            EnsureChat();
            _chat.ShowAndFocus();
        }

        /// <summary>The dialog exists (maybe hidden), with its history and connection checks.</summary>
        private void EnsureChat()
        {
            if (_chat == null || _chat.IsDisposed)
            {
                _chat = new ChatForm(_settings, SaveSettings, new ChatStore(ChatStore.DefaultPath()), TaskWire.KeyFor(_settingsPath), Path.GetDirectoryName(_settingsPath));
                _chat.PetState += OnChatState;
                _chat.Mention += OnChatMention;
                _chat.Speak = OnChatSpeak;
                _chat.WorkingAnimation = ChatWorkingAnimation;
                var h = _chat.Handle;   // create it now so status checks can report back while it is hidden
            }
        }

        private NudgePlanner _nudges;
        private long _nextNudgeCheckMs;

        /// <summary>Every half minute: a character with nothing from you for a long while @s you in the dialog.</summary>
        private void TickNudges(long now)
        {
            if (now < _nextNudgeCheckMs || _exiting) return;
            _nextNudgeCheckMs = now + 30000;
            if (_settings.ChatNudgeMinutes <= 0 || _settings.HiddenAll) return;
            if (_nudges == null) _nudges = new NudgePlanner();
            _nudges.IntervalMinutes = _settings.ChatNudgeMinutes;
            if (_chat == null || _chat.IsDisposed) { EnsureChat(); return; }   // statuses arrive by the next check
            double idleSec = Math.Max(0, unchecked((uint)Environment.TickCount - AgentWindows.LastInputTick()) / 1000.0);
            var cands = ChatTargets.All.Select(t =>
            {
                var pet = PetForChat(t, null, null);
                return new NudgePlanner.Candidate
                {
                    Id = t.Id, Reachable = _chat.Reachable(t.Id), Busy = _chat.IsBusy(t.Id),
                    // Her agent is idle too (not thinking / working on something you started elsewhere, not waiting for you).
                    HasCharacter = pet != null && (pet.Status == PetStatus.Running || pet.Status == PetStatus.Done),
                    LastFromUser = _chat.LastFromUser(t.Id), LastNudge = _chat.LastNudge(t.Id)
                };
            }).ToList();
            var id = _nudges.Pick(cands, DateTime.Now, idleSec);
            if (id == null) return;
            var target = ChatTargets.Find(id);
            var line = NudgePlanner.Line(id, _rng);
            _chat.AddNudge(target, line);
            var p = PetForChat(target, null, null);
            if (p != null) { p.Emote("？", now); p.Say(line, now, 5000); }
            Log.Info("nudge " + id + " (quiet " + _settings.ChatNudgeMinutes + " min)");
        }

        /// <summary>A chat connection reported a real state: the target's character shows it (summoned if needed).</summary>
        private void OnChatState(ChatTarget target, string session, string model, EventKind kind)
        {
            if (_exiting) return;
            var role = _hub.RoleOf(target.Id);
            var ch = _hub.Drive(target.Id, "dialog", session, role, model, kind, DateTime.UtcNow, null, false);
            if (_settings.TraceEvents) Log.Info("chat state " + target.Id + " " + kind + " session=" + Short(session));
            ApplyChanges(ch, null);
        }

        // ---------------- face to face: marks over her head and her reply in a speech bubble ----------------
        private readonly Dictionary<string, SpeechBubble> _speech = new Dictionary<string, SpeechBubble>();   // chat target → bubble
        private readonly Dictionary<string, string> _speechPet = new Dictionary<string, string>();          // chat target → pet key

        /// <summary>The character that stands for this chat target right now (the one showing its session, else one of its role).</summary>
        private PetWindow PetForChat(ChatTarget target, string session, string model)
        {
            PetWindow pet = null;
            if (!string.IsNullOrEmpty(session))
            {
                var d = _hub.FindForReaction(target.Id, "dialog", session);
                if (d != null) _pets.TryGetValue(d.AvatarKey, out pet);
            }
            if (pet == null)
            {
                string role = null;
                var m = ModelNames.Sanitize(model);
                if (m != null) role = ModelRoles.Resolve(m, _hub.ModelRules);
                if (role == null) role = _hub.RoleOf(target.Id);
                pet = _pets.Values.Where(p => !p.IsClosing && !p.Instance.Simulated && p.Instance.AgentType == role)
                                  .OrderByDescending(p => p.MemberPids.Count).FirstOrDefault();
            }
            if (pet != null && (pet.IsClosing || !pet.Visible)) pet = null;
            return pet;
        }

        /// <summary>Her typing animation for the dialog card: the character on the desktop for this target, else its usual one.</summary>
        private AnimationInfo ChatWorkingAnimation(ChatTarget target)
        {
            var pet = PetForChat(target, null, null);
            string charId = pet != null ? pet.Character.Id : null;
            if (charId == null)
            {
                var role = _hub.RoleOf(target.Id) ?? target.Id;
                if (!_settings.CharacterMap.TryGetValue(role, out charId)) charId = role;
            }
            return _catalog.HasAnimation(charId, "working") ? _catalog.GetAnimation(charId, "working") : null;
        }

        private void OnChatMention(ChatTarget target, string model, bool sent)
        {
            var pet = PetForChat(target, null, model);
            string played = null;
            if (pet != null)
            {
                // Typed "@name " or sent: one of her drawn reactions (question or surprise, at random) — the ？/！ is
                // drawn in the picture. If she is on an input box she climbs out first and the reaction plays after.
                if (sent) ClimbOutFor(pet);
                var pool = PetWindow.MentionReactions.Where(pet.HasAnimation).ToList();
                if (pool.Count > 0)
                {
                    var pick = pool[_rng.Next(pool.Count)];
                    if (pet.PlayReaction(pick, Now)) played = pick;
                }
                if (played == null) pet.Emote(sent ? "！" : "？", Now);   // no drawn reaction for her: the old mark
            }
            Log.Info("chat mention " + target.Id + (sent ? " sent" : " typed") + " -> " + (pet == null ? "no character" : pet.Instance.AgentType + " pid=" + pet.Instance.Pid + " " + (played ?? "mark")));
        }

        /// <summary>Shows (text != null) or takes away (text == null) her reply over her head. False: nobody to say it.</summary>
        private bool OnChatSpeak(ChatTarget target, string session, string model, string text, bool final)
        {
            if (text == null) { CloseSpeech(target.Id, false); return true; }
            var pet = PetForChat(target, session, model);
            if (pet == null) { CloseSpeech(target.Id, true); return false; }
            SpeechBubble b;
            string petKey;
            if (_speech.TryGetValue(target.Id, out b) && (!_speechPet.TryGetValue(target.Id, out petKey) || petKey != pet.Key)) { CloseSpeech(target.Id, true); b = null; }
            if (b == null || b.IsDisposed)
            {
                b = new SpeechBubble(target.Display);
                b.Clicked += () => { OpenChat(); CloseSpeech(target.Id, false); };
                _speech[target.Id] = b;
                _speechPet[target.Id] = pet.Key;
                b.Show();
            }
            var shown = SpeechText.Clean(text);
            b.SetText(shown, !final);
            b.FadeStartMs = -1;
            b.UntilMs = final ? Now + SpeechText.StayMs(shown) : long.MaxValue;
            pet.SpeechActive = true;
            b.Follow(pet.HeadTop, Native.ScaleAt(pet.HeadTop), Now);
            return true;
        }

        private void CloseSpeech(string targetId, bool now)
        {
            SpeechBubble b;
            if (!_speech.TryGetValue(targetId, out b)) return;
            if (!now && !b.IsDisposed) { if (b.FadeStartMs < 0) b.FadeStartMs = Now; return; }   // fades out in TickSpeech
            _speech.Remove(targetId);
            string key;
            if (_speechPet.TryGetValue(targetId, out key))
            {
                _speechPet.Remove(targetId);
                PetWindow p;
                if (_pets.TryGetValue(key, out p) && !_speechPet.ContainsValue(key)) p.SpeechActive = false;
            }
            if (!b.IsDisposed) { b.Close(); b.Dispose(); }
        }

        /// <summary>Bubbles follow their character, expire after a while, and go with her.</summary>
        private void TickSpeech(long now)
        {
            if (_speech.Count == 0) return;
            foreach (var id in _speech.Keys.ToList())
            {
                var b = _speech[id];
                PetWindow p = null;
                string key;
                if (_speechPet.TryGetValue(id, out key)) _pets.TryGetValue(key, out p);
                if (b.IsDisposed || p == null || p.IsClosing || !p.Visible || b.FadedOut(now)) { CloseSpeech(id, true); continue; }
                if (now > b.UntilMs && b.FadeStartMs < 0) b.FadeStartMs = now;
                b.Follow(p.HeadTop, Native.ScaleAt(p.HeadTop), now);
            }
        }

        private void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            foreach (var id in _speech.Keys.ToList()) CloseSpeech(id, true);
            FinishDesktopOpsOnExit();
            if (_chat != null && !_chat.IsDisposed) { _chat.Dispose(); _chat = null; }
            if (_monitorTimer != null) { _monitorTimer.Dispose(); _monitorTimer = null; }
            _animTimer.Stop();
            foreach (var p in _pets.Values) SavePosition(p);
            SaveSettings();
            if (_usageBook != null) SaveUsageState();
            foreach (var p in _pets.Values.ToList()) { p.Close(); p.Dispose(); }
            _pets.Clear();
            _tray.Visible = false;
            _tray.Dispose();
            _cache.Dispose();
            if (_commands != null) { _commands.Dispose(); _commands = null; }
            if (_events != null) { _events.Dispose(); _events = null; }
            Log.Info("exit");
            ExitThread();
        }
    }
}
