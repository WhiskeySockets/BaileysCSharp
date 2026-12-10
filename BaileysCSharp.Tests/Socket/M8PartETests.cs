using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Signal;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Proto;
using static Proto.Message.Types;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part E (message secrets): the byte-level crypto against Baileys' known-answer vectors, the message secret store (keys, LID/PN alternates,
    /// retention, deletes on revoke and sync actions), addon decryption through the store and the getMessage fallback, the receive path events,
    /// Meta AI msmsg replies and the reporting token helpers.
    /// </summary>
    public class M8PartETests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };
        private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string PeerPn = "27123456789@s.whatsapp.net";
        private const string PeerLid = "150641817182376@lid";
        private const string Group = "120363000000000001@g.us";
        private const string Bot = "867051314767696@bot";

        private static byte[] Secret(byte seed = 1) => Enumerable.Range(0, 32).Select(i => (byte)(seed + i)).ToArray();
        private static byte[] Iv(byte seed = 7) => Enumerable.Repeat(seed, 12).ToArray();
        private static Message WithSecret(byte seed = 1, string text = "hi", uint expiration = 0) => new()
        {
            ExtendedTextMessage = new ExtendedTextMessage { Text = text, ContextInfo = expiration > 0 ? new ContextInfo { Expiration = expiration } : null },
            MessageContextInfo = new MessageContextInfo { MessageSecret = ByteString.CopyFrom(Secret(seed)) },
        };

        // ================================================================== 1. crypto vectors

        private static JsonElement Kat()
        {
            var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "message-secret-kat.json");
            return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
        }

        private static byte[] H(JsonElement e, string name) => Convert.FromHexString(e.GetProperty(name).GetString()!);

        [Test]
        public void Crypto_MatchesTheAddonKnownAnswerVectors()
        {
            var vectors = Kat().GetProperty("addon").EnumerateArray().ToList();
            Assert.That(vectors, Has.Count.EqualTo(10));
            foreach (var v in vectors)
            {
                var name = v.GetProperty("name").GetString()!;
                var useCase = v.GetProperty("useCase").GetString()!;
                var stanza = v.GetProperty("stanzaId").GetString()!;
                var pair = new AddonJidPair(v.GetProperty("originalSender").GetString()!, v.GetProperty("addonSender").GetString()!);
                var secret = H(v, "secret");

                Assert.That(MessageSecretCrypto.DeriveAddonKey(secret, stanza, pair.OriginalSender, pair.AddonSender, useCase), Is.EqualTo(H(v, "key")), name);
                Assert.That(MessageSecretCrypto.EncryptAddon(H(v, "plaintext"), secret, H(v, "iv"), stanza, pair, useCase), Is.EqualTo(H(v, "ciphertext")), name);
                var decrypted = MessageSecretCrypto.DecryptAddon(H(v, "ciphertext"), H(v, "iv"), secret, stanza, [pair], useCase);
                Assert.That(decrypted.Plaintext, Is.EqualTo(H(v, "plaintext")), name);
                Assert.That(decrypted.Index, Is.EqualTo(0), name);
            }
        }

        [Test]
        public void Crypto_MatchesTheBotKnownAnswerVectors()
        {
            foreach (var v in Kat().GetProperty("bot").EnumerateArray())
            {
                var name = v.GetProperty("name").GetString()!;
                var candidate = new BotMessageCandidate(v.GetProperty("msgId").GetString()!, v.GetProperty("targetSender").GetString()!, v.GetProperty("botJid").GetString()!);
                var secret = H(v, "secret");

                Assert.That(MessageSecretCrypto.DeriveBotMessageKey(secret, candidate), Is.EqualTo(H(v, "key")), name);
                Assert.That(MessageSecretCrypto.EncryptBotMessage(H(v, "plaintext"), secret, H(v, "iv"), candidate), Is.EqualTo(H(v, "ciphertext")), name);
                var envelope = MessageSecretMessage.Parser.ParseFrom(H(v, "envelope"));
                Assert.That(envelope.EncPayload.ToByteArray(), Is.EqualTo(H(v, "ciphertext")), name);
                Assert.That(MessageSecretCrypto.DecryptBotMessage(envelope.EncPayload.ToByteArray(), envelope.EncIv.ToByteArray(), secret, [candidate]).Plaintext, Is.EqualTo(H(v, "plaintext")), name);
            }
        }

        [Test]
        public void Crypto_ReturnsTheIndexOfTheCandidateThatAuthenticates_AndThrowsWhenNoneDoes()
        {
            var good = new AddonJidPair("a@s.whatsapp.net", "b@s.whatsapp.net");
            var bad = new AddonJidPair("a@lid", "b@lid");
            var payload = MessageSecretCrypto.EncryptAddon([1, 2, 3], Secret(), Iv(), "ID", good, AddonUseCases.PollVote);

            Assert.That(MessageSecretCrypto.DecryptAddon(payload, Iv(), Secret(), "ID", [bad, good], AddonUseCases.PollVote).Index, Is.EqualTo(1));
            Assert.Throws<CryptographicException>(() => MessageSecretCrypto.DecryptAddon(payload, Iv(), Secret(), "ID", [bad], AddonUseCases.PollVote));
            Assert.Throws<CryptographicException>(() => MessageSecretCrypto.DecryptAddon(payload, Iv(), Secret(), "ID", [good], AddonUseCases.EncReaction), "the use case is part of the key");
            Assert.Throws<ArgumentException>(() => MessageSecretCrypto.DecryptAddon(payload, new byte[8], Secret(), "ID", [good], AddonUseCases.PollVote));
            Assert.Throws<ArgumentException>(() => MessageSecretCrypto.DecryptAddon(payload, Iv(), new byte[16], "ID", [good], AddonUseCases.PollVote));
        }

        [Test]
        public void Crypto_IsConsistentWithTheLegacyPollEventHelpers()
        {
            var vote = new PollVoteMessage();
            vote.SelectedOptions.Add(ByteString.CopyFrom(new byte[32]));
            var pair = new AddonJidPair("27111111111@s.whatsapp.net", "27222222222@s.whatsapp.net");
            var enc = MessageSecretCrypto.EncryptAddon(vote.ToByteArray(), Secret(), Iv(), "POLL", pair, AddonUseCases.PollVote);

            var decoded = PollEventUtils.DecryptPollVote(new Message.Types.PollEncValue { EncPayload = ByteString.CopyFrom(enc), EncIv = ByteString.CopyFrom(Iv()) },
                new PollContext(pair.OriginalSender, "POLL", Secret(), pair.AddonSender));
            Assert.That(decoded.SelectedOptions, Has.Count.EqualTo(1));
        }

        // ================================================================== 2. the store

        private static MessageSecretStore NewStore(ISignalKeyStore keys, TimeProvider? time = null, Dictionary<string, string>? pairs = null)
        {
            var pnToLid = pairs ?? [];
            var lidToPn = pnToLid.ToDictionary(kv => kv.Value, kv => kv.Key);
            return new MessageSecretStore(keys, () => MePn, Quiet,
                lid => Task.FromResult(lidToPn.TryGetValue(lid, out var pn) ? pn : null),
                pn => Task.FromResult(pnToLid.TryGetValue(pn, out var lid) ? lid : null), time);
        }

        private static MessageKey Key(string chat, string id, bool fromMe = false, string? participant = null)
            => new() { RemoteJid = chat, Id = id, FromMe = fromMe, Participant = participant ?? "" };

        private static async Task<byte[]?> StoredSecret(MessageSecretStore store, MessageKey key) => (await store.GetAsync(key))?.MessageSecret;

        [Test]
        public void KeyId_JoinsChatSenderAndId_AndEscapesWhatTheSeparatorAndFileStoresRewrite()
        {
            Assert.That(MessageSecretStore.GetKeyId(Key(Group, "A", participant: "27123456789:4@s.whatsapp.net"), MePn),
                Is.EqualTo("120363000000000001@g.us_27123456789@s.whatsapp.net_A"));
            Assert.That(MessageSecretStore.GetKeyId(Key(PeerPn, "A", fromMe: true), MePn), Is.EqualTo("27123456789@s.whatsapp.net_27000000001@s.whatsapp.net_A"));
            Assert.That(MessageSecretStore.GetKeyId(Key(PeerPn, "A"), MePn), Is.EqualTo("27123456789@s.whatsapp.net_27123456789@s.whatsapp.net_A"));
            Assert.That(MessageSecretStore.GetKeyId(Key(PeerPn, "a_b:c/d\\e%f"), MePn), Does.EndWith("_a%5fb%3ac%2fd%5ce%25f"));
            // hosted LID and PN map onto their plain server
            Assert.That(MessageSecretStore.GetKeyId(Key("123@hosted.lid", "A"), MePn), Is.EqualTo("123@lid_123@lid_A"));
            Assert.That(MessageSecretStore.GetKeyId(Key(PeerPn, ""), MePn), Is.Null);
            Assert.That(MessageSecretStore.GetKeyId(Key(PeerPn, "A", fromMe: true), null), Is.Null, "ours, but we do not know who we are");
        }

        [Test]
        public async Task Store_PutGetRoundTrip_AcrossARestart_WithTheDocumentedKeyStoreLayout()
        {
            var keys = new InMemorySignalKeyStore();
            var store = NewStore(keys);
            var sent = Key(PeerPn, "S1", fromMe: true);
            store.Remember(sent, WithSecret(5), 1_700_000_000);
            Assert.That(await StoredSecret(store, sent), Is.EqualTo(Secret(5)), "readable before the write reached the key store");

            await store.FlushAsync();
            var record = await keys.GetOneAsync(SignalKeyTypes.MessageSecret, "27123456789@s.whatsapp.net_27000000001@s.whatsapp.net_S1");
            Assert.That(record!.Secret, Is.EqualTo(Secret(5)));
            Assert.That(record.TimestampS, Is.EqualTo(1_700_000_000));
            Assert.That(record.ExpiresAtS, Is.Null);

            var restarted = NewStore(keys);
            var parent = await restarted.GetAsync(sent);
            Assert.That(parent!.MessageSecret, Is.EqualTo(Secret(5)));
            Assert.That(parent.TimestampS, Is.EqualTo(1_700_000_000));
            Assert.That(await restarted.GetAsync(Key(PeerPn, "OTHER", fromMe: true)), Is.Null);
        }

        [Test]
        public async Task Store_IgnoresNewslettersMessagesWithoutASecretAndShortSecrets()
        {
            var keys = new InMemorySignalKeyStore();
            var store = NewStore(keys);
            store.Remember(Key("120363@newsletter", "N1"), WithSecret());
            store.Remember(Key(PeerPn, "P1"), new Message { Conversation = "plain" });
            store.Remember(Key(PeerPn, "P2"), new Message { MessageContextInfo = new MessageContextInfo { MessageSecret = ByteString.CopyFrom(new byte[16]) } });
            await store.FlushAsync();
            Assert.That(keys.Count, Is.EqualTo(0));
        }

        [Test]
        public async Task Store_FindsTheSecretInsideFutureproofWrappers()
        {
            var store = NewStore(new InMemorySignalKeyStore());
            store.Remember(Key(PeerPn, "W1"), new Message { EphemeralMessage = new FutureProofMessage { Message = WithSecret(9) } });
            Assert.That(await StoredSecret(store, Key(PeerPn, "W1")), Is.EqualTo(Secret(9)));
        }

        [Test]
        public async Task Store_DeletesStatusesAfter24Hours_AndDisappearingMessagesAfterTheirTimer_OnTheFirstLookup()
        {
            var time = new FakeTimeProvider(Start);
            var keys = new InMemorySignalKeyStore();
            var store = NewStore(keys, time);
            var now = Start.ToUnixTimeSeconds();
            store.Remember(Key("status@broadcast", "ST1", participant: PeerPn), WithSecret(1), now);
            store.Remember(Key(PeerPn, "D1"), WithSecret(2, expiration: 3600), now);
            store.Remember(Key(PeerPn, "K1"), WithSecret(3), now);
            await store.FlushAsync();

            Assert.That(await StoredSecret(store, Key("status@broadcast", "ST1", participant: PeerPn)), Is.Not.Null);
            time.Advance(TimeSpan.FromSeconds(3601));
            Assert.That(await StoredSecret(store, Key(PeerPn, "D1")), Is.Null);
            Assert.That(await StoredSecret(store, Key("status@broadcast", "ST1", participant: PeerPn)), Is.Not.Null);
            time.Advance(TimeSpan.FromHours(24));
            Assert.That(await StoredSecret(store, Key("status@broadcast", "ST1", participant: PeerPn)), Is.Null);
            Assert.That(await StoredSecret(store, Key(PeerPn, "K1")), Is.Not.Null, "no age limit for ordinary messages");

            await store.FlushAsync();
            Assert.That(keys.Count, Is.EqualTo(1), "the expired records were deleted from the key store too");
        }

        [Test]
        public async Task Forget_ReachesRecordsStoredUnderTheOtherFormOfTheChat()
        {
            var pairs = new Dictionary<string, string> { [PeerPn] = PeerLid };
            var keys = new InMemorySignalKeyStore();
            var store = NewStore(keys, pairs: pairs);
            store.Remember(Key(PeerPn, "M1"), WithSecret(1));
            store.Remember(Key(PeerLid, "M2"), WithSecret(2));
            store.Remember(Key(PeerLid, "M3"), WithSecret(3));
            await store.FlushAsync();

            await store.ForgetAsync([Key(PeerLid, "M1"), Key(PeerPn, "M2")]);
            Assert.That(await StoredSecret(store, Key(PeerPn, "M1")), Is.Null);
            Assert.That(await StoredSecret(store, Key(PeerLid, "M2")), Is.Null);
            Assert.That(await StoredSecret(NewStore(keys), Key(PeerLid, "M1")), Is.Null);
            Assert.That(await StoredSecret(store, Key(PeerLid, "M3")), Is.Not.Null);
            Assert.That(keys.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task Forget_OfAGroupMessageWithoutParticipant_DeletesEverySendersRecord()
        {
            var keys = new InMemorySignalKeyStore();
            var store = NewStore(keys);
            store.Remember(Key(Group, "G1", participant: PeerPn), WithSecret(1));
            store.Remember(Key(Group, "G1", participant: "27999999999@s.whatsapp.net"), WithSecret(2));
            store.Remember(Key(Group, "G2", participant: PeerPn), WithSecret(3));
            await store.FlushAsync();

            await store.ForgetAsync([Key(Group, "G1")]);
            Assert.That(keys.Count, Is.EqualTo(1));
            Assert.That(await StoredSecret(store, Key(Group, "G2", participant: PeerPn)), Is.Not.Null);
        }

        private static ChatMutation Mutation(SyncActionValue value, params string[] index)
            => new() { Index = index, SyncAction = new SyncActionData { Value = value } };

        [Test]
        public async Task SyncActions_DeleteForMe_ClearChatAndDeleteChat_DropTheSecrets()
        {
            var keys = new InMemorySignalKeyStore();
            var store = NewStore(keys);
            store.Remember(Key(PeerPn, "M1"), WithSecret(1), 100);
            store.Remember(Key(PeerPn, "M2", fromMe: true), WithSecret(2), 200);
            store.Remember(Key(PeerPn, "M3"), WithSecret(3), 300);
            store.Remember(Key(Group, "G1", participant: PeerPn), WithSecret(4), 100);
            store.Remember(Key("27888888888@s.whatsapp.net", "X1"), WithSecret(5), 100);
            await store.FlushAsync();

            // delete for me: index is [type, jid, msgId, fromMe, participant]
            await store.ApplySyncAction(Mutation(new SyncActionValue { DeleteMessageForMeAction = new SyncActionValue.Types.DeleteMessageForMeAction() }, "deleteMessageForMe", PeerPn, "M1", "0", "0"));
            Assert.That(await StoredSecret(store, Key(PeerPn, "M1")), Is.Null);
            Assert.That(await StoredSecret(store, Key(PeerPn, "M2", fromMe: true)), Is.Not.Null);

            // group message deleted for me carries its participant in the index
            await store.ApplySyncAction(Mutation(new SyncActionValue { DeleteMessageForMeAction = new SyncActionValue.Types.DeleteMessageForMeAction() }, "deleteMessageForMe", Group, "G1", "0", PeerPn));
            Assert.That(await StoredSecret(store, Key(Group, "G1", participant: PeerPn)), Is.Null);

            // clear chat up to a time: later messages stay
            var range = new SyncActionValue.Types.SyncActionMessageRange { LastMessageTimestamp = 250 };
            await store.ApplySyncAction(Mutation(new SyncActionValue { ClearChatAction = new SyncActionValue.Types.ClearChatAction { MessageRange = range } }, "clearChat", PeerPn, "1", "0"));
            Assert.That(await StoredSecret(store, Key(PeerPn, "M2", fromMe: true)), Is.Null);
            Assert.That(await StoredSecret(store, Key(PeerPn, "M3")), Is.Not.Null);
            Assert.That(await StoredSecret(store, Key("27888888888@s.whatsapp.net", "X1")), Is.Not.Null, "other chats are untouched");

            // delete chat without a range: everything of the chat
            await store.ApplySyncAction(Mutation(new SyncActionValue { DeleteChatAction = new SyncActionValue.Types.DeleteChatAction() }, "deleteChat", PeerPn, "1"));
            Assert.That(await StoredSecret(store, Key(PeerPn, "M3")), Is.Null);
            Assert.That(await StoredSecret(store, Key("27888888888@s.whatsapp.net", "X1")), Is.Not.Null);
            Assert.That(keys.Count, Is.EqualTo(1));

            // other actions change nothing
            await store.ApplySyncAction(Mutation(new SyncActionValue { StarAction = new SyncActionValue.Types.StarAction { Starred = true } }, "star", "27888888888@s.whatsapp.net", "X1", "0"));
            Assert.That(keys.Count, Is.EqualTo(1));
        }

        private sealed class FlakyStore(ISignalKeyStore inner) : ISignalKeyStore
        {
            public int Failures;
            public ValueTask<IReadOnlyDictionary<string, T>> GetAsync<T>(SignalKeyType<T> type, IReadOnlyCollection<string> ids, CancellationToken ct = default) where T : class => inner.GetAsync(type, ids, ct);
            public ValueTask ClearAsync(CancellationToken ct = default) => inner.ClearAsync(ct);
            public ValueTask SetAsync(SignalDataSet data, CancellationToken ct = default)
                => Failures-- > 0 ? throw new IOException("disk full") : inner.SetAsync(data, ct);
        }

        [Test]
        public async Task Store_KeepsAFailedWriteQueued_AndRetriesWithGrowingDelay()
        {
            var time = new FakeTimeProvider(Start);
            var inner = new InMemorySignalKeyStore();
            var flaky = new FlakyStore(inner) { Failures = int.MaxValue };
            var store = NewStore(flaky, time);
            var key = Key(PeerPn, "R1", fromMe: true);
            store.Remember(key, WithSecret(4));
            await store.FlushAsync();

            Assert.That(inner.Count, Is.EqualTo(0));
            Assert.That(await StoredSecret(store, key), Is.EqualTo(Secret(4)), "still served from memory");

            flaky.Failures = 0;
            time.Advance(TimeSpan.FromSeconds(1.5));
            for (var i = 0; i < 200 && inner.Count == 0; i++) await Task.Delay(25);
            Assert.That(inner.Count, Is.EqualTo(1));
            store.Close();
        }

        [Test]
        public async Task Store_FailedDeleteIsRetried_AndMeanwhileTheRecordIsNotServed()
        {
            var time = new FakeTimeProvider(Start);
            var inner = new InMemorySignalKeyStore();
            var flaky = new FlakyStore(inner);
            var store = NewStore(flaky, time);
            var key = Key(PeerPn, "F1");
            store.Remember(key, WithSecret(4));
            await store.FlushAsync();
            Assert.That(inner.Count, Is.EqualTo(1));

            flaky.Failures = 1;
            await store.ForgetAsync([key]);
            Assert.That(inner.Count, Is.EqualTo(1), "the delete failed");
            Assert.That(await store.GetAsync(key), Is.Null, "a record being deleted is not served");

            time.Advance(TimeSpan.FromSeconds(1.5));
            for (var i = 0; i < 200 && inner.Count > 0; i++) await Task.Delay(25);
            Assert.That(inner.Count, Is.EqualTo(0));
            store.Close();
        }

        [Test]
        public async Task Store_OnTheFileKeyStore_UsesOneFilePerMessage_AndClearsAChatAfterARestartThroughListing()
        {
            var folder = Path.Combine(Path.GetTempPath(), "ms-" + Guid.NewGuid().ToString("N"));
            try
            {
                var keys = new FileSignalKeyStore(folder);
                var store = NewStore(keys);
                store.Remember(Key(Group, "A:b/c", participant: PeerPn), WithSecret(1), 100);
                store.Remember(Key(PeerPn, "P1"), WithSecret(2), 100);
                await store.FlushAsync();

                var files = Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(x => x).ToArray();
                Assert.That(files, Is.EqualTo(new[]
                {
                    "message-secret-120363000000000001@g.us_27123456789@s.whatsapp.net_A%3ab%2fc.json",
                    "message-secret-27123456789@s.whatsapp.net_27123456789@s.whatsapp.net_P1.json",
                }));
                var listed = new List<string>();
                await foreach (var id in keys.ListIdsAsync(SignalKeyTypes.MessageSecret)) listed.Add(id);
                Assert.That(listed, Has.Count.EqualTo(2));

                var restarted = NewStore(new FileSignalKeyStore(folder));
                Assert.That(await StoredSecret(restarted, Key(Group, "A:b/c", participant: PeerPn)), Is.EqualTo(Secret(1)));
                await restarted.ForgetChatAsync(Group);
                Assert.That(Directory.GetFiles(folder), Has.Length.EqualTo(1));
                Assert.That(await StoredSecret(restarted, Key(PeerPn, "P1")), Is.EqualTo(Secret(2)));
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public async Task Store_RemembersTheSecretsOfSyncedHistoryMessages_WithSendTimeAndDisappearingTimer()
        {
            var time = new FakeTimeProvider(Start);
            var keys = new InMemorySignalKeyStore();
            var store = NewStore(keys, time);
            var now = (ulong)Start.ToUnixTimeSeconds();
            var history = new WebMessageInfo { Key = Key(PeerPn, "H1"), Message = WithSecret(6), MessageTimestamp = now - 10, EphemeralDuration = 60 };
            store.RememberMessages([history, new WebMessageInfo { Key = Key(PeerPn, "H2"), Message = new Message { Conversation = "x" } }]);
            await store.FlushAsync();

            var record = await keys.GetOneAsync(SignalKeyTypes.MessageSecret, "27123456789@s.whatsapp.net_27123456789@s.whatsapp.net_H1");
            Assert.That(record!.TimestampS, Is.EqualTo((long)now - 10));
            Assert.That(record.ExpiresAtS, Is.EqualTo((long)now + 50));
            Assert.That(keys.Count, Is.EqualTo(1));
        }

        // ================================================================== 3. addon decryption

        private static readonly MessageKey ParentOfMine = Key(PeerPn, "PARENT1", fromMe: true);
        private static readonly MessageKey ParentOfPeer = Key(PeerPn, "PARENT1");
        private static MessageKey AddonKey() => Key(PeerPn, "ADDON1");

        private static byte[] Payload(MessageAddonKind kind) => kind switch
        {
            MessageAddonKind.PollVote => new PollVoteMessage { SelectedOptions = { ByteString.CopyFrom(SHA256.HashData([1])) } }.ToByteArray(),
            MessageAddonKind.EventResponse => new EventResponseMessage { Response = EventResponseMessage.Types.EventResponseType.Going, TimestampMs = 1_800_000_123_456 }.ToByteArray(),
            MessageAddonKind.EncReaction => new ReactionMessage { Text = "\U0001F44D", SenderTimestampMs = 1_800_000_000_000 }.ToByteArray(),
            MessageAddonKind.EncComment => new Message { Conversation = "a comment" }.ToByteArray(),
            _ => new Message
            {
                ProtocolMessage = new ProtocolMessage
                {
                    Key = new MessageKey { Id = "PARENT1" },
                    Type = ProtocolMessage.Types.Type.MessageEdit,
                    EditedMessage = new Message { Conversation = "edited" },
                    TimestampMs = 1_800_000_100_000,
                }
            }.ToByteArray()
        };

        private static string UseCase(MessageAddonKind kind) => kind switch
        {
            MessageAddonKind.PollVote => AddonUseCases.PollVote,
            MessageAddonKind.EventResponse => AddonUseCases.EventResponse,
            MessageAddonKind.EncReaction => AddonUseCases.EncReaction,
            MessageAddonKind.EncComment => AddonUseCases.EncComment,
            MessageAddonKind.EventEdit => AddonUseCases.EventEdit,
            MessageAddonKind.PollEdit => AddonUseCases.PollEdit,
            _ => AddonUseCases.MessageEdit,
        };

        private static bool IsEdit(MessageAddonKind kind) => kind is MessageAddonKind.EventEdit or MessageAddonKind.MessageEdit or MessageAddonKind.PollEdit;

        /// <summary>The addon message as received, encrypted with <paramref name="secret"/> by <paramref name="pair"/>.</summary>
        private static Message Addon(MessageAddonKind kind, MessageKey target, byte[] secret, AddonJidPair pair, string? stanzaId = null)
        {
            var enc = MessageSecretCrypto.EncryptAddon(Payload(kind), secret, Iv(), stanzaId ?? target.Id, pair, UseCase(kind));
            var payload = ByteString.CopyFrom(enc);
            var iv = ByteString.CopyFrom(Iv());
            return kind switch
            {
                MessageAddonKind.PollVote => new Message { PollUpdateMessage = new PollUpdateMessage { PollCreationMessageKey = target, Vote = new Message.Types.PollEncValue { EncPayload = payload, EncIv = iv }, SenderTimestampMs = 1_800_000_099_000 } },
                MessageAddonKind.EventResponse => new Message { EncEventResponseMessage = new EncEventResponseMessage { EventCreationMessageKey = target, EncPayload = payload, EncIv = iv } },
                MessageAddonKind.EncReaction => new Message { EncReactionMessage = new EncReactionMessage { TargetMessageKey = target, EncPayload = payload, EncIv = iv } },
                MessageAddonKind.EncComment => new Message { EncCommentMessage = new EncCommentMessage { TargetMessageKey = target, EncPayload = payload, EncIv = iv } },
                _ => new Message
                {
                    SecretEncryptedMessage = new SecretEncryptedMessage
                    {
                        TargetMessageKey = target,
                        EncPayload = payload,
                        EncIv = iv,
                        SecretEncType = kind == MessageAddonKind.EventEdit ? SecretEncryptedMessage.Types.SecretEncType.EventEdit
                            : kind == MessageAddonKind.PollEdit ? SecretEncryptedMessage.Types.SecretEncType.PollEdit
                            : SecretEncryptedMessage.Types.SecretEncType.MessageEdit,
                    }
                },
            };
        }

        private static AddonJidPair PairFor(MessageAddonKind kind)
            => IsEdit(kind) ? new AddonJidPair(PeerPn, PeerPn) : new AddonJidPair("27000000001@s.whatsapp.net", PeerPn);

        private static MessageKey ParentFor(MessageAddonKind kind) => IsEdit(kind) ? ParentOfPeer : ParentOfMine;

        private static MessageAddonDeps Deps(Func<MessageKey, Task<MessageAddonParent?>>? getParent = null, Func<MessageKey, Task<MessageAddonParent?>>? getStored = null,
            Dictionary<string, string>? pairs = null)
        {
            var pnToLid = pairs ?? [];
            var lidToPn = pnToLid.ToDictionary(kv => kv.Value, kv => kv.Key);
            return new MessageAddonDeps
            {
                MeId = MePn,
                MeLid = MeLid,
                GetParent = getParent,
                GetStoredParent = getStored,
                GetPnForLid = lid => Task.FromResult(lidToPn.TryGetValue(lid, out var pn) ? pn : null),
                GetLidForPn = pn => Task.FromResult(pnToLid.TryGetValue(pn, out var lid) ? lid : null),
            };
        }

        public static readonly MessageAddonKind[] AllKinds =
        [
            MessageAddonKind.PollVote, MessageAddonKind.EventResponse, MessageAddonKind.EncReaction, MessageAddonKind.EncComment,
            MessageAddonKind.MessageEdit, MessageAddonKind.EventEdit, MessageAddonKind.PollEdit,
        ];

        [TestCaseSource(nameof(AllKinds))]
        public async Task Decrypt_EveryAddonKind_UsesTheSecretFromTheStore_WhenGetMessageKnowsNothing(MessageAddonKind kind)
        {
            var store = NewStore(new InMemorySignalKeyStore());
            store.Remember(ParentFor(kind), WithSecret(3), 1_800_000_000);
            var result = await MessageAddon.DecryptAsync(
                new DecryptMessageAddonInput { Key = AddonKey(), Message = Addon(kind, ParentFor(kind), Secret(3), PairFor(kind)), MessageTimestamp = 1_800_000_010 },
                Deps(getParent: _ => Task.FromResult<MessageAddonParent?>(null), getStored: store.GetAsync));

            Assert.That(result.Ok, Is.True, result.Reason.ToString());
            Assert.That(result.Kind, Is.EqualTo(kind));
            Assert.That(result.TargetKey!.Id, Is.EqualTo("PARENT1"));
            Assert.That(result.Plaintext, Is.EqualTo(Payload(kind)));
        }

        [TestCaseSource(nameof(AllKinds))]
        public async Task Decrypt_EveryAddonKind_FallsBackToGetMessage_WhenTheStoreHasNoRecord(MessageAddonKind kind)
        {
            var store = NewStore(new InMemorySignalKeyStore());
            MessageKey? asked = null;
            var result = await MessageAddon.DecryptAsync(
                new DecryptMessageAddonInput { Key = AddonKey(), Message = Addon(kind, ParentFor(kind), Secret(3), PairFor(kind)) },
                Deps(getParent: MessageAddon.MakeParentLookup(key => { asked = key; return Task.FromResult<Message?>(WithSecret(3)); }), getStored: store.GetAsync));

            Assert.That(result.Ok, Is.True, result.Reason.ToString());
            Assert.That(asked!.Id, Is.EqualTo("PARENT1"));
        }

        [Test]
        public async Task Decrypt_DecodesEachPayloadIntoItsOwnType()
        {
            Task<MessageAddonResult> Run(MessageAddonKind kind) => MessageAddon.DecryptAsync(
                new DecryptMessageAddonInput { Key = AddonKey(), Message = Addon(kind, ParentFor(kind), Secret(3), PairFor(kind)) },
                Deps(getParent: _ => Task.FromResult<MessageAddonParent?>(new MessageAddonParent(Secret(3)))));

            Assert.That((await Run(MessageAddonKind.PollVote)).PollVote!.SelectedOptions, Has.Count.EqualTo(1));
            Assert.That((await Run(MessageAddonKind.EventResponse)).EventResponse!.Response, Is.EqualTo(EventResponseMessage.Types.EventResponseType.Going));
            Assert.That((await Run(MessageAddonKind.EncReaction)).Reaction!.Text, Is.EqualTo("\U0001F44D"));
            Assert.That((await Run(MessageAddonKind.EncComment)).Message!.Conversation, Is.EqualTo("a comment"));
            Assert.That((await Run(MessageAddonKind.MessageEdit)).Message!.ProtocolMessage.EditedMessage.Conversation, Is.EqualTo("edited"));
        }

        [Test]
        public async Task Decrypt_FindsAParentStoredUnderTheLidFormOfTheSender_AndDecryptsWithAMixedPair()
        {
            var pairs = new Dictionary<string, string> { [PeerPn] = PeerLid };
            var store = NewStore(new InMemorySignalKeyStore(), pairs: pairs);
            // the parent was stored by its LID chat, the vote points at it by PN, and the voter signed with LID
            var parentByLid = Key(PeerLid, "PARENT1", fromMe: true);
            store.Remember(parentByLid, WithSecret(3));
            var target = Key(PeerPn, "PARENT1", fromMe: true);
            var message = Addon(MessageAddonKind.PollVote, target, Secret(3), new AddonJidPair("27000000001@s.whatsapp.net", PeerLid));

            var result = await MessageAddon.DecryptAsync(new DecryptMessageAddonInput { Key = AddonKey(), Message = message }, Deps(getStored: store.GetAsync, pairs: pairs));
            // fromMe parents are keyed by our own id, so the chat's other form is what differs
            Assert.That(result.Ok, Is.True, result.Reason.ToString());
            Assert.That(result.UsedAddon, Is.EqualTo(PeerLid));
        }

        [Test]
        public async Task Decrypt_ReportsWhyItFailed()
        {
            var kind = MessageAddonKind.PollVote;
            var good = Addon(kind, ParentOfMine, Secret(3), PairFor(kind));
            Task<MessageAddonResult> Run(Message? message, MessageAddonParent? parent, MessageKey? key = null) => MessageAddon.DecryptAsync(
                new DecryptMessageAddonInput { Key = key ?? AddonKey(), Message = message },
                Deps(getParent: _ => Task.FromResult(parent)));

            Assert.That((await Run(new Message { Conversation = "x" }, null)).Reason, Is.EqualTo(MessageAddonFailureReason.NotAddon));
            Assert.That((await Run(good, null)).Reason, Is.EqualTo(MessageAddonFailureReason.ParentMissing));
            Assert.That((await Run(good, new MessageAddonParent(null))).Reason, Is.EqualTo(MessageAddonFailureReason.SecretMissing));
            Assert.That((await Run(good, new MessageAddonParent(new byte[8]))).Reason, Is.EqualTo(MessageAddonFailureReason.SecretBadLength));
            Assert.That((await Run(good, new MessageAddonParent(Secret(99)))).Reason, Is.EqualTo(MessageAddonFailureReason.DecryptFailed));

            var shortIv = good.Clone();
            shortIv.PollUpdateMessage.Vote.EncIv = ByteString.CopyFrom(new byte[4]);
            Assert.That((await Run(shortIv, new MessageAddonParent(Secret(3)))).Reason, Is.EqualTo(MessageAddonFailureReason.InvalidEnvelope));

            // an edit signed by somebody who is not the parent's author
            var edit = Addon(MessageAddonKind.MessageEdit, ParentOfPeer, Secret(3), new AddonJidPair(PeerPn, "27999999999@s.whatsapp.net"));
            var other = Key("27999999999@s.whatsapp.net", "ADDON1");
            Assert.That((await Run(edit, new MessageAddonParent(Secret(3)), other)).Reason, Is.EqualTo(MessageAddonFailureReason.SenderMismatch));
        }

        [Test]
        public async Task Decrypt_RejectsAMessageEditSentMoreThan20MinutesAfterItsParent()
        {
            var edit = Addon(MessageAddonKind.MessageEdit, ParentOfPeer, Secret(3), PairFor(MessageAddonKind.MessageEdit));
            Task<MessageAddonResult> Run(long editedAt) => MessageAddon.DecryptAsync(
                new DecryptMessageAddonInput { Key = AddonKey(), Message = edit, MessageTimestamp = editedAt },
                Deps(getParent: _ => Task.FromResult<MessageAddonParent?>(new MessageAddonParent(Secret(3), 1000))));

            Assert.That((await Run(1000 + 60)).Ok, Is.True);
            Assert.That((await Run(1000 + 1200)).Reason, Is.EqualTo(MessageAddonFailureReason.OutsideEditWindow));
        }

        [Test]
        public async Task Decrypt_ACommentWithoutItsOwnSecretInheritsTheEnvelopesSecret()
        {
            var message = Addon(MessageAddonKind.EncComment, ParentOfMine, Secret(3), PairFor(MessageAddonKind.EncComment));
            message.MessageContextInfo = new MessageContextInfo { MessageSecret = ByteString.CopyFrom(Secret(42)) };
            var result = await MessageAddon.DecryptAsync(new DecryptMessageAddonInput { Key = AddonKey(), Message = message },
                Deps(getParent: _ => Task.FromResult<MessageAddonParent?>(new MessageAddonParent(Secret(3)))));

            Assert.That(result.Message!.MessageContextInfo.MessageSecret.ToByteArray(), Is.EqualTo(Secret(42)));
        }

        // ================================================================== 3b. CleanMessage key normalisation for addon target keys

        private static WebMessageInfo GroupVote(string voter, MessageKey target) => new()
        {
            Key = Key(Group, "VOTE1", participant: voter),
            Message = Addon(MessageAddonKind.PollVote, target, Secret(3), new AddonJidPair(PeerPn, PeerPn)),
            MessageTimestamp = 1_800_000_010,
        };

        [Test]
        public void CleanMessage_GroupPollVoteFromTheCreator_FillsTheEmptyTargetParticipantFromTheVoter()
        {
            // the creator votes on their own poll: from their side the target is fromMe, with no participant
            var vote = GroupVote(PeerPn, new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL1" });
            ProcessMessageUtil.CleanMessage(vote, MePn);

            var target = vote.Message.PollUpdateMessage.PollCreationMessageKey;
            Assert.That(target.Participant, Is.EqualTo(PeerPn));
            Assert.That(target.RemoteJid, Is.EqualTo(Group));
            Assert.That(target.FromMe, Is.False);
        }

        [Test]
        public void CleanMessage_GroupPollVote_KeepsAnExplicitTargetParticipant_AndDetectsOurOwnPoll()
        {
            var other = new MessageKey { RemoteJid = Group, FromMe = false, Id = "POLL1", Participant = "27555555555@s.whatsapp.net" };
            var vote = GroupVote(PeerPn, other);
            ProcessMessageUtil.CleanMessage(vote, MePn);
            Assert.That(other.Participant, Is.EqualTo("27555555555@s.whatsapp.net"));
            Assert.That(other.FromMe, Is.False);

            var ours = new MessageKey { RemoteJid = Group, FromMe = false, Id = "POLL2", Participant = "27000000001@s.whatsapp.net" };
            ProcessMessageUtil.CleanMessage(GroupVote(PeerPn, ours), MePn);
            Assert.That(ours.FromMe, Is.True);
        }

        [Test]
        public void CleanMessage_OneToOneAddon_LeavesTheTargetParticipantEmpty()
        {
            var vote = new WebMessageInfo
            {
                Key = Key(PeerPn, "VOTE1"),
                Message = Addon(MessageAddonKind.PollVote, OurMessageAsThePeerSeesIt("POLL1"), Secret(3), PairFor(MessageAddonKind.PollVote)),
            };
            ProcessMessageUtil.CleanMessage(vote, MePn);
            var target = vote.Message.PollUpdateMessage.PollCreationMessageKey;
            Assert.That(target.Participant, Is.Empty);
            Assert.That(target.RemoteJid, Is.EqualTo(PeerPn));
            Assert.That(target.FromMe, Is.True);
        }

        [Test]
        public void CleanMessage_ReactionAndEncAddonsInAGroup_GetTheAddonSenderAsTheTargetParticipant()
        {
            var reaction = new WebMessageInfo
            {
                Key = Key(Group, "R1", participant: PeerPn),
                Message = new Message { ReactionMessage = new ReactionMessage { Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "M1" }, Text = "x" } },
            };
            ProcessMessageUtil.CleanMessage(reaction, MePn);
            Assert.That(reaction.Message.ReactionMessage.Key.Participant, Is.EqualTo(PeerPn));
            Assert.That(reaction.Message.ReactionMessage.Key.FromMe, Is.False);

            foreach (var kind in new[] { MessageAddonKind.EncReaction, MessageAddonKind.EncComment, MessageAddonKind.EventResponse })
            {
                var info = new WebMessageInfo
                {
                    Key = Key(Group, "A1", participant: PeerPn),
                    Message = Addon(kind, new MessageKey { RemoteJid = Group, FromMe = true, Id = "M1" }, Secret(3), new AddonJidPair(PeerPn, PeerPn)),
                };
                ProcessMessageUtil.CleanMessage(info, MePn);
                var content = info.Message;
                var key = (content.EncReactionMessage?.TargetMessageKey ?? content.EncCommentMessage?.TargetMessageKey ?? content.EncEventResponseMessage?.EventCreationMessageKey)!;
                Assert.That(key.Participant, Is.EqualTo(PeerPn), kind.ToString());
                Assert.That(key.RemoteJid, Is.EqualTo(Group), kind.ToString());
            }
        }

        [Test]
        public async Task Decrypt_GroupPollVoteFromTheCreator_AfterCleanMessage()
        {
            var vote = GroupVote(PeerPn, new MessageKey { RemoteJid = Group, FromMe = true, Id = "POLL1" });
            ProcessMessageUtil.CleanMessage(vote, MePn);

            var store = NewStore(new InMemorySignalKeyStore());
            store.Remember(Key(Group, "POLL1", participant: PeerPn), WithSecret(3), 1_800_000_000);

            var result = await MessageAddon.DecryptAsync(
                new DecryptMessageAddonInput { Key = vote.Key, Message = vote.Message, MessageTimestamp = 1_800_000_010 },
                Deps(getStored: store.GetAsync));
            Assert.That(result.Ok, Is.True, result.Reason.ToString());
            Assert.That(result.Plaintext, Is.EqualTo(Payload(MessageAddonKind.PollVote)));
        }

        // ================================================================== 4. the receive path (ProcessMessage)

        private sealed class Harness : IDisposable
        {
            public WASocket Socket { get; }
            public ConcurrentQueue<IReadOnlyList<MessageUpdate>> Updates { get; } = new();
            public ConcurrentQueue<IReadOnlyList<MessageReactionModel>> Reactions { get; } = new();
            public ConcurrentQueue<MessageEventModel> Upserts { get; } = new();
            public InMemorySignalKeyStore Keys { get; }
            private readonly SocketConfig config;
            private readonly List<IDisposable> taps = [];

            public Harness(InMemorySignalKeyStore? keys = null, Func<MessageKey, Task<Message?>>? getMessage = null)
            {
                Keys = keys ?? new InMemorySignalKeyStore();
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                config = new SocketConfig
                {
                    SessionName = "m8e-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = Quiet,
                    TransportFactory = () => new FakeTransport(),
                    TimeProvider = new FakeTimeProvider(Start),
                };
                if (getMessage != null) config.GetMessage = (key, _) => getMessage(key);
                Socket = new WASocket(config);
                taps.Add(Socket.EV.OnSync(BaileysEvents.MessagesUpdate, Updates.Enqueue));
                taps.Add(Socket.EV.OnSync(BaileysEvents.MessagesReaction, Reactions.Enqueue));
                taps.Add(Socket.EV.OnSync(BaileysEvents.MessagesUpsert, Upserts.Enqueue));
            }

            /// <summary>The path a received message takes: key cleanup, then processMessage with the socket's store.</summary>
            public Task Receive(WebMessageInfo message, bool clean = true)
            {
                if (clean) ProcessMessageUtil.CleanMessage(message, MePn);
                return ProcessMessageUtil.ProcessMessage(message, false, Socket.Creds, Socket.Keys, NullSocketStateReader.Instance, Socket.EV, Quiet, null, Socket.PlaceholderResends,
                    key => config.GetMessage(key, CancellationToken.None), null, Socket.MessageSecretStore);
            }

            public void Dispose()
            {
                foreach (var tap in taps) tap.Dispose();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static WebMessageInfo Info(MessageKey key, Message message, ulong ts = 1_800_000_000) => new() { Key = key, Message = message, MessageTimestamp = ts };

        /// <summary>The key of a message we sent to the peer, as the peer's addon names it: their perspective, so not from them and in our chat.</summary>
        private static MessageKey OurMessageAsThePeerSeesIt(string id) => new() { RemoteJid = "27000000001@s.whatsapp.net", FromMe = false, Id = id };

        [Test]
        public async Task Receive_RemembersTheSecretOfEveryReceivedMessage()
        {
            using var h = new Harness();
            await h.Receive(Info(Key(PeerPn, "IN1"), WithSecret(8)));
            Assert.That(await StoredSecret(h.Socket.MessageSecretStore, Key(PeerPn, "IN1")), Is.EqualTo(Secret(8)));
            await h.Socket.MessageSecretStore.FlushAsync();
            Assert.That(h.Keys.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task Receive_PollVote_DecryptsAfterARestart_WithTheSecretOnlyInTheKeyStore()
        {
            var keys = new InMemorySignalKeyStore();
            using (var first = new Harness(keys))
            {
                // we created the poll: the store sees it when it is sent
                first.Socket.MessageSecretStore.Remember(Key(PeerPn, "POLL1", fromMe: true), WithSecret(11), 1_800_000_000);
                await first.Socket.MessageSecretStore.FlushAsync();
            }

            using var h = new Harness(keys, getMessage: _ => Task.FromResult<Message?>(null));
            var vote = Addon(MessageAddonKind.PollVote, OurMessageAsThePeerSeesIt("POLL1"), Secret(11), new AddonJidPair("27000000001@s.whatsapp.net", PeerPn));
            await h.Receive(Info(Key(PeerPn, "VOTE1"), vote));

            var update = h.Updates.Single().Single();
            Assert.That(update.Key.Id, Is.EqualTo("POLL1"));
            Assert.That(update.Key.FromMe, Is.True);
            var poll = update.Update.PollUpdates!.Single();
            Assert.That(poll.PollUpdateMessageKey.Id, Is.EqualTo("VOTE1"));
            Assert.That(poll.SenderTimestampMs, Is.EqualTo(1_800_000_099_000));
            Assert.That(poll.Vote.SelectedOptions, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task Receive_EventResponse_DecryptsFromTheStore()
        {
            using var h = new Harness();
            h.Socket.MessageSecretStore.Remember(Key(PeerPn, "EVENT1", fromMe: true), WithSecret(12));
            var response = Addon(MessageAddonKind.EventResponse, OurMessageAsThePeerSeesIt("EVENT1"), Secret(12), new AddonJidPair("27000000001@s.whatsapp.net", PeerPn));
            await h.Receive(Info(Key(PeerPn, "RESP1"), response));

            var update = h.Updates.Single().Single();
            Assert.That(update.Key.Id, Is.EqualTo("EVENT1"));
            var eventResponse = update.Update.EventResponses!.Single();
            Assert.That(eventResponse.EventResponseMessageKey.Id, Is.EqualTo("RESP1"));
            Assert.That(eventResponse.TimestampMs, Is.EqualTo(1_800_000_123_456));
        }

        [Test]
        public async Task Receive_EncReaction_EmitsAReactionOnTheTargetWithTheReactorsKey()
        {
            using var h = new Harness();
            h.Socket.MessageSecretStore.Remember(Key(PeerPn, "MSG1", fromMe: true), WithSecret(13));
            var reaction = Addon(MessageAddonKind.EncReaction, OurMessageAsThePeerSeesIt("MSG1"), Secret(13), new AddonJidPair("27000000001@s.whatsapp.net", PeerPn));
            await h.Receive(Info(Key(PeerPn, "REACT1"), reaction));

            var model = h.Reactions.Single().Single();
            Assert.That(model.Key.Id, Is.EqualTo("MSG1"));
            Assert.That(model.Key.FromMe, Is.True);
            Assert.That(model.ReactionMessage.Text, Is.EqualTo("\U0001F44D"));
            Assert.That(model.ReactionMessage.Key.Id, Is.EqualTo("MSG1"), "like a plain reaction, the message points at its target");
            Assert.That(model.ReactionKey!.Id, Is.EqualTo("REACT1"));
        }

        [Test]
        public async Task Receive_EncComment_IsUpsertedWithItsParent_AndItsOwnSecretIsRemembered()
        {
            using var h = new Harness();
            h.Socket.MessageSecretStore.Remember(Key(PeerPn, "MSG1", fromMe: true), WithSecret(14));
            var comment = Addon(MessageAddonKind.EncComment, OurMessageAsThePeerSeesIt("MSG1"), Secret(14), new AddonJidPair("27000000001@s.whatsapp.net", PeerPn));
            await h.Receive(Info(Key(PeerPn, "COMMENT1"), comment));

            var upserted = h.Upserts.Single().Messages.Single();
            Assert.That(upserted.Message.Conversation, Is.EqualTo("a comment"));
            Assert.That(upserted.CommentMetadata.CommentParentKey.Id, Is.EqualTo("MSG1"));
            Assert.That(upserted.Key.Id, Is.EqualTo("COMMENT1"));
            Assert.That(h.Upserts.Single().Type, Is.EqualTo(MessageEventType.Notify));
        }

        [Test]
        public async Task Receive_MessageEdit_EmitsTheEditedContentOnTheOriginalMessage()
        {
            using var h = new Harness();
            // the peer's own message, received earlier
            await h.Receive(Info(Key(PeerPn, "PARENT1"), WithSecret(15, "original"), 1_800_000_000));
            var edit = Addon(MessageAddonKind.MessageEdit, new MessageKey { RemoteJid = "27000000001@s.whatsapp.net", FromMe = true, Id = "PARENT1" }, Secret(15), new AddonJidPair(PeerPn, PeerPn));
            await h.Receive(Info(Key(PeerPn, "EDIT1"), edit, 1_800_000_060));

            var update = h.Updates.Single().Single();
            Assert.That(update.Key.Id, Is.EqualTo("PARENT1"));
            Assert.That(update.Update.Message!.EditedMessage.Message.Conversation, Is.EqualTo("edited"));
            Assert.That(update.Update.MessageTimestamp, Is.EqualTo(1_800_000_100UL));
        }

        [Test]
        public async Task Receive_AnAddonWhoseParentWeNeverSaw_IsQuietlyDropped()
        {
            using var h = new Harness();
            var vote = Addon(MessageAddonKind.PollVote, OurMessageAsThePeerSeesIt("UNKNOWN"), Secret(11), PairFor(MessageAddonKind.PollVote));
            await h.Receive(Info(Key(PeerPn, "VOTE1"), vote));
            Assert.That(h.Updates, Is.Empty);
        }

        [Test]
        public async Task Receive_ARevoke_DeletesTheSecretOfTheRevokedMessage()
        {
            using var h = new Harness();
            var store = h.Socket.MessageSecretStore;
            await h.Receive(Info(Key(PeerPn, "TO_REVOKE"), WithSecret(16)));
            await h.Receive(Info(Key(PeerPn, "KEEP"), WithSecret(17)));
            Assert.That(await StoredSecret(store, Key(PeerPn, "TO_REVOKE")), Is.Not.Null);

            var revoke = new Message { ProtocolMessage = new ProtocolMessage { Type = ProtocolMessage.Types.Type.Revoke, Key = new MessageKey { RemoteJid = PeerPn, FromMe = false, Id = "TO_REVOKE" } } };
            await h.Receive(Info(Key(PeerPn, "REVOKE1"), revoke));
            await store.FlushAsync();

            Assert.That(await StoredSecret(store, Key(PeerPn, "TO_REVOKE")), Is.Null);
            Assert.That(await StoredSecret(store, Key(PeerPn, "KEEP")), Is.Not.Null);
            Assert.That(h.Keys.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task Receive_ACommentWithoutOwnSecretThenItsVote_StillWorks_WhenTheParentCameFromGetMessage()
        {
            using var h = new Harness(getMessage: key => Task.FromResult<Message?>(key.Id == "MSG1" ? WithSecret(20) : null));
            var vote = Addon(MessageAddonKind.PollVote, OurMessageAsThePeerSeesIt("MSG1"), Secret(20), new AddonJidPair("27000000001@s.whatsapp.net", PeerPn));
            await h.Receive(Info(Key(PeerPn, "VOTE1"), vote));
            Assert.That(h.Updates.Single().Single().Update.PollUpdates, Has.Count.EqualTo(1));
        }

        [Test]
        public void SocketExposesTheStore_AndKeyTypeIsRegistered()
        {
            using var h = new Harness();
            Assert.That(h.Socket.MessageSecretStore, Is.Not.Null);
            Assert.That(SignalKeyTypes.All, Does.Contain(SignalKeyTypes.MessageSecret));
            Assert.That(SignalKeyTypes.MessageSecret.Name, Is.EqualTo("message-secret"));
        }

        [Test]
        public async Task KeyType_RoundTripsThroughTheJsonCodec()
        {
            var record = new MessageSecretRecord { Secret = Secret(2), TimestampS = 5, ExpiresAtS = 9 };
            var decoded = (MessageSecretRecord)SignalKeyTypes.MessageSecret.DecodeObject(SignalKeyTypes.MessageSecret.EncodeObject(record));
            Assert.That(decoded.Secret, Is.EqualTo(Secret(2)));
            Assert.That(decoded.TimestampS, Is.EqualTo(5));
            Assert.That(decoded.ExpiresAtS, Is.EqualTo(9));
            await Task.CompletedTask;
        }

        // ================================================================== 5. over the wire: bot msmsg and sending

        private sealed class TestSocket : WASocket
        {
            public TestSocket(SocketConfig config) : base(config) { }
            public Task Inject(string jid, Party party) => Repository.InjectE2ESessionAsync(jid, party.Bundle());
        }

        private sealed class StubState : ISocketStateReader
        {
            public ChatModel? GetChat(string? jid) => null;
            public ContactModel? GetContact(string jid) => null;
            public MessageModel? GetMessage(string id) => null;
            public GroupMetadataModel? GetGroup(string jid) => null;
        }

        private sealed class Rig : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public InMemorySignalKeyStore Keys { get; } = new();
            public TestSocket Socket { get; }
            public ConcurrentQueue<MessageEventModel> Upserts { get; } = new();
            private readonly SocketConfig config;
            private readonly IDisposable tap;

            public Rig(GroupMetadataModel? group = null, Func<MessageKey, Task<Message?>>? getMessage = null)
            {
                Server = new FakeWaServer(Transport);
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
                config = new SocketConfig
                {
                    SessionName = "m8e-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = Quiet,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = Server.Root,
                    StateReader = new StubState(),
                    RetryRequestDelayMs = 0,
                    CachedGroupMetadata = (jid, _) => group != null && jid == group.ID
                        ? Task.FromResult<GroupMetadataModel?>(group)
                        : throw new InvalidOperationException("no group metadata expected for " + jid),
                };
                if (getMessage != null) config.GetMessage = (key, _) => getMessage(key);
                Socket = new TestSocket(config);
                // my own account has no other devices: a group send looks my account up too
                Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("9000000001", [])]).GetAwaiter().GetResult();
                tap = Socket.EV.OnSync(BaileysEvents.MessagesUpsert, m => Upserts.Enqueue(m));
            }

            public async Task ConnectAsync()
            {
                var connect = Socket.ConnectAsync();
                var handshake = Server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
                Socket.EV.Flush();
            }

            public void Dispose()
            {
                tap.Dispose();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static async Task<Rig> ConnectedRig(GroupMetadataModel? group = null, Func<MessageKey, Task<Message?>>? getMessage = null)
        {
            var rig = new Rig(group, getMessage);
            await rig.ConnectAsync();
            return rig;
        }

        private static BinaryNode BotStanza(string id, byte[] envelope, string targetId, params (string Key, string Value)[] extraMeta)
        {
            var meta = new BinaryNode("meta") { attrs = new() { ["target_id"] = targetId } };
            foreach (var (k, v) in extraMeta) meta.attrs[k] = v;
            return new BinaryNode("message")
            {
                attrs = new() { ["from"] = Bot, ["id"] = id, ["t"] = Start.ToUnixTimeSeconds().ToString(), ["type"] = "text" },
                content = new[]
                {
                    new BinaryNode("enc") { attrs = new() { ["type"] = "msmsg", ["v"] = "2" }, content = envelope },
                    meta,
                },
            };
        }

        private static byte[] BotEnvelope(string stanzaId, byte[] secret, Message reply, string targetSender)
        {
            var candidate = new BotMessageCandidate(stanzaId, targetSender, Bot);
            var enc = MessageSecretCrypto.EncryptBotMessage(reply.ToByteArray(), secret, Iv(9), candidate);
            return new MessageSecretMessage { Version = 1, EncIv = ByteString.CopyFrom(Iv(9)), EncPayload = ByteString.CopyFrom(enc) }.ToByteArray();
        }

        [Test]
        public async Task BotMsmsg_WithTheTargetsSecretInTheStore_IsDecryptedReceiptedAndUpserted()
        {
            using var rig = await ConnectedRig();
            rig.Socket.MessageSecretStore.Remember(Key(Bot, "TARGET1", fromMe: true), WithSecret(30), Start.ToUnixTimeSeconds());

            // a bot with no target_sender_jid keys on our LID
            var envelope = BotEnvelope("BOTREPLY1", Secret(30), new Message { Conversation = "hello from the bot" }, "9000000001@lid");
            rig.Server.Send(BotStanza("BOTREPLY1", envelope, "TARGET1"));

            var receipt = rig.Server.WaitFor(n => n.tag == "receipt" && n.getattr("id") == "BOTREPLY1", "a receipt for the bot reply");
            Assert.That(receipt.getattr("to"), Is.EqualTo(Bot));
            Assert.That(rig.Server.Count(n => n.tag == "ack" && n.getattr("id") == "BOTREPLY1"), Is.EqualTo(0), "the receipt answers the stanza");

            for (var i = 0; i < 400 && rig.Upserts.IsEmpty; i++) await Task.Delay(25);
            var upserted = rig.Upserts.Single().Messages.Single();
            Assert.That(upserted.Message.Conversation, Is.EqualTo("hello from the bot"));
            Assert.That(upserted.Key.RemoteJid, Is.EqualTo(Bot));
            Assert.That(upserted.Key.FromMe, Is.False);
        }

        [Test]
        public async Task BotMsmsg_WithTheSecretOnlyFromGetMessage_AndAPnKeyedTarget_IsDecrypted()
        {
            // an existing parent from before the store existed: found through getMessage; the bot names us by PN
            using var rig = await ConnectedRig(getMessage: key => Task.FromResult<Message?>(key.Id == "OLDTARGET" && key.FromMe ? WithSecret(31) : null));

            var envelope = BotEnvelope("BOTREPLY2", Secret(31), new Message { Conversation = "old target" }, "27000000001@s.whatsapp.net");
            rig.Server.Send(BotStanza("BOTREPLY2", envelope, "OLDTARGET", ("target_sender_jid", MePn)));

            rig.Server.WaitFor(n => n.tag == "receipt" && n.getattr("id") == "BOTREPLY2", "a receipt for the bot reply");
            for (var i = 0; i < 400 && rig.Upserts.IsEmpty; i++) await Task.Delay(25);
            Assert.That(rig.Upserts.Single().Messages.Single().Message.Conversation, Is.EqualTo("old target"));
        }

        [Test]
        public async Task BotMsmsg_WithoutTheTargetsSecret_IsNackedWith495_AndNotUpserted()
        {
            using var rig = await ConnectedRig();
            var envelope = BotEnvelope("BOTREPLY3", Secret(32), new Message { Conversation = "x" }, "9000000001@lid");
            rig.Server.Send(BotStanza("BOTREPLY3", envelope, "NEVERSEEN"));

            var ack = rig.Server.WaitFor(n => n.tag == "ack" && n.getattr("id") == "BOTREPLY3", "an ack for the bot reply");
            Assert.That(ack.getattr("error"), Is.EqualTo("495"));
            Assert.That(rig.Server.Count(n => n.tag == "receipt" && n.getattr("id") == "BOTREPLY3"), Is.EqualTo(0));
            Assert.That(rig.Upserts, Is.Empty);
        }

        [Test]
        public async Task BotMsmsg_WhenTheSecretDoesNotAuthenticate_OrTheEnvelopeIsBroken_IsNackedWith495()
        {
            using var rig = await ConnectedRig();
            rig.Socket.MessageSecretStore.Remember(Key(Bot, "TARGET4", fromMe: true), WithSecret(30));

            rig.Server.Send(BotStanza("BOTREPLY4", BotEnvelope("BOTREPLY4", Secret(77), new Message { Conversation = "x" }, "9000000001@lid"), "TARGET4"));
            Assert.That(rig.Server.WaitFor(n => n.tag == "ack" && n.getattr("id") == "BOTREPLY4", "an ack").getattr("error"), Is.EqualTo("495"));

            rig.Server.Send(BotStanza("BOTREPLY5", [1, 2, 3], "TARGET4"));
            Assert.That(rig.Server.WaitFor(n => n.tag == "ack" && n.getattr("id") == "BOTREPLY5", "an ack").getattr("error"), Is.EqualTo("495"));

            var noTarget = new BinaryNode("message")
            {
                attrs = new() { ["from"] = Bot, ["id"] = "BOTREPLY6", ["t"] = "1" },
                content = new[] { new BinaryNode("enc") { attrs = new() { ["type"] = "msmsg", ["v"] = "2" }, content = new byte[] { 1 } } },
            };
            rig.Server.Send(noTarget);
            Assert.That(rig.Server.WaitFor(n => n.tag == "ack" && n.getattr("id") == "BOTREPLY6", "an ack").getattr("error"), Is.EqualTo("495"));
            Assert.That(rig.Upserts, Is.Empty);
        }

        [Test]
        public async Task Send_StoresTheSecretBeforeTheRelay_AndARevokeDropsIt()
        {
            var group = new GroupMetadataModel { ID = Group, AddressingMode = "lid", Participants = [new GroupParticipantModel { ID = PeerLid }] };
            using var rig = await ConnectedRig(group);
            await rig.Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("150641817182376", [new FullJid { User = "150641817182376", Device = 0, Server = "lid" }])]);
            await rig.Socket.Inject(PeerLid, Party.Create());

            var store = rig.Socket.MessageSecretStore;
            await rig.Socket.RelayMessage(Group, WithSecret(40), new MessageRelayOptions { MessageID = "SENT1" });
            rig.Server.WaitFor(n => n.tag == "message", "the group message");
            await store.FlushAsync();

            var sent = Key(Group, "SENT1", fromMe: true);
            Assert.That(await StoredSecret(store, sent), Is.EqualTo(Secret(40)));
            Assert.That(rig.Keys.CountOf(SignalKeyTypes.MessageSecret), Is.EqualTo(1));

            // a retry of the same message does not store again, a revoke removes the record once it was sent
            var revoke = new Message { ProtocolMessage = new ProtocolMessage { Type = ProtocolMessage.Types.Type.Revoke, Key = new MessageKey { RemoteJid = Group, FromMe = true, Id = "SENT1" } } };
            await rig.Socket.RelayMessage(Group, revoke, new MessageRelayOptions { MessageID = "REVOKE1", AdditionalAttributes = new Dictionary<string, string> { ["edit"] = "7" } });
            await store.FlushAsync();

            Assert.That(await StoredSecret(store, sent), Is.Null);
            Assert.That(rig.Keys.CountOf(SignalKeyTypes.MessageSecret), Is.EqualTo(0));
        }

        // ================================================================== 6. reporting token helpers

        [Test]
        public void Reporting_TokenKeyAndContent_ProduceTheTokenOfGetMessageReportingToken()
        {
            var message = WithSecret(50, "report me");
            var bytes = message.ToByteArray();
            var key = new MessageKey { RemoteJid = PeerPn, FromMe = true, Id = "REP1" };

            var content = ReportingUtils.GetReportingTokenContent(bytes);
            Assert.That(content, Is.Not.Null);
            Assert.That(ReportingUtils.GetReportingTokenContent(new Message().ToByteArray()), Is.Null);

            var tokenKey = ReportingUtils.GetReportingTokenKey(Secret(50), "REP1", PeerPn, PeerPn);
            var expected = HMACSHA256.HashData(tokenKey, content!)[..16];
            var node = ReportingUtils.GetMessageReportingToken(bytes, message, key)!;
            var token = ((BinaryNode[])node.content)[0];
            Assert.That((byte[])token.content, Is.EqualTo(expected));
        }
    }

    internal static class KeyStoreCountExtensions
    {
        public static int CountOf(this InMemorySignalKeyStore store, SignalKeyType<MessageSecretRecord> type)
        {
            var ids = new List<string>();
            var listing = store.ListIdsAsync(type).GetAsyncEnumerator();
            try { while (listing.MoveNextAsync().AsTask().GetAwaiter().GetResult()) ids.Add(listing.Current); }
            finally { listing.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            return ids.Count;
        }
    }
}
