using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>Shape of the retry receipt sent for an undecryptable message (messages-recv.ts sendRetryRequest) and the key bundle parsing of incoming retry receipts.</summary>
    public class RetryReceiptTests
    {
        private static BinaryNode Message(params (string key, string value)[] extra)
        {
            var node = new BinaryNode("message") { attrs = { ["id"] = "MSG1", ["from"] = "123@s.whatsapp.net", ["t"] = "1700000000", ["type"] = "text" } };
            foreach (var (k, v) in extra) node.attrs[k] = v;
            return node;
        }

        [Test]
        public void FirstRetry_HasRetryAndRegistrationOnly()
        {
            var receipt = RetryReceipt.Build(Message(), 1, 0x01020304);

            Assert.That(receipt.tag, Is.EqualTo("receipt"));
            Assert.That(receipt.attrs, Is.EquivalentTo(new Dictionary<string, string> { ["id"] = "MSG1", ["type"] = "retry", ["to"] = "123@s.whatsapp.net" }));

            var children = (BinaryNode[])receipt.content;
            Assert.That(children.Select(c => c.tag), Is.EqualTo(new[] { "retry", "registration" }));
            Assert.That(children[0].attrs, Is.EquivalentTo(new Dictionary<string, string>
            {
                ["count"] = "1", ["id"] = "MSG1", ["t"] = "1700000000", ["v"] = "1", ["error"] = "0",
            }));
            Assert.That(children[1].content, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        }

        [Test]
        public void ParticipantAndRecipient_AreCopiedToTheReceipt()
        {
            var receipt = RetryReceipt.Build(Message(("participant", "9:3@s.whatsapp.net"), ("recipient", "7@s.whatsapp.net")), 2, 5);
            Assert.That(receipt.attrs["participant"], Is.EqualTo("9:3@s.whatsapp.net"));
            Assert.That(receipt.attrs["recipient"], Is.EqualTo("7@s.whatsapp.net"));

            var plain = RetryReceipt.Build(Message(), 2, 5);
            Assert.That(plain.attrs.ContainsKey("participant"), Is.False);
            Assert.That(plain.attrs.ContainsKey("recipient"), Is.False);
        }

        [Test]
        public void KeysChild_HasTypeIdentityKeySkeyAndDeviceIdentity_InThatOrder()
        {
            var receipt = RetryReceipt.Build(Message(), 2, 5);
            var identity = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
            var preKey = new KeyPair { Public = Enumerable.Repeat((byte)7, 32).ToArray(), Private = new byte[32] };
            var signed = new SignedPreKey { KeyId = 0x010203, Public = Enumerable.Repeat((byte)8, 32).ToArray(), Private = new byte[32], Signature = new byte[64] };
            byte[] deviceIdentity = [0xAA, 0xBB];

            RetryReceipt.AddKeys(receipt, identity, new KeyValuePair<string, KeyPair>("77", preKey), signed, deviceIdentity);

            var children = (BinaryNode[])receipt.content;
            Assert.That(children.Select(c => c.tag), Is.EqualTo(new[] { "retry", "registration", "keys" }));

            var keys = children[2];
            var keyChildren = (BinaryNode[])keys.content;
            Assert.That(keyChildren.Select(c => c.tag), Is.EqualTo(new[] { "type", "identity", "key", "skey", "device-identity" }));
            Assert.That(GetBinaryNodeChildBuffer(keys, "type"), Is.EqualTo(Constants.KEY_BUNDLE_TYPE));
            // the identity is our signed identity PUBLIC key, not the bundle type
            Assert.That(GetBinaryNodeChildBuffer(keys, "identity"), Is.EqualTo(identity));
            Assert.That(GetBinaryNodeChildBuffer(keys, "device-identity"), Is.EqualTo(deviceIdentity));

            var key = GetBinaryNodeChild(keys, "key")!;
            Assert.That(GetBinaryNodeChildBuffer(key, "id"), Is.EqualTo(new byte[] { 0, 0, 77 }));
            Assert.That(GetBinaryNodeChildBuffer(key, "value"), Is.EqualTo(preKey.Public));

            var skey = GetBinaryNodeChild(keys, "skey")!;
            Assert.That(GetBinaryNodeChildBuffer(skey, "id"), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(GetBinaryNodeChildBuffer(skey, "value"), Is.EqualTo(signed.Public));
            Assert.That(GetBinaryNodeChildBuffer(skey, "signature"), Is.EqualTo(signed.Signature));
        }

        [Test]
        public void ReceiptSurvivesEncodeAndDecode()
        {
            var receipt = RetryReceipt.Build(Message(("participant", "9:3@s.whatsapp.net")), 3, 4321);
            RetryReceipt.AddKeys(receipt, new byte[32], new KeyValuePair<string, KeyPair>("5", new KeyPair { Public = new byte[32], Private = new byte[32] }),
                new SignedPreKey { KeyId = 1, Public = new byte[32], Private = new byte[32], Signature = new byte[64] }, [1]);

            var decoded = BufferReader.DecodeDecompressedBinaryNode(BufferWriter.EncodeBinaryNode(receipt).ToByteArray());

            Assert.That(decoded.attrs["type"], Is.EqualTo("retry"));
            Assert.That(GetBinaryNodeChild(decoded, "retry")!.attrs["count"], Is.EqualTo("3"));
            Assert.That(GetBinaryNodeChild(decoded, "keys"), Is.Not.Null);
        }

        #region extractE2ESessionFromRetryReceipt

        private static BinaryNode IncomingRetryReceipt(bool withPreKey = true)
        {
            var keys = new List<BinaryNode>
            {
                new BinaryNode("type", Constants.KEY_BUNDLE_TYPE),
                new BinaryNode("identity", Enumerable.Repeat((byte)1, 32).ToArray()),
                new BinaryNode("skey", new BinaryNode("id", new byte[] { 0, 0, 9 }), new BinaryNode("value", Enumerable.Repeat((byte)2, 32).ToArray()), new BinaryNode("signature", new byte[64])),
            };
            if (withPreKey)
            {
                keys.Add(new BinaryNode("key", new BinaryNode("id", new byte[] { 0, 1, 0 }), new BinaryNode("value", Enumerable.Repeat((byte)3, 32).ToArray())));
            }
            return new BinaryNode("receipt",
                new BinaryNode("retry") { attrs = { ["count"] = "2" } },
                new BinaryNode("registration", new byte[] { 0, 0, 1, 0 }),
                new BinaryNode("keys", keys.ToArray()));
        }

        [Test]
        public void ExtractE2ESession_ParsesAValidBundle()
        {
            var session = SignalUtils.ExtractE2ESessionFromRetryReceipt(IncomingRetryReceipt())!;

            Assert.That(session.RegistrationId, Is.EqualTo(256u));
            Assert.That(session.IdentityKey, Has.Length.EqualTo(33));
            Assert.That(session.SignedPreKey.KeyId, Is.EqualTo(9u));
            Assert.That(session.SignedPreKey.Public, Has.Length.EqualTo(33));
            Assert.That(session.PreKey.KeyId, Is.EqualTo(256u));
        }

        [Test]
        public void ExtractE2ESession_PreKeyIsOptional()
        {
            var session = SignalUtils.ExtractE2ESessionFromRetryReceipt(IncomingRetryReceipt(withPreKey: false))!;
            Assert.That(session, Is.Not.Null);
            Assert.That(session.PreKey, Is.Null);
        }

        [Test]
        public void ExtractE2ESession_RejectsMissingOrMalformedParts()
        {
            Assert.That(SignalUtils.ExtractE2ESessionFromRetryReceipt(new BinaryNode("receipt")), Is.Null);

            var noRegistration = IncomingRetryReceipt();
            noRegistration.content = ((BinaryNode[])noRegistration.content).Where(c => c.tag != "registration").ToArray();
            Assert.That(SignalUtils.ExtractE2ESessionFromRetryReceipt(noRegistration), Is.Null);

            var wrongType = IncomingRetryReceipt();
            ((BinaryNode[])((BinaryNode[])wrongType.content).Single(c => c.tag == "keys").content).Single(c => c.tag == "type").content = new byte[] { 9 };
            Assert.That(SignalUtils.ExtractE2ESessionFromRetryReceipt(wrongType), Is.Null);

            var shortIdentity = IncomingRetryReceipt();
            ((BinaryNode[])((BinaryNode[])shortIdentity.content).Single(c => c.tag == "keys").content).Single(c => c.tag == "identity").content = new byte[31];
            Assert.That(SignalUtils.ExtractE2ESessionFromRetryReceipt(shortIdentity), Is.Null);
        }

        #endregion
    }
}
