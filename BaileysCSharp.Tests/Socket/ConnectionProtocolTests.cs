using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Protocol-level helpers of the connection layer: stream errors, routing info, handler resolution order.</summary>
    public class ConnectionProtocolTests
    {
        private static BinaryNode StreamError(string? code, string? child)
        {
            var node = new BinaryNode("stream:error");
            if (code != null) node.attrs["code"] = code;
            if (child != null) node.content = new[] { new BinaryNode(child) };
            return node;
        }

        [Test]
        public void StreamError_ConflictWithoutTypeMapsToLoggedOut()
        {
            // WA Web treats every conflict type other than "replaced" as device_removed (see M8PartATests for the full table)
            var (reason, status) = BaseSocket.GetErrorCodeFromStreamError(StreamError(null, "conflict"));
            Assert.That(reason, Is.EqualTo("conflict"));
            Assert.That(status, Is.EqualTo((int)DisconnectReason.LoggedOut));
        }

        [Test]
        public void StreamError_CodeAttributeWins_AndRestartRequiredIsNamed()
        {
            var (reason, status) = BaseSocket.GetErrorCodeFromStreamError(StreamError("515", "whatever"));
            Assert.That(status, Is.EqualTo(515));
            Assert.That(reason, Is.EqualTo("restart required"));

            Assert.That(BaseSocket.GetErrorCodeFromStreamError(StreamError("401", null)).statusCode, Is.EqualTo(401));
        }

        [Test]
        public void StreamError_NoCodeAndNoConflictIsConnectionLost()
        {
            var (reason, status) = BaseSocket.GetErrorCodeFromStreamError(StreamError(null, null));
            Assert.That(reason, Is.EqualTo("unknown"));
            Assert.That(status, Is.EqualTo((int)DisconnectReason.ConnectionLost));
        }

        [Test]
        public void HandlerKeys_FollowBaileysResolutionOrder()
        {
            var node = new BinaryNode("iq") { attrs = { ["type"] = "set", ["id"] = "1" }, content = new[] { new BinaryNode("pair-device") } };

            Assert.That(BaseSocket.GetHandlerKeys(node), Is.EqualTo(new[]
            {
                "CB:iq,type:set,pair-device", "CB:iq,type:set", "CB:iq,type",
                "CB:iq,id:1,pair-device", "CB:iq,id:1", "CB:iq,id",
                "CB:iq,,pair-device",
                "CB:iq",
            }));
        }

        [Test]
        public void HandlerKeys_WithoutChildren_UseEmptyL2()
        {
            var node = new BinaryNode("success");
            Assert.That(BaseSocket.GetHandlerKeys(node), Is.EqualTo(new[] { "CB:success,,", "CB:success" }));
        }

        [Test]
        public void WebSocketUrl_AppendsRoutingInfoAsBase64Url()
        {
            byte[] routing = [0xfb, 0xff, 0xfe, 0x01];   // base64: +//+AQ== -> base64url: -__-AQ
            Assert.That(BaseSocket.BuildWebSocketUrl("wss://web.whatsapp.com/ws/chat", routing),
                Is.EqualTo("wss://web.whatsapp.com/ws/chat?ED=-__-AQ"));
            Assert.That(BaseSocket.BuildWebSocketUrl("wss://web.whatsapp.com/ws/chat", null), Is.EqualTo("wss://web.whatsapp.com/ws/chat"));
            Assert.That(BaseSocket.BuildWebSocketUrl("wss://h/p", []), Is.EqualTo("wss://h/p"));
        }

        [Test]
        public void IntroHeader_WithRoutingInfo_PrefixesTheNoiseHeader()
        {
            byte[] routing = [9, 8, 7];
            var header = NoiseHandler.BuildIntroHeader(routing);
            Assert.That(header, Is.EqualTo(new byte[] { (byte)'E', (byte)'D', 0, 1, 0, 0, 3, 9, 8, 7 }.Concat(Constants.NOISE_WA_HEADER).ToArray()));
            Assert.That(NoiseHandler.BuildIntroHeader(null), Is.EqualTo(Constants.NOISE_WA_HEADER));
        }

        [Test]
        public void FirstFrame_CarriesTheRoutingIntro_OnlyOnce()
        {
            byte[] routing = [1, 2, 3, 4, 5];
            var noise = new NoiseHandler(CryptoUtils.GenerateKeyPair(), new DefaultLogger { Level = LogLevel.Fatal }, routing);

            var first = noise.EncodeFrame([0xAA]);
            var second = noise.EncodeFrame([0xBB]);

            var intro = NoiseHandler.BuildIntroHeader(routing);
            Assert.That(first.Take(intro.Length), Is.EqualTo(intro));
            Assert.That(first.Skip(intro.Length), Is.EqualTo(new byte[] { 0, 0, 1, 0xAA }));
            Assert.That(second, Is.EqualTo(new byte[] { 0, 0, 1, 0xBB }));
        }
    }
}
