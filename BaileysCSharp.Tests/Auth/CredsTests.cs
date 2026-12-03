using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.LibSignal;
using System.Text.Json;

namespace BaileysCSharp.Tests.Auth
{
    public class CredsTests
    {
        [Test]
        public void InitAuthCreds_ProducesAConsistentFreshIdentity()
        {
            var creds = AuthenticationUtils.InitAuthCreds();

            Assert.That(creds.NoiseKey.Public, Has.Length.EqualTo(32));
            Assert.That(creds.NoiseKey.Private, Has.Length.EqualTo(32));
            Assert.That(creds.SignedIdentityKey.Public, Has.Length.EqualTo(32));
            Assert.That(creds.PairingEphemeralKeyPair.Public, Has.Length.EqualTo(32));
            Assert.That(creds.RegistrationId, Is.InRange(1, 0x3fff));
            Assert.That(Convert.FromBase64String(creds.AdvSecretKey), Has.Length.EqualTo(32));
            Assert.That(creds.NextPreKeyId, Is.EqualTo(1u));
            Assert.That(creds.FirstUnuploadedPreKeyId, Is.EqualTo(1u));
            Assert.That(creds.Registered, Is.False);
            Assert.That(creds.SignedPreKey.KeyId, Is.EqualTo(1u));

            // the signed pre key is signed by the identity key over its 33-byte prefixed public key
            Assert.That(Curve.VerifySignature(
                Curve.PrefixKey(creds.SignedIdentityKey.Public),
                Curve.PrefixKey(creds.SignedPreKey.Public),
                creds.SignedPreKey.Signature), Is.True);
        }

        [Test]
        public void InitAuthCreds_IsDifferentEveryTime()
        {
            var a = AuthenticationUtils.InitAuthCreds();
            var b = AuthenticationUtils.InitAuthCreds();
            Assert.That(a.NoiseKey.Public, Is.Not.EqualTo(b.NoiseKey.Public));
            Assert.That(a.SignedIdentityKey.Public, Is.Not.EqualTo(b.SignedIdentityKey.Public));
            Assert.That(a.AdvSecretKey, Is.Not.EqualTo(b.AdvSecretKey));
            Assert.That(a.IdentityId, Is.Not.EqualTo(b.IdentityId));
        }

        [Test]
        public void SerializeDeserialize_RoundTrips()
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Platform = "android";
            creds.MyAppStateKeyId = "AAAA";
            creds.AccountSyncCounter = 3;

            var restored = AuthenticationCreds.Deserialize(AuthenticationCreds.Serialize(creds))!;

            Assert.That(restored.NoiseKey.Private, Is.EqualTo(creds.NoiseKey.Private));
            Assert.That(restored.NoiseKey.Public, Is.EqualTo(creds.NoiseKey.Public));
            Assert.That(restored.PairingEphemeralKeyPair.Public, Is.EqualTo(creds.PairingEphemeralKeyPair.Public));
            Assert.That(restored.SignedIdentityKey.Private, Is.EqualTo(creds.SignedIdentityKey.Private));
            Assert.That(restored.SignedPreKey.KeyId, Is.EqualTo(creds.SignedPreKey.KeyId));
            Assert.That(restored.SignedPreKey.Private, Is.EqualTo(creds.SignedPreKey.Private));
            Assert.That(restored.SignedPreKey.Public, Is.EqualTo(creds.SignedPreKey.Public));
            Assert.That(restored.SignedPreKey.Signature, Is.EqualTo(creds.SignedPreKey.Signature));
            Assert.That(restored.RegistrationId, Is.EqualTo(creds.RegistrationId));
            Assert.That(restored.AdvSecretKey, Is.EqualTo(creds.AdvSecretKey));
            Assert.That(restored.IdentityId, Is.EqualTo(creds.IdentityId));
            Assert.That(restored.BackupToken, Is.EqualTo(creds.BackupToken));
            Assert.That(restored.DeviceId, Is.EqualTo(creds.DeviceId));
            Assert.That(restored.PhoneId, Is.EqualTo(creds.PhoneId));
            Assert.That(restored.Platform, Is.EqualTo("android"));
            Assert.That(restored.MyAppStateKeyId, Is.EqualTo("AAAA"));
            Assert.That(restored.AccountSyncCounter, Is.EqualTo(3));
            Assert.That(restored.NextPreKeyId, Is.EqualTo(creds.NextPreKeyId));
        }

        [Test]
        public void Serialize_UsesBaileysJsBufferEnvelope()
        {
            var json = AuthenticationCreds.Serialize(AuthenticationUtils.InitAuthCreds());
            using var doc = JsonDocument.Parse(json);
            var noisePublic = doc.RootElement.GetProperty("noiseKey").GetProperty("public");

            Assert.That(noisePublic.GetProperty("type").GetString(), Is.EqualTo("Buffer"));
            Assert.That(Convert.FromBase64String(noisePublic.GetProperty("data").GetString()!), Has.Length.EqualTo(32));
            Assert.That(doc.RootElement.TryGetProperty("registrationId", out _), Is.True);
            Assert.That(doc.RootElement.TryGetProperty("advSecretKey", out _), Is.True);
        }

