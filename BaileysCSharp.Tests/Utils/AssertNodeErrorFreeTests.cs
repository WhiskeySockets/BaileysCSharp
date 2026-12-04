using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Baileys assertNodeErrorFree (WABinary/generic-utils.ts), applied to every query response.</summary>
    public class AssertNodeErrorFreeTests
    {
        [Test]
        public void NodeWithoutErrorChild_DoesNotThrow()
        {
            var node = new BinaryNode("iq", new BinaryNode("result"));
            Assert.DoesNotThrow(() => AssertNodeErrorFree(node));
            Assert.DoesNotThrow(() => AssertNodeErrorFree(new BinaryNode("iq")));
            Assert.DoesNotThrow(() => AssertNodeErrorFree(null));
        }

        [Test]
        public void ErrorChild_ThrowsBoomWithTextAndCode()
        {
            var error = new BinaryNode("error") { attrs = { ["code"] = "401", ["text"] = "not-authorized" } };
            var node = new BinaryNode("iq", error);

            var boom = Assert.Throws<Boom>(() => AssertNodeErrorFree(node))!;
            Assert.That(boom.Message, Is.EqualTo("not-authorized"));
            Assert.That(boom.Data.StatusCode, Is.EqualTo(500));
            Assert.That(boom.Data.Data["code"], Is.EqualTo("401"));
        }

        [Test]
        public void ErrorChild_WithoutText_UsesUnknownError_AndWithoutCodeZero()
        {
            var node = new BinaryNode("iq", new BinaryNode("error"));
            var boom = Assert.Throws<Boom>(() => AssertNodeErrorFree(node))!;
            Assert.That(boom.Message, Is.EqualTo("Unknown error"));
            Assert.That(boom.Data.StatusCode, Is.EqualTo(500));
        }

        [Test]
        public void ErrorChild_IsFoundAmongOtherChildren()
        {
            var node = new BinaryNode("iq", new BinaryNode("a"), new BinaryNode("error") { attrs = { ["code"] = "500", ["text"] = "internal-server-error" } });
            Assert.Throws<Boom>(() => AssertNodeErrorFree(node));
        }
    }
}
