using BaileysCSharp.Core.Utils;

namespace BaileysCSharp.Tests.Utils
{
    public class UnifiedSessionTests
    {
        private const long Day = 86_400_000L;
        private const long Week = 7 * Day;

        [TestCase(0L, "259200000")]
        [TestCase(4 * Day, "0")]                       // 4 days + 3 days = 1 week
        [TestCase(4 * Day - 1, "604799999")]
        [TestCase(1_700_000_000_000L, null)]
        public void GetId_IsNowPlus3DaysModuloOneWeek(long nowMs, string? expected)
        {
            var id = UnifiedSession.GetId(nowMs);
            Assert.That(id, Is.EqualTo(expected ?? ((nowMs + 3 * Day) % Week).ToString()));
            Assert.That(long.Parse(id), Is.InRange(0, Week - 1));
        }

        [Test]
        public void BuildNode_HasTheUpstreamShape()
        {
            var node = UnifiedSession.BuildNode("123");

            Assert.That(node.tag, Is.EqualTo("ib"));
            Assert.That(node.attrs, Is.Empty);
            var child = ((Core.WABinary.BinaryNode[])node.content!).Single();
            Assert.That(child.tag, Is.EqualTo("unified_session"));
            Assert.That(child.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["id"] = "123" }));
        }
    }
}