        [Test]
        public void Deserialize_BaileysJsFixture_ConvertsNestedSignedPreKey()
        {
            // Baileys-JS shape: signedPreKey = { keyPair: { private, public }, signature, keyId }.
            using var fx = TestFixtures.Copy("Signal/CreateSession");
            var creds = AuthenticationCreds.Deserialize(File.ReadAllText(fx.PathTo("creds.json")))!;

            Assert.That(creds.SignedPreKey, Is.Not.Null);
            Assert.That(creds.SignedPreKey.Private, Has.Length.EqualTo(32));
            Assert.That(creds.SignedPreKey.Public, Has.Length.EqualTo(32));
            Assert.That(creds.SignedPreKey.Signature, Has.Length.EqualTo(64));
            Assert.That(creds.SignedPreKey.KeyId, Is.GreaterThan(0u));

            // must equal the keyPair.public stored in the JS-shaped file
            using var doc = JsonDocument.Parse(File.ReadAllText(fx.PathTo("creds.json")).TrimStart('﻿'));
            var expectedPublic = doc.RootElement.GetProperty("signedPreKey").GetProperty("keyPair").GetProperty("public").GetProperty("data").GetString();
            Assert.That(Convert.ToBase64String(creds.SignedPreKey.Public), Is.EqualTo(expectedPublic));
            Assert.That(creds.NoiseKey.Public, Has.Length.EqualTo(32));
            Assert.That(creds.SignedIdentityKey.Private, Has.Length.EqualTo(32));
            Assert.That(creds.RegistrationId, Is.GreaterThan(0));
        }

        [Test]
        public void Deserialize_BaileysJsFixture_SignedPreKeyIsSignedByTheIdentityKey()
        {
            using var fx = TestFixtures.Copy("Signal/CreateSession");
            var creds = AuthenticationCreds.Deserialize(File.ReadAllText(fx.PathTo("creds.json")))!;

            Assert.That(Curve.VerifySignature(
                Curve.PrefixKey(creds.SignedIdentityKey.Public),
                Curve.PrefixKey(creds.SignedPreKey.Public),
                creds.SignedPreKey.Signature), Is.True);
        }

        [Test]
        public void Deserialize_BaileysJsFixture_ReSerializesInFlatShapeAndStaysLoadable()
        {
            using var fx = TestFixtures.Copy("Signal/CreateSession");
            var creds = AuthenticationCreds.Deserialize(File.ReadAllText(fx.PathTo("creds.json")))!;
            creds.Me = null!; // see Serialize_CredsWithMeLackingId_DoesNotThrow

            var again = AuthenticationCreds.Deserialize(AuthenticationCreds.Serialize(creds))!;

            Assert.That(again.SignedPreKey.Private, Is.EqualTo(creds.SignedPreKey.Private));
            Assert.That(again.SignedPreKey.Signature, Is.EqualTo(creds.SignedPreKey.Signature));
            Assert.That(again.SignedPreKey.KeyId, Is.EqualTo(creds.SignedPreKey.KeyId));
        }

        [Test, Ignore("Known bug: ContactModel/ChatModel computed properties (IsGroup -> JidUtils.IsJidGroup(ID)) throw NullReferenceException when ID is null, so serializing creds whose 'me' has no ID fails.")]
        public void Serialize_CredsWithMeLackingId_DoesNotThrow()
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Me = new BaileysCSharp.Core.Types.Chats.ContactModel();
            Assert.That(() => { AuthenticationCreds.Serialize(creds); }, Throws.Nothing);
        }

        [Test, Ignore("Known bug: ContactModel has no JsonPropertyName attributes, so the lower-case Baileys-JS 'me' ({ id, lid, name }) is not mapped on Deserialize (me.ID stays null).")]
        public void Deserialize_BaileysJsFixture_MapsMeIdentity()
        {
            using var fx = TestFixtures.Copy("Signal/CreateSession");
            var creds = AuthenticationCreds.Deserialize(File.ReadAllText(fx.PathTo("creds.json")))!;
            Assert.That(creds.Me.ID, Is.EqualTo("27665245067:83@s.whatsapp.net"));
        }

        [Test]
        public void Deserialize_ToleratesLeadingByteOrderMark()
        {
            var json = "﻿" + AuthenticationCreds.Serialize(AuthenticationUtils.InitAuthCreds());
            Assert.That(AuthenticationCreds.Deserialize(json)!.NoiseKey.Public, Has.Length.EqualTo(32));
        }

        [Test]
        public void Deserialize_WithoutSignedPreKey_LeavesItNull()
        {
            var creds = AuthenticationCreds.Deserialize("{\"registrationId\": 12}")!;
            Assert.That(creds.RegistrationId, Is.EqualTo(12));
            Assert.That(creds.SignedPreKey, Is.Null);
        }

        [Test]
        public void CredsFiles_AreCopiedPerTest_NotSharedBetweenTests()
        {
            using var fx = TestFixtures.Copy("Signal/GroupEnc");
            var path = fx.PathTo("creds.json");
            var original = File.ReadAllText(path);
            File.WriteAllText(path, "{}");

            using var other = TestFixtures.Copy("Signal/GroupEnc");
            Assert.That(File.ReadAllText(other.PathTo("creds.json")), Is.EqualTo(original));
        }
    }
}
