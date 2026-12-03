using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.Group;
using System.Text;
using System.Text.Json;

namespace BaileysCSharp.Tests.Auth
{
    /// <summary>Reading and writing the Baileys v7 on-disk shapes.</summary>
    public class BaileysCompatTests
    {
        [Test]
        public void Creds_BaileysFixture_RoundTripsInTheBaileysShape()
        {
            using var fx = TestFixtures.Copy("Auth/BaileysMultiFile");
            var original = AuthenticationCreds.Deserialize(File.ReadAllText(fx.PathTo("creds.json")))!;
            Assert.That(original.NoiseKey.Public, Has.Length.EqualTo(32));
            Assert.That(original.SignedPreKey.Signature, Has.Length.EqualTo(64));

            var json = AuthenticationCreds.Serialize(original);
            var again = AuthenticationCreds.Deserialize(json)!;

            Assert.That(again.NoiseKey.Private, Is.EqualTo(original.NoiseKey.Private));
            Assert.That(again.SignedIdentityKey.Public, Is.EqualTo(original.SignedIdentityKey.Public));
            Assert.That(again.SignedPreKey.KeyId, Is.EqualTo(original.SignedPreKey.KeyId));
            Assert.That(again.SignedPreKey.Signature, Is.EqualTo(original.SignedPreKey.Signature));
            Assert.That(again.RegistrationId, Is.EqualTo(original.RegistrationId));
            Assert.That(again.AdvSecretKey, Is.EqualTo(original.AdvSecretKey));
            Assert.That(again.NextPreKeyId, Is.EqualTo(original.NextPreKeyId));
            Assert.That(again.Me?.ID, Is.EqualTo(original.Me?.ID));

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.That(root.TryGetProperty("noiseKey", out var noise), Is.True);
            Assert.That(noise.GetProperty("private").GetProperty("type").GetString(), Is.EqualTo("Buffer"));
            var signed = root.GetProperty("signedPreKey");
            Assert.That(signed.TryGetProperty("keyPair", out _), Is.True, "nested signedPreKey");
            Assert.That(signed.TryGetProperty("keyId", out _), Is.True);
            Assert.That(signed.TryGetProperty("signature", out _), Is.True);
            foreach (var mobile in new[] { "deviceId", "phoneId", "identityId", "backupToken", "registration" })
                Assert.That(root.TryGetProperty(mobile, out _), Is.False, mobile);
        }

        [Test]
        public void Creds_LegacyShape_IsReadAndWrittenInTheBaileysShape()
        {
            using var fx = TestFixtures.Copy("Signal/CreateSession"); // flat signedPreKey, written by older versions
            var creds = AuthenticationCreds.Deserialize(File.ReadAllText(fx.PathTo("creds.json")))!;
            var json = AuthenticationCreds.Serialize(creds);

            using var doc = JsonDocument.Parse(json);
            Assert.That(doc.RootElement.GetProperty("signedPreKey").TryGetProperty("keyPair", out _), Is.True);
            Assert.That(AuthenticationCreds.Deserialize(json)!.SignedPreKey.Signature, Is.EqualTo(creds.SignedPreKey.Signature));
        }

        [Test]
        public async Task BaileysMultiFileFolder_IsReadByTheStore()
        {
            using var fx = TestFixtures.Copy("Auth/BaileysMultiFile");
            await using var state = await MultiFileAuthState.OpenAsync(fx.Root);

            Assert.That(await state.Keys.GetOneAsync(SignalKeyTypes.PreKey, "12"), Is.Not.Null);
            Assert.That(await state.Keys.GetOneAsync(SignalKeyTypes.Session, "27665245067.0"), Is.Not.Null);
            Assert.That(await state.Keys.GetOneAsync(SignalKeyTypes.SenderKey, "1203630@g.us::27665245067.0::0"), Is.Not.Null);
            Assert.That(await state.Keys.GetOneAsync(SignalKeyTypes.AppStateSyncVersion, "regular_high"), Is.Not.Null);
        }

        [Test]
        public async Task SenderKeyRecord_BaileysBytes_RoundTrip()
        {
            using var fx = TestFixtures.Copy("Auth/BaileysMultiFile");
            await using var state = await MultiFileAuthState.OpenAsync(fx.Root);
            var stored = (await state.Keys.GetOneAsync(SignalKeyTypes.SenderKey, "1203630@g.us::27665245067.0::0"))!;

            var record = SenderKeyRecord.Deserialize(stored);
            var rewritten = record.SerializeToBytes();

            var again = SenderKeyRecord.Deserialize(rewritten);
            Assert.That(again.GetLatestSenderKeyState()?.SenderKeyId, Is.EqualTo(record.GetLatestSenderKeyState()?.SenderKeyId));
            using var a = JsonDocument.Parse(stored);
            using var b = JsonDocument.Parse(rewritten);
            Assert.That(b.RootElement.ValueKind, Is.EqualTo(JsonValueKind.Array));
            Assert.That(b.RootElement.GetArrayLength(), Is.EqualTo(a.RootElement.GetArrayLength()));
        }

        [Test]
        public void LTHashState_ReadsLegacyBareStringValues()
        {
            var json = "{\"version\":3,\"hash\":\"AAAA\",\"indexValueMap\":{\"bWFj\":\"dmFsdWU=\",\"b3RoZXI=\":{\"valueMac\":\"dmFsdWUy\"}}}";
            var state = JsonSerializer.Deserialize<LTHashState>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.That(state.Version, Is.EqualTo(3));
            Assert.That(state.IndexValueMap["bWFj"].ValueMac, Is.EqualTo(Encoding.UTF8.GetBytes("value")));
            Assert.That(state.IndexValueMap["b3RoZXI="].ValueMac, Is.EqualTo(Encoding.UTF8.GetBytes("value2")));
        }
    }
}
