using AgentPet.Core;

namespace AgentPet.Tests
{
    public static class StatusBubbleTests
    {
        public static void TestWorkingAndThinkingHaveLastingBubbles()
        {
            Assert.Equal("敲代码中…", StatusBubbles.Lasting(PetStatus.Working), "working");
            Assert.Equal("思考中…", StatusBubbles.Lasting(PetStatus.Thinking), "thinking");
            Assert.Equal("等你确认", StatusBubbles.Lasting(PetStatus.Waiting), "waiting");
        }

        public static void TestIdleHasNoStatusBubble()
        {
            Assert.True(StatusBubbles.Lasting(PetStatus.Running) == null, "idle shows nothing");
        }
    }
}
