using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class Phase3Tests
    {
        private const string Dev = "device-a";
        private const string LnkA = @"C:\Users\x\Desktop\Claude.lnk", LnkB = @"C:\Users\x\Desktop\Codex.lnk", Txt = @"C:\Users\x\Desktop\notes.txt";

        private static DesktopOpsSettings Granted(params DesktopGrant[] g)
        {
            return new DesktopOpsSettings { Consented = true, DeviceId = Dev, ConsentUtc = DateTime.UtcNow, Grants = g.ToList() };
        }

        // ---------------- defaults and upgrades ----------------
        public static void TestNewInstallIsReadOnlyAndModelTalkOff()
        {
            var s = PetSettings.CreateDefault();
            s.Normalize();
            Assert.True(!s.DesktopOps.Consented && s.DesktopOps.Grants.Count == 0, "no desktop grants by default");
            Assert.True(!s.ModelTalkEnabled && s.ModelTalkProvider == "", "model banter off, no provider chosen");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(s.DesktopOps, Dev, DesktopOp.Move, LnkA, OpInitiator.User).Verdict, "move denied");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(s.DesktopOps, Dev, DesktopOp.Open, LnkA, OpInitiator.User).Verdict, "open denied");
        }

        public static void TestUpgradeFromOlderSettingsNeverCarriesGrants()
        {
            var dir = Path.Combine(Path.GetTempPath(), "agentpet-p3-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var file = Path.Combine(dir, "settings.json");
                // A hand-edited v6 file that already "contains" grants and model banter switched on.
                File.WriteAllText(file, "{\"Version\":6,\"ModelTalkEnabled\":true,\"ModelTalkProvider\":\"claude\",\"DesktopOps\":{\"Consented\":true,\"DeviceId\":\""
                    + DeviceIdentity.Current() + "\",\"PushAutonomous\":true,\"Grants\":[{\"Path\":\"" + LnkA.Replace("\\", "\\\\") + "\",\"Move\":true,\"Open\":true,\"AutoOpen\":true}]}}");
                var s = SettingsStore.Load(file);
                Assert.Equal(PetSettings.CurrentVersion, s.Version, "migrated");
                Assert.True(!s.DesktopOps.Consented && s.DesktopOps.Grants.Count == 0 && !s.DesktopOps.PushAutonomous, "upgraded file is read-only");
                Assert.True(!s.ModelTalkEnabled, "model banter off after upgrade");
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        // ---------------- gate ----------------
        public static void TestOnlyTheGrantedItemAndOperation()
        {
            var ops = Granted(new DesktopGrant { Path = LnkA, Name = "Claude", Move = true });
            Assert.Equal(GateVerdict.Allow, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.User).Verdict, "you may ask her to push it");
            Assert.True(DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.User).Ticket.Path == LnkA, "ticket for that item");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkB, OpInitiator.User).Verdict, "another icon: no");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkA, OpInitiator.User).Verdict, "move-only: can't open");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.Autonomous).Verdict, "not on her own unless allowed");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.Model).Verdict, "nor from a model plan");
            ops.PushAutonomous = true;
            Assert.Equal(GateVerdict.Allow, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.Autonomous).Verdict, "autonomous push once allowed");
            Assert.Equal(GateVerdict.Allow, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.Model).Verdict, "a model may propose it then (still gated per step)");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, "device-b", DesktopOp.Move, LnkA, OpInitiator.User).Verdict, "grants from another device don't apply");
        }

        public static void TestOpenAsksUnlessThatShortcutIsAutoAndModelsNeverOpen()
        {
            var ops = Granted(new DesktopGrant { Path = LnkA, Name = "Claude", Open = true },
                              new DesktopGrant { Path = LnkB, Name = "Codex", Open = true, AutoOpen = true });
            Assert.Equal(GateVerdict.Ask, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkA, OpInitiator.User).Verdict, "asks every time");
            Assert.Equal(GateVerdict.Allow, DesktopGate.Confirmed(ops, Dev, LnkA).Verdict, "your 允许 on the card");
            Assert.Equal(GateVerdict.Allow, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkB, OpInitiator.User).Verdict, "this one opens without asking");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkB, OpInitiator.Autonomous).Verdict, "not on her own initiative without 自由活动");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkB, OpInitiator.Model).Verdict, "a model can never open");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkB, OpInitiator.User).Verdict, "open-only: can't move");
        }

        public static void TestFreeRoamOpensOnlyNoAskItemsAndNeverForAModel()
        {
            var ops = Granted(new DesktopGrant { Path = LnkA, Name = "Claude", Open = true, Move = true },
                              new DesktopGrant { Path = LnkB, Name = "Codex", Open = true, AutoOpen = true });
            ops.OpenAutonomous = true;
            Assert.Equal(GateVerdict.Allow, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkB, OpInitiator.Autonomous).Verdict, "自由活动: opens a 不用问 item by herself");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkA, OpInitiator.Autonomous).Verdict, "an ask-first item: never by herself (no surprise cards)");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkB, OpInitiator.Model).Verdict, "still never for a model");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.Autonomous).Verdict, "opening on her own doesn't mean pushing on her own");
            ops.PushAutonomous = true;
            Assert.True(ops.FreeRoam, "either half switches 自由活动 on");
            Assert.Equal(GateVerdict.Allow, DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.Autonomous).Verdict, "push half");
            DesktopGate.RevokeAll(ops);
            Assert.True(!ops.FreeRoam, "revoke switches it off");
            var fresh = new DesktopOpsSettings { OpenAutonomous = true, PushAutonomous = true };
            fresh.Normalize();
            Assert.True(!fresh.FreeRoam, "never on without consent");
        }

        public static void TestFoldersAndViewableFilesCanBeOpenedProgramsNever()
        {
            var dir = Path.Combine(Path.GetTempPath(), "agentpet-open-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                Assert.True(DesktopGate.CanOpen(dir), "folder");
                foreach (var ok in new[] { Txt, @"C:\x\photo.JPG", @"C:\x\a.pdf", @"C:\x\song.mp3", @"C:\x\clip.mp4", LnkA, @"C:\x\site.url" })
                    Assert.True(DesktopGate.CanOpen(ok), ok);
                foreach (var no in new[] { @"C:\x\setup.exe", @"C:\x\run.bat", @"C:\x\a.cmd", @"C:\x\s.ps1", @"C:\x\v.vbs", @"C:\x\j.js", @"C:\x\i.msi",
                                           @"C:\x\a.zip", @"C:\x\m.docm", @"C:\x\r.reg", @"C:\x\s.scr", @"::{645FF040-5081-101B-9F08-00AA002F954E}", @"C:\x\a.txt:evil.exe" })
                    Assert.True(!DesktopGate.CanOpen(no), no);
                var ops = Granted(new DesktopGrant { Path = Txt, Name = "notes", Open = true, AutoOpen = true, Move = true },
                                  new DesktopGrant { Path = @"C:\x\setup.exe", Name = "setup", Open = true, Move = true });
                ops.Normalize();
                Assert.True(ops.GrantFor(Txt).Open && ops.GrantFor(Txt).AutoOpen, "a text file may be opened");
                var exe = ops.GrantFor(@"C:\x\setup.exe");
                Assert.True(exe != null && exe.Move && !exe.Open, "a program keeps only the move grant");
                Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Open, @"C:\x\setup.exe", OpInitiator.User).Verdict, "never opened");
            }
            finally { try { Directory.Delete(dir); } catch (Exception) { } }
        }

        public static void TestRevokeStopsEverythingAtOnce()
        {
            var ops = Granted(new DesktopGrant { Path = LnkA, Name = "Claude", Move = true, Open = true, AutoOpen = true });
            ops.PushAutonomous = true;
            DesktopGate.RevokeAll(ops);
            foreach (var op in new[] { DesktopOp.Move, DesktopOp.Open })
                foreach (var who in new[] { OpInitiator.User, OpInitiator.Autonomous, OpInitiator.Model })
                    Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, op, LnkA, who).Verdict, op + "/" + who + " after revoke");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Confirmed(ops, Dev, LnkA).Verdict, "an old 允许 answer doesn't help either");
        }

        public static void TestWriterRefusesWithoutAMatchingTicket()
        {
            DesktopIconWriter.Attempts = 0;
            DesktopIconWriter.TestMove = (p, x, y) => new DesktopIconWriter.MoveResult { Ok = true, X = x, Y = y };
            DesktopIconWriter.TestOpen = p => null;
            try
            {
                var ops = Granted(new DesktopGrant { Path = LnkA, Name = "Claude", Move = true });
                var none = DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkB, OpInitiator.User);
                Assert.True(!DesktopIconWriter.Move(none.Ticket, LnkB, 10, 10).Ok, "denied: no ticket");
                var t = DesktopGate.Check(ops, Dev, DesktopOp.Move, LnkA, OpInitiator.User).Ticket;
                Assert.True(!DesktopIconWriter.Move(t, LnkB, 10, 10).Ok, "a ticket for A can't move B");
                Assert.True(DesktopIconWriter.Open(t, LnkA) != null, "a move ticket can't open");
                Assert.Equal(0, DesktopIconWriter.Attempts, "the Shell was never called");
                Assert.True(DesktopIconWriter.Move(t, LnkA, 10, 10).Ok, "the right ticket works");
                Assert.Equal(1, DesktopIconWriter.Attempts, "one call");
            }
            finally { DesktopIconWriter.TestMove = null; DesktopIconWriter.TestOpen = null; }
        }

        // ---------------- journal and restore ----------------
        public static void TestJournalKeepsTheFirstOriginalAndSurvivesACrash()
        {
            var file = Path.Combine(Path.GetTempPath(), "agentpet-journal-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var j = IconJournal.Load(file);
                var r = j.Begin(LnkA, "Claude", 100, 20, DateTime.UtcNow);
                j.Step(r, 160, 20, DateTime.UtcNow, true);
                // "crash": reload without Finish
                var after = IconJournal.Load(file);
                Assert.Equal(1, after.Interrupted.Count, "an unfinished push is found at the next start");
                var r2 = after.Begin(LnkA, "Claude", 160, 20, DateTime.UtcNow);
                Assert.Equal(100, r2.OrigX, "pushing again keeps where you had it first");
                after.Step(r2, 260, 20, DateTime.UtcNow, false);
                after.Finish(r2, "推好了", DateTime.UtcNow);
                Assert.Equal(1, after.Open.Count, "one restorable record");
                Assert.Equal(IconJournal.Moved, IconJournal.Load(file).Open[0].State, "saved");
            }
            finally { try { File.Delete(file); } catch (Exception) { } }
        }

        public static void TestRestoreAsksWhenYouMovedItAfterwards()
        {
            var r = new IconMoveRecord { Path = LnkA, OrigX = 100, OrigY = 20, SetX = 260, SetY = 20 };
            var others = new List<int[]> { new[] { 500, 20 } };
            Assert.Equal(RestoreCheck.Safe, IconJournal.CheckRestore(r, new[] { 260, 20 }, others, 100, 110), "where the pets left it: put back");
            Assert.Equal(RestoreCheck.MovedSince, IconJournal.CheckRestore(r, new[] { 700, 330 }, others, 100, 110), "you moved it since: ask first");
            Assert.Equal(RestoreCheck.AlreadyHome, IconJournal.CheckRestore(r, new[] { 100, 20 }, others, 100, 110), "already home");
            Assert.Equal(RestoreCheck.Gone, IconJournal.CheckRestore(r, null, others, 100, 110), "gone");
            Assert.Equal(RestoreCheck.HomeTaken, IconJournal.CheckRestore(r, new[] { 260, 20 }, new List<int[]> { new[] { 105, 22 } }, 100, 110), "another icon sits there now");
        }

        // ---------------- planning ----------------
        public static void TestPushTargetIsAFreeCellInTheSameRow()
        {
            var others = new List<int[]> { new[] { 400, 20 } };
            var spot = IconMovePlanner.FindSpot(100, 20, 1, 2, 100, 110, others, 0, 2000);
            Assert.True(spot != null && spot[0] == 300 && spot[1] == 20, "two cells right, same row");
            spot = IconMovePlanner.FindSpot(100, 20, 1, 3, 100, 110, others, 0, 2000);
            Assert.True(spot[0] == 300, "stops before the next icon (can't push through it)");
            Assert.True(IconMovePlanner.FindSpot(300, 20, 1, 2, 100, 110, others, 0, 2000) == null, "blocked right away");
            Assert.True(IconMovePlanner.FindSpot(50, 20, -1, 2, 100, 110, others, 0, 2000) == null, "no room on the left edge");
        }

        public static void TestHandsMeetTheIconEdgeAndTheIconFollowsThem()
        {
            var tp = new[] { 410.0, 280.0 };
            var fit = new SizeFit { Scale = 1 };
            var icon = new IntRect(1000, 300, 72, 72);
            var area = new IntRect(0, 0, 2560, 1392);
            var p = IconHands.Plan(icon, 979, 296, new[] { 1179, 296 }, tp, fit, 256, 77, area);
            double hx, hy;
            IconHands.Offset(tp, fit, 256, 77, false, out hx, out hy);
            Assert.Near(icon.X, p.Start.X + hx, 0.01, "pushing right: hands on the icon's left edge");
            Assert.Near(icon.Y + 36, p.Start.Y + hy, 0.01, "at the icon's middle");
            Assert.Near(p.Start.X + 200, p.EndX, 0.01, "she walks as far as the icon goes");
            Assert.Equal(979 + 50, IconHands.IconViewX(p, p.Start.X + 50), "icon follows her hands");
            Assert.Equal(1179, IconHands.IconViewX(p, p.Start.X + 400), "never past the destination");
            var left = IconHands.Plan(icon, 979, 296, new[] { 779, 296 }, tp, fit, 256, 77, area);
            IconHands.Offset(tp, fit, 256, 77, true, out hx, out hy);
            Assert.True(left.Start.Mirror && left.Dir < 0, "pushing left: mirrored pose");
            Assert.Near(icon.Right, left.Start.X + hx, 0.01, "hands on the icon's right edge");
            Assert.True(IconHands.Plan(icon, 979, 296, new[] { 1179, 296 }, tp, fit, 256, 77, new IntRect(900, 0, 500, 1392)) == null, "no room to stand: no push");
        }

        // ---------------- model banter ----------------
        private static TalkRequest Req()
        {
            var r = new TalkRequest { TimeOfDay = "evening" };
            r.Pets.Add(new TalkPet { Id = "claude", State = "idle", Free = true, Near = { "codex" } });
            r.Pets.Add(new TalkPet { Id = "codex", State = "working", Free = false });
            r.Pets.Add(new TalkPet { Id = "gemini", State = "idle", Free = true });
            r.Targets.Add(new TalkTarget { Id = "t1", Owner = "claude", CanPush = false, Path = LnkA });
            r.Actions.AddRange(AutoTalk.Actions.Select(a => a.Id));
            return r;
        }

        public static void TestPetPushedIconsAreOwedBackAndYourOwnAreNot()
        {
            var file = Path.Combine(Path.GetTempPath(), "agentpet-owed-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var j = IconJournal.Load(file);
                var t = DateTime.UtcNow;
                var a = j.Begin(LnkA, "Claude", 100, 20, t, true); j.Step(a, 215, 20, t, false); j.Finish(a, "推好了", t);
                var b = j.Begin(LnkB, "Codex", 100, 167, t, false); j.Step(b, 215, 167, t, false); j.Finish(b, "推好了", t);
                Assert.Equal(1, j.OwedBack.Count, "only what she pushed on her own is owed back");
                var back = j.Begin(LnkA, "Claude", 215, 20, t, true); j.Step(back, 100, 20, t, false); j.Finish(back, "推回去了", t);
                Assert.Equal(0, j.OwedBack.Count, "pushed back home: settled");
                Assert.Equal(IconJournal.Restored, back.State, "restored");
                var c = j.Begin(LnkA, "Claude", 100, 20, t, true); j.Step(c, 215, 20, t, false); j.Finish(c, "推好了", t);
                j.Release(c, "你后来挪过它", t);
                Assert.True(j.OwedBack.Count == 0 && j.Open.Count == 2, "released: no longer holds up pushes, still restorable from the menu");
                var d = j.Begin(LnkB, "Codex", 215, 167, t, true);
                Assert.True(!d.ByPet, "an icon you pushed yourself never becomes owed later");
            }
            finally { try { File.Delete(file); } catch (Exception) { } }
        }

        public static void TestReturnGoesExactlyHomeOrNotAtAll()
        {
            var others = new List<int[]> { new[] { 600, 20 } };
            var s = IconMovePlanner.ReturnSpot(330, 20, 100, 20, 115, 147, others, 0, 2000);
            Assert.True(s != null && s[0] == 100 && s[1] == 20, "two cells back to exactly where it was");
            Assert.True(IconMovePlanner.ReturnSpot(330, 20, 100, 20, 115, 147, new List<int[]> { new[] { 215, 20 } }, 0, 2000) == null, "an icon in the way");
            Assert.True(IconMovePlanner.ReturnSpot(330, 20, 100, 20, 115, 147, new List<int[]> { new[] { 100, 20 } }, 0, 2000) == null, "home taken");
            Assert.True(IconMovePlanner.ReturnSpot(330, 167, 100, 20, 115, 147, others, 0, 2000) == null, "another row (you moved it): not by pushing");
            Assert.True(IconMovePlanner.ReturnSpot(300, 20, 100, 20, 115, 147, others, 0, 2000) == null, "not a whole number of cells");
        }

        public static void TestChaosMovesAnythingButNeverOpensNorForAModel()
        {
            var ops = new DesktopOpsSettings();   // no consent, no grants at all
            ops.Chaos = true; ops.ChaosDeviceId = Dev;
            ops.Normalize();
            Assert.True(ops.ChaosOn(Dev) && ops.FreeRoam, "on, on this device");
            Assert.Equal(GateVerdict.Allow, DesktopGate.Check(ops, Dev, DesktopOp.Move, Txt, OpInitiator.Autonomous).Verdict, "any icon, by herself");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Move, Txt, OpInitiator.Model).Verdict, "not from a model's plan");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, Dev, DesktopOp.Open, LnkA, OpInitiator.Autonomous).Verdict, "never opens");
            Assert.Equal(GateVerdict.Deny, DesktopGate.Check(ops, "device-b", DesktopOp.Move, Txt, OpInitiator.Autonomous).Verdict, "other device: off");
            DesktopGate.RevokeAll(ops);
            Assert.True(!ops.ChaosOn(Dev), "revoke stops it");
            var noDevice = new DesktopOpsSettings { Chaos = true };
            noDevice.Normalize();
            Assert.True(!noDevice.Chaos, "never on without the device it was confirmed on");
            Assert.Equal(10, new DesktopOpsSettings().ReturnAfterMinutes, "推完放回去 is on by default (10 min)");
        }

        public static void TestRequestCarriesOnlyStateNotNamesOrPaths()
        {
            var json = AutoTalk.RequestJson(Req());
            Assert.True(json.IndexOf("Desktop", StringComparison.OrdinalIgnoreCase) < 0 && json.IndexOf(".lnk", StringComparison.OrdinalIgnoreCase) < 0, "no path or file name");
            Assert.True(json.Contains("\"t1\"") && json.Contains("\"claude\""), "opaque target id and pet ids");
            var prompt = AutoTalk.Prompt(Req());
            Assert.True(prompt.IndexOf(LnkA, StringComparison.OrdinalIgnoreCase) < 0, "prompt has no path either");
        }

        public static void TestValidRepliesPassAndEverythingElseIsDropped()
        {
            string err;
            var ok = AutoTalk.Parse("```json\n{\"lines\":[{\"role\":\"claude\",\"text\":\"晚上好呀～\",\"action\":\"wave\",\"to\":\"user\",\"target\":null},"
                + "{\"role\":\"gemini\",\"text\":\"星星出来了！\",\"action\":\"look_around\",\"to\":null,\"target\":null}]}\n```", Req(), out err);
            Assert.Equal(2, ok.Count, "two good lines");
            Assert.True(err == null, "no error");
            Func<string, int> n = line => AutoTalk.Parse("{\"lines\":[" + line + "]}", Req(), out err).Count;
            Assert.Equal(0, n("{\"role\":\"codex\",\"text\":\"嗨\",\"action\":\"wave\"}"), "a working pet isn't free");
            Assert.Equal(0, n("{\"role\":\"claude\",\"text\":\"嗨\",\"action\":\"dance\"}"), "unknown action");
            Assert.Equal(0, n("{\"role\":\"claude\",\"text\":\"" + new string('啊', 40) + "\",\"action\":\"none\"}"), "too long");
            Assert.Equal(0, n("{\"role\":\"claude\",\"text\":\"看看 C:\\\\Windows\",\"action\":\"none\"}"), "path-like text");
            Assert.Equal(0, n("{\"role\":\"claude\",\"text\":\"点这里 http://x\",\"action\":\"none\"}"), "links");
            Assert.Equal(0, n("{\"role\":\"claude\",\"text\":\"嗨\",\"action\":\"none\",\"cmd\":\"calc\"}"), "extra fields");
            Assert.Equal(0, n("{\"role\":\"claude\",\"text\":\"推一下\",\"action\":\"push_icon\",\"target\":\"t1\"}"), "push of an icon not allowed to be pushed");
            Assert.Equal(0, n("{\"role\":\"claude\",\"text\":\"去看看\",\"action\":\"visit_icon\",\"target\":\"t9\"}"), "unknown target");
            Assert.Equal(0, n("{\"role\":\"claude\",\"text\":\"击掌！\",\"action\":\"highfive\",\"to\":\"user\"}"), "highfive needs a partner");
            Assert.Equal(1, n("{\"role\":\"claude\",\"text\":\"去看看\",\"action\":\"visit_icon\",\"target\":\"t1\"}"), "visit of a known target");
            Assert.Equal(0, AutoTalk.Parse("I can't do that", Req(), out err).Count, "not JSON");
            Assert.True(err != null, "reported");
        }

        public static void TestCallBudgetBackoffAndUsageWithoutContent()
        {
            var file = Path.Combine(Path.GetTempPath(), "agentpet-talk-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var l = TalkLimiter.Load(file);
                var t0 = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Local).ToUniversalTime();
                Assert.True(l.Blocked(t0, 15, 3) == null, "first call ok");
                l.Record(new TalkUsage { Utc = t0, Provider = "claude", Model = "haiku", Result = "ok", Lines = 2 });
                Assert.True(l.Blocked(t0.AddMinutes(5), 15, 3) != null, "interval");
                Assert.True(l.Blocked(t0.AddMinutes(16), 15, 3) == null, "after the interval");
                l.Record(new TalkUsage { Utc = t0.AddMinutes(16), Provider = "claude", Model = "haiku", Result = "timeout" });
                Assert.True(l.Blocked(t0.AddMinutes(40), 15, 3) != null, "a failure doubles the wait");
                Assert.True(l.Blocked(t0.AddMinutes(47), 15, 3) == null, "after 30 min");
                l.Record(new TalkUsage { Utc = t0.AddMinutes(50), Provider = "claude", Model = "haiku", Result = "auth" });
                Assert.True(l.Blocked(t0.AddMinutes(50 + 300), 15, 99) != null, "signed out: 6 h pause");
                Assert.True(l.Blocked(t0.AddMinutes(50 + 361), 15, 3) != null, "daily cap of 3 reached");
                var text = File.ReadAllText(file);
                Assert.True(text.Contains("haiku") && !text.Contains("lines\":") && !text.Contains("text"), "usage keeps model and result only");
            }
            finally { try { File.Delete(file); } catch (Exception) { } }
        }

        public static void TestRepeatedLinesAndActionsCoolDown()
        {
            var d = new TalkDedupe();
            var utc = DateTime.UtcNow;
            var a = new TalkLine { Role = "claude", Text = "晚上好呀～", Action = "wave" };
            Assert.Equal(1, d.Filter(new List<TalkLine> { a }, utc).Count, "new line");
            d.Played(a, utc);
            Assert.Equal(0, d.Filter(new List<TalkLine> { new TalkLine { Role = "gemini", Text = "晚上好呀!", Action = "none" } }, utc).Count, "same words again are dropped");
            var again = d.Filter(new List<TalkLine> { new TalkLine { Role = "claude", Text = "今天也辛苦了", Action = "wave" } }, utc.AddMinutes(2));
            Assert.True(again.Count == 1 && again[0].Action == "none", "same action again soon: just talk");
        }

        // ---------------- settings transfer ----------------
        public static void TestImportNeverBringsPermissionsAlong()
        {
            var cur = PetSettings.CreateDefault(); cur.Normalize();
            var inc = PetSettings.CreateDefault(); inc.Normalize();
            inc.DisplaySize = 320;
            inc.ModelTalkEnabled = true; inc.ModelTalkProvider = "codex";
            inc.DesktopOps = Granted(new DesktopGrant { Path = LnkA, Name = "Claude", Move = true, Open = true, AutoOpen = true });
            inc.DesktopOps.DeviceId = DeviceIdentity.Current();
            string err;
            var parsed = SettingsTransfer.Read(SettingsTransfer.Export(inc), out err);
            var changes = SettingsTransfer.PrepareImport(cur, parsed);
            Assert.True(changes.Count >= 3 && changes[0].Permission && changes[1].Permission, "permission lines first");
            Assert.True(changes.Any(c => c.Key == "DisplaySize" && c.After == "320"), "ordinary change listed");
            Assert.True(!parsed.DesktopOps.Consented && parsed.DesktopOps.Grants.Count == 0, "grants not imported (even from this very device)");
            Assert.True(!parsed.ModelTalkEnabled, "model banter stays off");
        }

        public static void TestBackupsKeepTheNewestOnes()
        {
            var dir = Path.Combine(Path.GetTempPath(), "agentpet-bak-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var file = Path.Combine(dir, "settings.json");
                File.WriteAllText(file, "{}");
                for (int i = 0; i < 5; i++) SettingsTransfer.Backup(file, 3, new DateTime(2026, 12, 17, 10, 0, i));
                var b = SettingsTransfer.Backups(file);
                Assert.Equal(3, b.Count, "three kept");
                Assert.True(b[0].EndsWith("100004.json"), "newest first");
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        // ---------------- v7 assets ----------------
        public static void TestV7IconActionsAreReadWithTheirHandPoints()
        {
            var roots = AssetCatalog.FindExtensionRoots("角色动作素材_", AppDomain.CurrentDomain.BaseDirectory);
            var v7 = roots.FirstOrDefault(r => AssetCatalog.VersionOfFolder(r) == 0 && Path.GetFileName(r).StartsWith("角色动作素材_v7"));
            if (v7 == null) { Console.WriteLine("  (v7 pack not found next to the tests; skipped)"); return; }
            var baseRoot = AssetCatalog.FindAssetRoot(null, AppDomain.CurrentDomain.BaseDirectory);
            var cat = AssetCatalog.Load(baseRoot);
            Assert.True(cat.ApplyPatch(v7, AssetCatalog.ExtensionManifest) >= 16, "4 actions × 4 characters");
            foreach (var c in new[] { "claude", "codex", "deepseek", "gemini" })
            {
                var push = cat.GetAnimation(c, "push_icon");
                Assert.True(push.Loop && push.TargetPoint != null && push.FrameCount == 8, c + " push_icon loops, has hands");
                Assert.True(!cat.GetAnimation(c, "click_icon").Loop && cat.GetAnimation(c, "click_icon").TargetPoint != null, c + " click_icon once");
                Assert.True(cat.GetAnimation(c, "ask_permission").TargetPoint == null, c + " ask has no target point");
                Assert.True(cat.HasAnimation(c, "walk_left") && cat.HasAnimation(c, "place_icon"), c + " v4 walks kept, v7 added");
            }
        }
    }
}
