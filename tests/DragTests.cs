using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    /// <summary>Pick-up animations (角色拖拽反馈_v2 add-on): loading, per-character timing, sequence, sway.</summary>
    public static class DragTests
    {
        private static readonly string[] States = { DragSequence.Start, DragSequence.Hold, DragSequence.Release };

        private static AssetCatalog WithAddon(out string addon)
        {
            var root = AssetCatalog.FindAssetRoot(null, AppDomain.CurrentDomain.BaseDirectory);
            var cat = AssetCatalog.Load(root);
            addon = AssetCatalog.FindAddonRoot("角色拖拽反馈_", Path.GetDirectoryName(root));
            Assert.True(addon != null, "角色拖拽反馈_vN not found next to " + root);
            Assert.True(addon.EndsWith("_v2"), "newest add-on is v2: " + addon);
            Assert.Equal(12, cat.ApplyPatch(addon), "3 drag animations × 4 characters");
            return cat;
        }

        public static void TestEveryCharacterGetsAllThreePhasesFromTheAddon()
        {
            string addon;
            var cat = WithAddon(out addon);
            foreach (var id in new[] { "deepseek", "claude", "codex", "gemini" })
                foreach (var st in States)
                {
                    Assert.True(cat.HasAnimation(id, st), id + " has " + st);
                    var a = cat.GetAnimation(id, st);
                    Assert.True(a.Directory.StartsWith(addon, StringComparison.OrdinalIgnoreCase), "read in place from the add-on, base pack untouched");
                    Assert.True(a.FrameFiles.All(File.Exists), id + "/" + st + " frames exist");
                    Assert.Equal(st == DragSequence.Hold ? 4 : 2, a.FrameCount, id + "/" + st + " frame count");
                    Assert.True(a.Loop == (st == DragSequence.Hold), st + " loops only while held");
                }
        }

        public static void TestHoldTimingAndPersonalityComeFromEachConfig()
        {
            string addon;
            var cat = WithAddon(out addon);
            var expect = new Dictionary<string, int> { { "deepseek", 140 }, { "claude", 180 }, { "codex", 220 }, { "gemini", 90 } };
            var swing = new Dictionary<string, double>();
            foreach (var kv in expect)
            {
                var hold = cat.GetAnimation(kv.Key, DragSequence.Hold);
                Assert.True(hold.FrameDurationsMs.All(d => d == kv.Value), kv.Key + " hold frames " + kv.Value + " ms, not one hardcoded value");
                if (hold.Personality != null) swing[kv.Key] = hold.Personality.MaxSwing;
            }
            Assert.True(swing.ContainsKey("claude") && swing.ContainsKey("codex") && swing.ContainsKey("gemini"), "redrawn characters carry a personality");
            Assert.True(swing["gemini"] > swing["claude"] && swing["claude"] > swing["codex"], "Gemini wild, Claude small, GPT gentlest");
        }

        public static void TestBasePackIsNotChangedByLoadingTheAddon()
        {
            var root = AssetCatalog.FindAssetRoot(null, AppDomain.CurrentDomain.BaseDirectory);
            var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length;
            string addon;
            WithAddon(out addon);
            Assert.Equal(before, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length, "no files copied into the base pack");
            var plain = AssetCatalog.Load(root);
            Assert.True(!plain.HasAnimation("claude", DragSequence.Hold), "base pack alone has no drag animations");
        }

        private static DragSequence Seq(int start, int hold, int release)
        {
            return new DragSequence(s => s == DragSequence.Start ? start : s == DragSequence.Hold ? hold : s == DragSequence.Release ? release : -1);
        }

        private static string At(DragSequence d, long t) { long s; bool l; return d.StateAt(t, out s, out l); }

        public static void TestStartOnceThenHoldLoopsThenReleaseOnce()
        {
            var d = Seq(260, 720, 320);
            Assert.True(At(d, 0) == null, "nothing before pick-up");
            d.PickUp(1000);
            Assert.Equal("drag_start", At(d, 1100), "pick-up plays once");
            long s; bool loop;
            Assert.Equal("drag_hold", d.StateAt(1300, out s, out loop), "then hold");
            Assert.True(loop && s == 1260, "hold loops from the end of start");
            Assert.Equal("drag_hold", At(d, 60000), "held for a minute: still holding");
            d.LetGo(60000);
            Assert.Equal("drag_release", At(d, 60100), "release once");
            Assert.True(At(d, 60400) == null && !d.Active, "then back to the pet's own state");
        }

        public static void TestQuickDropAndMissingPhases()
        {
            var d = Seq(260, 720, 320);
            d.PickUp(0);
            d.LetGo(100);   // dropped during drag_start
            Assert.Equal("drag_release", At(d, 150), "goes straight to release");
            var noRelease = Seq(260, 720, -1);
            noRelease.PickUp(0); noRelease.LetGo(1000);
            Assert.True(At(noRelease, 1001) == null && !noRelease.Active, "no release animation: done at once");
            var none = Seq(-1, -1, -1);
            none.PickUp(0);
            Assert.True(At(none, 10) == null, "character without drag animations: nothing overrides");
            var c = Seq(260, 720, 320);
            c.PickUp(0); c.Cancel();
            Assert.True(!c.Active && At(c, 10) == null, "cancel clears everything");
        }

        public static void TestSwayFollowsCursorWithinEachCharactersLimit()
        {
            var calm = new DragPersonality { MaxSwing = 3, Sensitivity = 2 };
            var wild = new DragPersonality { MaxSwing = 14, Sensitivity = 9 };
            var a = new DragSwing(); var b = new DragSwing();
            for (int i = 0; i < 30; i++) { a.Update(calm, 3000, 16, 256); b.Update(wild, 3000, 16, 256); }
            Assert.True(a.Angle > 0 && a.Angle <= 3 + 1e-9, "moving right: body lags left, capped at 3°: " + a.Angle);
            Assert.True(b.Angle > a.Angle && b.Angle <= 14 + 1e-9, "wild one swings further: " + b.Angle);
            for (int i = 0; i < 30; i++) b.Update(wild, -3000, 16, 256);
            Assert.True(b.Angle < 0, "moving left: the other way");
            for (int i = 0; i < 60; i++) b.Update(wild, 0, 16, 256);
            Assert.Equal(0.0, b.Angle, "cursor rests: settles upright");
            var none = new DragSwing();
            none.Update(null, 5000, 16, 256);
            Assert.Equal(0.0, none.Angle, "no personality: no extra sway");
        }

        public static void TestSwayIsTheSameAtEveryDisplaySize()
        {
            var p = new DragPersonality { MaxSwing = 14, Sensitivity = 9 };
            var small = new DragSwing(); var big = new DragSwing();
            small.Update(p, 400, 1000, 256);
            big.Update(p, 800, 1000, 512);
            Assert.Near(small.Angle, big.Angle, 1e-9, "speed is compared at 256 px");
        }
    }
}
