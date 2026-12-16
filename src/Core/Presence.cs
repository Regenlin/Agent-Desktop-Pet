using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPet.Core
{
    /// <summary>
    /// One character on the desktop. Agent IDENTITY (who sent an event, where a message is routed) and the
    /// character shown (Role) are separate: Antigravity and the Gemini desktop app are two agents that share the
    /// one Gemini character; an Antigravity session running a Claude model is shown by the Claude character.
    /// </summary>
    public class Avatar
    {
        public string Key;                 // stable window key
        public string Role;                // character role: claude / codex / deepseek / gemini
        public bool Simulated;
        public readonly List<AgentInstance> Members = new List<AgentInstance>();   // detected agent processes
        public readonly HashSet<string> Delegations = new HashSet<string>();         // sessions it shows for others

        public AgentInstance Primary { get { return Members.Count > 0 ? Members[0] : null; } }
        public bool IsEmpty { get { return Members.Count == 0 && Delegations.Count == 0; } }
        public bool HasMemberOfType(string agentType) { return Members.Any(m => m.AgentType == agentType); }
    }

    /// <summary>
    /// A session whose state is shown on some avatar while it does not belong to that avatar's own process:
    /// every Antigravity conversation (host Gemini character or the character of its current model) and every
    /// conversation started from the pet's chat window.
    /// </summary>
    public class Delegation
    {
        public string Key;          // source|owner|session
        public string Source;       // antigravity / claude / codex / deepseek
        public string Owner;        // instance key of the agent process, "dialog", or "" (no detected process)
        public string Session;
        public string Role;
        public string HostRole;
        public string Model;
        public string AvatarKey;
        public bool Simulated;
        public EventKind LastKind;
        public DateTime LastEvent;
        /// <summary>Key in the avatar's StatusBoard; prefixed so it never collides with that agent's own sessions.</summary>
        public string BoardKey { get { return Source + "/" + (Owner == "dialog" ? "dialog/" : "") + Session; } }
    }

    public class BoardApply
    {
        public string AvatarKey;
        public string BoardKey;
        public EventKind Kind;
        public DateTime? EventTimeUtc;
        public override string ToString() { return AvatarKey + " " + BoardKey + " " + Kind; }
    }

    public class PresenceChanges
    {
        public readonly List<Avatar> Created = new List<Avatar>();
        public readonly List<Avatar> Removed = new List<Avatar>();
        /// <summary>Avatars whose primary process changed (the old one exited, another member remains).</summary>
        public readonly List<Avatar> PrimaryChanged = new List<Avatar>();
        public readonly List<BoardApply> Applies = new List<BoardApply>();
        public bool IsEmpty { get { return Created.Count == 0 && Removed.Count == 0 && PrimaryChanged.Count == 0 && Applies.Count == 0; } }
    }

    /// <summary>Pure bookkeeping of avatars, their member processes and delegated sessions (unit tested).</summary>
    public class PresenceHub
    {
        /// <summary>Agent type → role whose character it shows (antigravity → gemini).</summary>
        public Dictionary<string, string> RoleOfAgent = new Dictionary<string, string> { { "antigravity", "gemini" } };
        /// <summary>Agent types that share ONE character per role instead of one per process.</summary>
        public HashSet<string> SharedAgents = new HashSet<string> { "gemini", "antigravity" };
        public List<ModelRoleRule> ModelRules = ModelRoles.Defaults();

        public TimeSpan DoneLinger = TimeSpan.FromSeconds(20);
        public TimeSpan ErrorLinger = TimeSpan.FromSeconds(40);
        public TimeSpan IdleLinger = TimeSpan.FromSeconds(20);
        public TimeSpan ActiveStale = TimeSpan.FromMinutes(15);

        private readonly Dictionary<string, Avatar> _avatars = new Dictionary<string, Avatar>();
        private readonly Dictionary<string, string> _instanceAvatar = new Dictionary<string, string>();
        private readonly Dictionary<string, Delegation> _delegations = new Dictionary<string, Delegation>();
        private int _seq;

        public IEnumerable<Avatar> Avatars { get { return _avatars.Values; } }
        public IEnumerable<Delegation> Delegations { get { return _delegations.Values; } }

        public string RoleOf(string agentType)
        {
            string r;
            return agentType != null && RoleOfAgent.TryGetValue(agentType, out r) ? r : agentType;
        }

        public Avatar Get(string key) { Avatar a; return key != null && _avatars.TryGetValue(key, out a) ? a : null; }

        public Avatar AvatarOfInstance(string instanceKey)
        {
            string k;
            return instanceKey != null && _instanceAvatar.TryGetValue(instanceKey, out k) ? Get(k) : null;
        }

        public IEnumerable<Delegation> DelegationsOn(string avatarKey) { return _delegations.Values.Where(d => d.AvatarKey == avatarKey); }

        // ---------------- processes ----------------
        public PresenceChanges InstanceAppeared(AgentInstance inst)
        {
            var ch = new PresenceChanges();
            if (_instanceAvatar.ContainsKey(inst.Key)) return ch;
            var role = RoleOf(inst.AgentType);
            Avatar target = null;
            if (SharedAgents.Contains(inst.AgentType))
                target = _avatars.Values.FirstOrDefault(a => a.Role == role && a.Simulated == inst.Simulated
                                                          && (a.Members.Count == 0 || a.Members.Any(m => SharedAgents.Contains(m.AgentType))));
            if (target == null)   // a character summoned for delegated work becomes this process's own character
                target = _avatars.Values.FirstOrDefault(a => a.Role == role && a.Simulated == inst.Simulated && a.Members.Count == 0);
            if (target == null)
            {
                target = new Avatar { Key = inst.Key, Role = role, Simulated = inst.Simulated };
                _avatars[target.Key] = target;
                ch.Created.Add(target);
            }
            else if (target.Members.Count == 0) ch.PrimaryChanged.Add(target);
            target.Members.Add(inst);
            _instanceAvatar[inst.Key] = target.Key;
            return ch;
        }

        public PresenceChanges InstanceExited(AgentInstance inst)
        {
            var ch = new PresenceChanges();
            string key;
            if (!_instanceAvatar.TryGetValue(inst.Key, out key)) return ch;
            _instanceAvatar.Remove(inst.Key);
            // Sessions this process was running end with it, wherever they were shown.
            foreach (var d in _delegations.Values.Where(d => d.Owner == inst.Key).ToList()) End(d, ch, null);
            var a = Get(key);
            if (a == null) return ch;
            bool wasPrimary = a.Primary != null && a.Primary.Key == inst.Key;
            a.Members.RemoveAll(m => m.Key == inst.Key);
            if (a.IsEmpty) Remove(a, ch);
            else if (wasPrimary && !ch.PrimaryChanged.Contains(a)) ch.PrimaryChanged.Add(a);
            return ch;
        }

        // ---------------- delegated sessions ----------------
        /// <summary>
        /// A state event of a session that is shown by role rather than by its own process.
        /// owner: the agent instance key (or "dialog" / "").  hostRole: the character when the model is gemini,
        /// unknown or unmapped. model: model id from this event (null = not reported → keep the current role).
        /// </summary>
        public PresenceChanges Drive(string source, string owner, string session, string hostRole, string model,
                                     EventKind kind, DateTime nowUtc, DateTime? eventTimeUtc, bool simulated)
        {
            var ch = new PresenceChanges();
            if (string.IsNullOrEmpty(session) || string.IsNullOrEmpty(hostRole)) return ch;
            owner = owner ?? "";
            var key = source + "|" + owner + "|" + session;
            Delegation d;
            _delegations.TryGetValue(key, out d);
            if (kind == EventKind.SessionEnd)
            {
                if (d != null) End(d, ch, eventTimeUtc);
                return ch;
            }
            if (kind == EventKind.React) return ch;   // reactions go through FindForReaction
            string role;
            var cleanModel = ModelNames.Sanitize(model);
            if (cleanModel != null) role = ModelRoles.Resolve(cleanModel, ModelRules) ?? hostRole;
            else role = d != null ? d.Role : hostRole;

            var avatar = TargetFor(role, hostRole, owner, simulated, ch);
            if (d != null && d.AvatarKey != avatar.Key)
            {
                // Model switched to another character: the old one ends THIS work only.
                var old = Get(d.AvatarKey);
                ch.Applies.Add(new BoardApply { AvatarKey = d.AvatarKey, BoardKey = d.BoardKey, Kind = EventKind.SessionEnd, EventTimeUtc = null });
                if (old != null)
                {
                    old.Delegations.Remove(d.Key);
                    if (old.IsEmpty) Remove(old, ch);
                }
            }
            if (d == null)
            {
                d = new Delegation { Key = key, Source = source, Owner = owner, Session = session, Simulated = simulated };
                _delegations[key] = d;
            }
            d.Role = role;
            d.HostRole = hostRole;
            if (cleanModel != null) d.Model = cleanModel;
            d.AvatarKey = avatar.Key;
            d.LastKind = kind;
            d.LastEvent = nowUtc;
            avatar.Delegations.Add(d.Key);
            ch.Applies.Add(new BoardApply { AvatarKey = avatar.Key, BoardKey = d.BoardKey, Kind = kind, EventTimeUtc = eventTimeUtc });
            return ch;
        }

        private Avatar TargetFor(string role, string hostRole, string owner, bool simulated, PresenceChanges ch)
        {
            if (role == hostRole)
            {
                var own = AvatarOfInstance(owner);
                if (own != null) return own;
            }
            var pool = _avatars.Values.Where(a => a.Role == role && a.Simulated == simulated).ToList();
            var best = pool.FirstOrDefault(a => a.HasMemberOfType(role)) ?? pool.FirstOrDefault();
            if (best != null) return best;
            var created = new Avatar { Key = "dlg:" + role + ":" + (++_seq), Role = role, Simulated = simulated };
            _avatars[created.Key] = created;
            ch.Created.Add(created);
            return created;
        }

        /// <summary>Ends delegations that finished (done/idle/error shown long enough) or went silent.</summary>
        public PresenceChanges Tick(DateTime nowUtc)
        {
            var ch = new PresenceChanges();
            foreach (var d in _delegations.Values.ToList())
            {
                var age = nowUtc - d.LastEvent;
                bool over;
                switch (d.LastKind)
                {
                    case EventKind.Done: over = age > DoneLinger; break;
                    case EventKind.Error: over = age > ErrorLinger; break;
                    case EventKind.Idle:
                    case EventKind.SessionStart: over = age > IdleLinger; break;
                    default: over = age > ActiveStale; break;
                }
                if (over) End(d, ch, null);
            }
            return ch;
        }

        /// <summary>
        /// The session a pet_react call belongs to: the named one, else the owner's most recently active one.
        /// Null when there is none (the reaction is ignored).
        /// </summary>
        public Delegation FindForReaction(string source, string owner, string session)
        {
            var mine = _delegations.Values.Where(d => d.Source == source && (owner == null || d.Owner == (owner ?? ""))).ToList();
            if (!string.IsNullOrEmpty(session)) return mine.FirstOrDefault(d => d.Session == session);
            return mine.OrderByDescending(d => d.LastEvent).FirstOrDefault();
        }

        private void End(Delegation d, PresenceChanges ch, DateTime? eventTimeUtc)
        {
            _delegations.Remove(d.Key);
            ch.Applies.Add(new BoardApply { AvatarKey = d.AvatarKey, BoardKey = d.BoardKey, Kind = EventKind.SessionEnd, EventTimeUtc = eventTimeUtc });
            var a = Get(d.AvatarKey);
            if (a == null) return;
            a.Delegations.Remove(d.Key);
            if (a.IsEmpty) Remove(a, ch);
        }

        private void Remove(Avatar a, PresenceChanges ch)
        {
            _avatars.Remove(a.Key);
            foreach (var m in a.Members) _instanceAvatar.Remove(m.Key);
            ch.Removed.Add(a);
            // Drop board updates aimed at a window that is going away.
            ch.Applies.RemoveAll(x => x.AvatarKey == a.Key);
        }
    }
}
