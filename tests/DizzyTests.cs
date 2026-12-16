using System;
using System.IO;
using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class DizzyTests
    {
        public static void TestShakingMakesHerDizzyAndItWearsOff()
        {
            var m = new DizzyMeter();
            for (int i = 0; i < 60; i++) m.Update(900, 16);   // ordinary carrying
            Assert.True(!m.Dizzy && m.Level == 0, "calm carrying never makes her dizzy");
            int ticks = 0;
            while (!m.Dizzy && ticks < 200) { m.Update(3500, 16); ticks++; }
            Assert.True(m.Dizzy, "hard shaking makes her dizzy");
            Assert.True(ticks * 16 < 700, "within about half a second of hard shaking: " + ticks * 16 + " ms");
            for (int i = 0; i < 30; i++) m.Update(0, 16);
            Assert.True(m.Dizzy, "stays dizzy for a moment after the shaking stops");
            for (int i = 0; i < 300; i++) m.Update(0, 16);
            Assert.True(!m.Dizzy, "wears off while held still");
            m.Update(3500, 16); m.Reset();
            Assert.True(!m.Dizzy && m.Level == 0, "reset on pick-up");
        }

        public static void TestALongStallDoesNotCountAsShaking()
        {
            var m = new DizzyMeter();
            m.Update(3500, 5000);   // one giant tick (window was frozen)
            Assert.True(!m.Dizzy, "a single long tick is capped");
        }

        public static void TestSwirlEyesFitEachCharactersFrame()
        {
            var root = AssetCatalog.FindAssetRoot(null, AppDomain.CurrentDomain.BaseDirectory);
            var cat = AssetCatalog.Load(root);
            cat.ApplyPatch(AssetCatalog.FindAddonRoot("角色拖拽反馈_", Path.GetDirectoryName(root)));
            foreach (var id in new[] { "deepseek", "claude", "codex", "gemini" })
            {
                var f = DizzyFaces.For(id);
                Assert.True(f != null, id + " has measured eyes");
                var hold = cat.GetAnimation(id, DragSequence.Hold);
                Assert.True(f.Frame < hold.FrameCount, id + " frame exists");
                Assert.True(f.LX < f.RX && Math.Abs(f.LY - f.RY) < 10 && f.RX - f.LX > 2 * f.R, id + " two eyes side by side, not overlapping");
                Assert.True(f.LY > 120 && f.LY < 300 && f.LX > 150 && f.RX < 360, id + " on the face area");
                using (var bmp = new System.Drawing.Bitmap(hold.FrameFiles[f.Frame]))
                {
                    // Eye centres are on the drawn character, not transparent background.
                    Assert.True(bmp.GetPixel(f.LX, f.LY).A > 200 && bmp.GetPixel(f.RX, f.RY).A > 200, id + " eyes on opaque pixels");
                }
            }
        }
    }
}

namespace AgentPet.Tests
{
    /// <summary>Regression: the dizzy change made every ordinary frame fall back to the still picture ("立定").</summary>
    public static class FramePickTests
    {
        public static void TestOrdinaryAnimationsKeepPlaying()
        {
            for (int i = 0; i < 8; i++)
                Assert.Equal(i, AgentPet.Core.FramePick.Choose(false, 8, i, -1), "frame " + i + " of a normal animation is drawn, not the still");
        }

        public static void TestStillOnlyForErrorOrDecoding()
        {
            Assert.Equal(-1, AgentPet.Core.FramePick.Choose(true, 8, 3, -1), "error pose");
            Assert.Equal(-1, AgentPet.Core.FramePick.Choose(false, 0, 3, -1), "still decoding");
            Assert.Equal(1, AgentPet.Core.FramePick.Choose(false, 4, 3, 1), "dizzy holds the measured frame");
            Assert.Equal(7, AgentPet.Core.FramePick.Choose(false, 8, 30, -1), "clamped");
        }
    }
}
