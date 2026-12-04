using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Tests.Utils
{
    public class ServerPropsTests
    {
        [Test]
        public void PropsQuery_WithoutHash_OmitsHashAttr()
        {
            foreach (var hash in new string?[] { null, "" })
            {
                var iq = ServerProps.BuildPropsQuery(hash);
                Assert.That(iq.tag, Is.EqualTo("iq"));
                Assert.That(iq.attrs["to"], Is.EqualTo("@s.whatsapp.net"));
                Assert.That(iq.attrs["xmlns"], Is.EqualTo("abt"));
                Assert.That(iq.attrs["type"], Is.EqualTo("get"));
                var props = ((BinaryNode[])iq.content)[0];
                Assert.That(props.tag, Is.EqualTo("props"));
                Assert.That(props.attrs["protocol"], Is.EqualTo("1"));
                Assert.That(props.attrs.ContainsKey("hash"), Is.False);
            }
        }

        [Test]
        public void PropsQuery_WithHash_IncludesHashAttr()
        {
            var props = ((BinaryNode[])ServerProps.BuildPropsQuery("abc123").content)[0];
            Assert.That(props.attrs["protocol"], Is.EqualTo("1"));
            Assert.That(props.attrs["hash"], Is.EqualTo("abc123"));
        }

        [Test]
        public void Apply_ParsesFlagsByIdAndName()
        {
            var sp = new ServerProps();
            sp.Apply(new Dictionary<string, string>
            {
                ["10518"] = "true",
                ["profile_scraping_privacy_token_in_photo_iq"] = "1",
                ["14303"] = "false",
            });
            Assert.That(sp.PrivacyTokenOn1to1, Is.True);
            Assert.That(sp.ProfilePicPrivacyToken, Is.True);
            Assert.That(sp.LidTrustedTokenIssueToLid, Is.False);
        }

        [Test]
        public void Apply_IdTakesPrecedence_AndMissingLeavesUnchanged()
        {
            var sp = new ServerProps { LidTrustedTokenIssueToLid = true };
            sp.Apply(new Dictionary<string, string>
            {
                ["10518"] = "0",
                ["privacy_token_sending_on_all_1_on_1_messages"] = "true",
            });
            Assert.That(sp.PrivacyTokenOn1to1, Is.False);
            Assert.That(sp.ProfilePicPrivacyToken, Is.False);
            Assert.That(sp.LidTrustedTokenIssueToLid, Is.True);
        }
    }
}
