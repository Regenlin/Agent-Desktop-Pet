using System;
using System.Windows.Forms;

namespace AgentPet.App
{
    /// <summary>
    /// Lets a second launch (or a script) talk to the running pet:
    ///   AgentDesktopPet.exe --show | --hide | --exit | --simulate codex | --dismiss-simulated | --input-box claude | --high-five codex | --push-icon claude | --open-icon claude | --talk-now
    /// Uses a registered window message broadcast; carries only a small command code.
    /// </summary>
    internal static class RemoteCommands
    {
        public const int Show = 1, Exit = 2, Hide = 3, Chat = 4, DismissSimulated = 20, SimulateBase = 10, InputBoxBase = 30, HighFiveBase = 40, PushIconBase = 50, OpenIconBase = 60, TalkNow = 70;
        public static readonly string[] AgentOrder = { "claude", "codex", "deepseek", "gemini", "antigravity" };
        public static uint Message = Native.RegisterWindowMessage("AgentDesktopPet.Command.v1");

        /// <summary>An instance started with its own --settings file (a test instance) gets its own channel, so commands meant for it never reach your pets.</summary>
        public static void UseChannelFor(string settingsPath)
        {
            if (string.Equals(settingsPath, AgentPet.Core.SettingsStore.DefaultPath(), StringComparison.OrdinalIgnoreCase)) return;
            Message = Native.RegisterWindowMessage("AgentDesktopPet.Command.v1." + AgentPet.Core.TaskWire.KeyFor(settingsPath));
        }

        /// <summary>Returns the command code for the given args, or 0 when there is none.</summary>
        public static int Parse(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--show": return Show;
                    case "--hide": return Hide;
                    case "--exit": return Exit;
                    case "--chat": return Chat;
                    case "--dismiss-simulated": return DismissSimulated;
                    case "--input-box":   // --input-box claude: that pet goes to sit on her input box now
                        if (i + 1 < args.Length)
                        {
                            int bi = Array.IndexOf(AgentOrder, args[i + 1].ToLowerInvariant());
                            if (bi >= 0) return InputBoxBase + bi;
                        }
                        break;
                    case "--high-five":   // --high-five codex: that pet walks to the nearest other pet and high-fives
                        if (i + 1 < args.Length)
                        {
                            int hi = Array.IndexOf(AgentOrder, args[i + 1].ToLowerInvariant());
                            if (hi >= 0) return HighFiveBase + hi;
                        }
                        break;
                    case "--push-icon":   // --push-icon claude: that pet pushes her own icon target (only if you granted it)
                    case "--open-icon":   // --open-icon claude: that pet goes to open it (asks first unless granted otherwise)
                        if (i + 1 < args.Length)
                        {
                            int pi = Array.IndexOf(AgentOrder, args[i + 1].ToLowerInvariant());
                            if (pi >= 0) return (args[i] == "--push-icon" ? PushIconBase : OpenIconBase) + pi;
                        }
                        break;
                    case "--talk-now": return TalkNow;   // one model banter call now (only if you switched it on)
                    case "--simulate":
                        if (i + 1 < args.Length)
                        {
                            int idx = Array.IndexOf(AgentOrder, args[i + 1].ToLowerInvariant());
                            if (idx >= 0) return SimulateBase + idx;
                        }
                        break;
                }
            }
            return 0;
        }

        public static void Send(int code)
        {
            Native.PostMessage(Native.HWND_BROADCAST, Message, new IntPtr(code), IntPtr.Zero);
        }
    }

    /// <summary>Hidden top-level window that receives broadcast commands.</summary>
    internal class CommandWindow : NativeWindow, IDisposable
    {
        private readonly Action<int> _handler;

        public CommandWindow(Action<int> handler)
        {
            _handler = handler;
            var cp = new CreateParams { Caption = "AgentDesktopPet.CommandWindow" };
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == (int)RemoteCommands.Message)
            {
                _handler(m.WParam.ToInt32());
                return;
            }
            if (m.Msg == Native.WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
            {
                _handler(RemoteCommands.Chat);
                return;
            }
            base.WndProc(ref m);
        }

        public const int HotkeyId = 0x5A11;

        /// <summary>Registers e.g. "Ctrl+Alt+Space" to open the chat. Returns false if taken or unparseable.</summary>
        public bool RegisterChatHotkey(string spec)
        {
            uint mods, vk;
            if (!ParseHotkey(spec, out mods, out vk)) return false;
            return Native.RegisterHotKey(Handle, HotkeyId, mods | 0x4000 /* MOD_NOREPEAT */, vk);
        }

        public static bool ParseHotkey(string spec, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(spec)) return false;
            foreach (var raw in spec.Split('+'))
            {
                var p = raw.Trim().ToLowerInvariant();
                if (p == "ctrl" || p == "control") mods |= 2;
                else if (p == "alt") mods |= 1;
                else if (p == "shift") mods |= 4;
                else if (p == "win") mods |= 8;
                else
                {
                    Keys k;
                    if (!Enum.TryParse(raw.Trim(), true, out k)) return false;
                    vk = (uint)k;
                }
            }
            return vk != 0 && mods != 0;
        }

        public void Dispose() { Native.UnregisterHotKey(Handle, HotkeyId); DestroyHandle(); }
    }
}
