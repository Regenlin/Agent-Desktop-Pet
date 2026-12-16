using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class AssetTests
    {
        private static AssetCatalog _cat;
        public static AssetCatalog Catalog
        {
            get
            {
                if (_cat == null)
                {
                    var root = AssetCatalog.FindAssetRoot(null, AppDomain.CurrentDomain.BaseDirectory);
                    Assert.True(root != null, "asset root 角色动作素材_v2 not found above " + AppDomain.CurrentDomain.BaseDirectory);
                    _cat = AssetCatalog.Load(root);
                }
                return _cat;
            }
        }

        private static readonly string[] CoreStates =
            { "idle_breathe", "idle_look", "idle_bounce", "working", "thinking", "walk_left", "walk_right", "icon_inspect", "icon_lean" };
        private static readonly string[] V4States =
            { "idle_sleep", "celebrate_self", "interact_cheer", "encourage_work", "interact_wave", "interact_highfive" };

        /// <summary>Every asset package next to the app (v2 and v4 on this machine).</summary>
        public static List<AssetCatalog> AllCatalogs()
        {
            var roots = AssetCatalog.FindAssetRoots(AppDomain.CurrentDomain.BaseDirectory);
            Assert.True(roots.Count > 0, "no 角色动作素材_vN folder found");
            return roots.Select(AssetCatalog.Load).ToList();
        }

        public static void TestEveryPackageHasFourCharactersAndTheStatesTheAppUses()
        {
            foreach (var c in AllCatalogs())
            {
                Assert.Equal(4, c.Characters.Count, "character count in " + c.Root);
                foreach (var id in new[] { "codex", "claude", "deepseek", "gemini" })
                {
                    Assert.True(c.Characters.ContainsKey(id), "missing character " + id);
                    var ch = c.Characters[id];
                    Assert.True(File.Exists(ch.BaseFront), "base_front of " + id);
                    foreach (var st in CoreStates) Assert.True(ch.AnimationConfigs.ContainsKey(st), id + " lacks " + st + " in " + c.Root);
                    if (c.Version >= 4) foreach (var st in V4States) Assert.True(ch.AnimationConfigs.ContainsKey(st), id + " lacks " + st);
                }
                Assert.Equal("idle_breathe,idle_look,idle_bounce", string.Join(",", c.IdleVariants), "shared idle variants");
            }
        }

        /// <summary>Frame counts and durations come from each animation.json: new 8-frame drawings and legacy 24×100 ms mix.</summary>
        public static void TestEveryAnimationMatchesItsOwnConfig()
        {
            foreach (var c in AllCatalogs())
            {
                var counts = new HashSet<int>();
                foreach (var ch in c.Characters.Values)
                {
                    foreach (var state in ch.AnimationConfigs.Keys)
                    {
                        var a = c.GetAnimation(ch.Id, state);
                        var json = Json.ParseObject(File.ReadAllText(ch.AnimationConfigs[state], System.Text.Encoding.UTF8));
                        int declared = (int)Json.Num(json, "frameCount", a.FrameCount);
                        Assert.Equal(declared, a.FrameCount, ch.Id + "/" + state + " frame count");
                        Assert.True(a.FrameCount > 0 && a.FrameDurationsMs.All(d => d > 0), ch.Id + "/" + state + " durations");
                        Assert.Equal(512, a.Width, "width");
                        Assert.True(a.FrameFiles.All(File.Exists), ch.Id + "/" + state + " frame files exist");
                        Assert.True(a.SpriteSheetFile != null && File.Exists(a.SpriteSheetFile), "spritesheet file " + a.SpriteSheetFile);
                        Assert.True(a.SheetColumns * a.SheetRows >= a.FrameCount, "sheet grid holds the frames");
                        bool legacy = a.SourceMethod == null || a.SourceMethod.Contains("legacy");
                        if (legacy)
                        {
                            Assert.Equal(24, a.FrameCount, ch.Id + "/" + state + " legacy frames");
                            Assert.True(a.FrameDurationsMs.All(d => d == 100), "legacy 100 ms");
                        }
                        else Assert.Equal(8, a.FrameCount, ch.Id + "/" + state + " redrawn keyframes");
                        counts.Add(a.FrameCount);
                    }
                }
                if (c.Version >= 4) Assert.True(counts.Contains(8) && counts.Contains(24), "v4 mixes 8- and 24-frame animations");
            }
        }
        public static void TestPivotUnitsAreNotMixed()
        {
            var c = Catalog;
            double px, py;
            c.CanvasPivotPixels(out px, out py);
            Assert.Near(0.5, c.CanvasPivotNormX, 1e-9, "manifest pivot is normalized");
            Assert.Near(256, px, 1e-9, "normalized->pixel x");
            Assert.Near(480, py, 1e-9, "normalized->pixel y");
            var a = c.GetAnimation("claude", "idle_breathe");
            Assert.Near(256, a.PivotX, 1e-9, "animation pivot is pixels x");
            Assert.Near(480, a.PivotY, 1e-9, "animation pivot is pixels y");
        }

        public static void TestIconAnchorsArePerCharacterAndWalkSpeedRead()
        {
            var c = Catalog;
            var rects = new HashSet<string>();
            foreach (var id in c.Characters.Keys)
            {
                foreach (var st in new[] { "icon_inspect", "icon_lean" })
                {
                    var a = c.GetAnimation(id, st);
                    Assert.True(a.IconAnchor != null && a.IconAnchor.Rect != null, id + "/" + st + " iconAnchor");
                    Assert.True(a.IconAnchor.Rect.Width > 0, "anchor width");
                    rects.Add(a.IconAnchor.Rect.ToString());
                }
                var walk = c.GetAnimation(id, "walk_left");
                Assert.Near(48, walk.RecommendedSpeedPxPerSec, 1e-9, "walk speed in 512px space");
            }
            Assert.True(rects.Count > 1, "icon anchors differ between characters/animations");
            // 48px/s in 512px space == 24px/s at 256px display width.
            Assert.Near(24, Placement.FrameToDisplay(48, 512, 256), 1e-9, "speed scaling");
        }

        public static void TestFindAssetRootWalksUp()
        {
            var root = AssetCatalog.FindAssetRoot(null, Path.Combine(Catalog.Root, "..", "app", "bin"));
            Assert.True(root != null && File.Exists(Path.Combine(root, "manifest.json")), "find from app/bin");
            Assert.Equal(Catalog.Root, AssetCatalog.FindAssetRoot(Catalog.Root, "C:\\"), "explicit path wins");
        }
    }

    public static class TimelineTests
    {
        private static readonly List<int> D = Enumerable.Repeat(100, 24).ToList();

        public static void TestFrameAtUsesElapsedTime()
        {
            Assert.Equal(0, AnimationTimeline.FrameAt(D, 0, true), "t=0");
            Assert.Equal(0, AnimationTimeline.FrameAt(D, 99, true), "t=99");
            Assert.Equal(1, AnimationTimeline.FrameAt(D, 100, true), "t=100");
            Assert.Equal(23, AnimationTimeline.FrameAt(D, 2399, true), "t=2399");
            Assert.Equal(0, AnimationTimeline.FrameAt(D, 2400, true), "loop wraps");
            Assert.Equal(23, AnimationTimeline.FrameAt(D, 99999, false), "non-loop holds last");
            // A stall (e.g. 730ms hitch) jumps to the right frame instead of drifting.
            Assert.Equal(7, AnimationTimeline.FrameAt(D, 730, true), "after hitch");
        }

        public static void TestLoopsCompleted()
        {
            Assert.Equal(0, AnimationTimeline.LoopsCompleted(D, 2399), "before one loop");
            Assert.Equal(1, AnimationTimeline.LoopsCompleted(D, 2400), "one loop");
            Assert.Equal(3, AnimationTimeline.LoopsCompleted(D, 7300), "three loops");
        }

        public static void TestVariableDurations()
        {
            var d = new List<int> { 50, 150, 100 };
            Assert.Equal(0, AnimationTimeline.FrameAt(d, 49, true), "a");
            Assert.Equal(1, AnimationTimeline.FrameAt(d, 50, true), "b");
            Assert.Equal(1, AnimationTimeline.FrameAt(d, 199, true), "c");
            Assert.Equal(2, AnimationTimeline.FrameAt(d, 200, true), "d");
        }
    }

    public static class IdleTests
    {
        public static void TestWeightedRotationUsesAllThreeAndAvoidsRepeats()
        {
            var s = new IdleScheduler(PetSettings.DefaultIdleWeights(), new Random(42));
            var counts = new Dictionary<string, int>();
            int repeats = 0; string last = null;
            const int N = 30000;
            for (int i = 0; i < N; i++)
            {
                var v = s.Next();
                int c; counts.TryGetValue(v, out c); counts[v] = c + 1;
                if (v == last) repeats++;
                last = v;
            }
            Assert.Equal(3, counts.Count, "all three idles used");
            Assert.True(counts["idle_breathe"] > counts["idle_bounce"] && counts["idle_bounce"] > counts["idle_look"], "weight order 70>18>12");
            // Pure weighted sampling repeats ~43% of the time (0.7²+0.12²+0.18²); the re-roll must cut that clearly.
            double repeatRate = repeats / (double)N;
            Assert.True(repeatRate < 0.25, "repeat rate reduced, got " + repeatRate);
        }

        public static void TestLoopCountBetweenOneAndThree()
        {
            var s = new IdleScheduler(PetSettings.DefaultIdleWeights(), new Random(1));
            var seen = new HashSet<int>();
            for (int i = 0; i < 300; i++) seen.Add(s.NextLoopCount());
            Assert.Equal("1,2,3", string.Join(",", seen.OrderBy(x => x)), "loop counts");
        }

        public static void TestZeroWeightIsNeverPicked()
        {
            var w = new Dictionary<string, double> { { "idle_breathe", 1 }, { "idle_look", 1 }, { "idle_bounce", 0 } };
            var s = new IdleScheduler(w, new Random(3));
            for (int i = 0; i < 1000; i++) Assert.True(s.Next() != "idle_bounce", "bounce disabled");
        }
    }

    public static class PlacementTests
    {
        public static void TestDefaultSlotsInsideWorkAreaAndDistinct()
        {
            var area = new IntRect(0, 0, 1920, 1032);
            var seen = new HashSet<string>();
            for (int i = 0; i < 12; i++)
            {
                var r = Placement.DefaultSlot(area, 256, 333, i);
                Assert.True(r.X >= area.X && r.Right <= area.Right && r.Y >= area.Y && r.Bottom <= area.Bottom, "slot " + i + " inside " + r);
                Assert.True(seen.Add(r.X + "," + r.Y), "slot " + i + " distinct");
            }
        }

        public static void TestClampAndMultiMonitor()
        {
            var left = new IntRect(-1920, 0, 1920, 1040);
            var main = new IntRect(0, 0, 2560, 1400);
            var areas = new List<IntRect> { main, left };
            var r = Placement.Clamp(new IntRect(2500, 1300, 256, 333), main);
            Assert.Equal(2560 - 256, r.X, "clamped x");
            Assert.Equal(1400 - 333, r.Y, "clamped y");
            Assert.True(Placement.FindArea(new IntRect(-800, 300, 256, 333), areas) == left, "found on left monitor");
            Assert.True(Placement.FindArea(new IntRect(5000, 300, 256, 333), areas) == null, "off all monitors");
        }
    }

    public static class SettingsTests
    {
        private static string TempFile()
        {
            var dir = Path.Combine(Path.GetTempPath(), "agentpet-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }

        public static void TestRoundTrip()
        {
            var path = TempFile();
            var s = PetSettings.CreateDefault();
            s.Positions["codex#0"] = new SavedPosition { X = -1200, Y = 640 };
            s.IdleMode = "idle_look";
            s.DisplaySize = 320;
            s.Rules[0].Enabled = false;
            SettingsStore.Save(path, s);
            var text = File.ReadAllText(path);
            Assert.True(text.Contains("\r\n  \"DisplaySize\": 320"), "pretty printed");
            var l = SettingsStore.Load(path);
            Assert.Equal(-1200, l.Positions["codex#0"].X, "pos x");
            Assert.Equal("idle_look", l.IdleMode, "idle mode");
            Assert.Equal(320, l.DisplaySize, "size");
            Assert.Equal(false, l.Rules[0].Enabled, "rule disabled persisted");
            Assert.Equal(s.Rules.Count, l.Rules.Count, "rules count");
            Assert.Equal("\\WindowsApps\\Claude_", l.Rules[0].PathContains[0], "backslashes survive");
            // Save twice to exercise File.Replace.
            SettingsStore.Save(path, l);
            Assert.Equal(320, SettingsStore.Load(path).DisplaySize, "second save");
        }

        public static void TestCorruptFileFallsBackToDefaults()
        {
            var path = TempFile();
            File.WriteAllText(path, "{ not json");
            var s = SettingsStore.Load(path);
            Assert.Equal(256, s.DisplaySize, "default size");
            Assert.True(File.Exists(path + ".corrupt"), "corrupt copy kept");
        }

        public static void TestPartialFileIsNormalized()
        {
            var path = TempFile();
            File.WriteAllText(path, "{\"DisplaySize\": 5, \"IdleMode\": \"idle_bounce\"}");
            var s = SettingsStore.Load(path);
            Assert.Equal(256, s.DisplaySize, "invalid size reset");
            Assert.Equal("idle_bounce", s.IdleMode, "kept valid value");
            Assert.True(s.Rules.Count >= 4, "default rules filled");
            Assert.Equal("codex", s.CharacterMap["codex"], "map filled");
            Assert.Near(0.2, s.InteractionProbability, 1e-9, "20% default");
            Assert.Equal(60, s.PairCooldownSeconds, "60s cooldown default");
        }
    }
}
