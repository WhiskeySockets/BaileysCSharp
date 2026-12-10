using System.Text;
using System.Text.Json;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Microsoft.Extensions.Time.Testing;
using Proto;
using static Proto.Message.Types;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M6 part C: poll vote / event response decryption (process-message.ts), settings / label / lock / LID sync-action events (chat-utils.ts,
    /// sync-action-utils.ts), blocklist (chats.ts, messages-recv.ts), newsletter notifications and layer order (messages-recv.ts, newsletter.ts)
    /// and LID-aware groups (groups.ts, messages-recv.ts, process-message.ts).
    /// </summary>
    public class M6PartCTests
    {
        private const string MeId = "27000000001:3@s.whatsapp.net";
        private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        private static DefaultLogger Log => new() { Level = LogLevel.Fatal };

        // Vectors produced with Node's crypto following Baileys decryptPollVote / decryptEventResponse (HMAC chain + AES-256-GCM with AAD).
        private static readonly byte[] EncKey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        private static readonly byte[] Iv = Enumerable.Range(0, 12).Select(i => (byte)(0xa0 + i)).ToArray();
        private const string PollVoteHex = "17b180826336977d8f59852500f72f5beb932adafd4d2263544d83bdab8516f3845ea9fe99f8b5b1d85f619219ab4b5cdb2cf81d24a90d17dc37d5e9281a8b5755cb859d99fc84dd4dc1a37581ac8c173e411bdf";
        private const string EventResponseHex = "a89bfbf78b1efbd6c5d1746d757eab0a51678b010b60a47e04bd5a";
        private const string OptionAHash = "ae1aceae2bd2b9efcfa80882f149b23b02191f4e0ce08193465fa426d807d4f2";
        private const string OptionBHash = "108ce05ea99b054126aef1d781d6f5685e6cbac295463aedbcb9f81639766d7d";
        private const string Creator = "27111111111@s.whatsapp.net";
        private const string Voter = "27222222222@s.whatsapp.net";

        private static ByteString Hex(string hex) => ByteString.CopyFrom(Convert.FromHexString(hex));

        // ============================================================ 4.14 poll / event decryption

        [Test]
        public void DecryptPollVote_MatchesTheBaileysVector()
        {
            var vote = new Message.Types.PollEncValue { EncPayload = Hex(PollVoteHex), EncIv = ByteString.CopyFrom(Iv) };
            var result = PollEventUtils.DecryptPollVote(vote, new PollContext(Creator, "3EB0POLLMSG", EncKey, Voter));

            Assert.That(result.SelectedOptions.Select(o => Convert.ToHexString(o.ToByteArray()).ToLowerInvariant()), Is.EqualTo(new[] { OptionAHash, OptionBHash }));
        }

        [Test]
        public void DecryptEventResponse_MatchesTheBaileysVector()
        {
            var response = PollEventUtils.DecryptEventResponse(Hex(EventResponseHex), ByteString.CopyFrom(Iv), new EventContext(Creator, "3EB0EVENTMSG", EncKey, Voter));

            Assert.That(response.Response, Is.EqualTo(EventResponseMessage.Types.EventResponseType.Going));
            Assert.That(response.TimestampMs, Is.EqualTo(1_800_000_123_456));
            Assert.That(response.ExtraGuestCount, Is.EqualTo(2));
        }

        [Test]
        public void Decrypt_WithAnyWrongContextValue_Fails()
        {
            var vote = new Message.Types.PollEncValue { EncPayload = Hex(PollVoteHex), EncIv = ByteString.CopyFrom(Iv) };
            Assert.Catch(() => PollEventUtils.DecryptPollVote(vote, new PollContext(Creator, "3EB0POLLMSG", EncKey, "27999999999@s.whatsapp.net")));
            Assert.Catch(() => PollEventUtils.DecryptPollVote(vote, new PollContext("27999999999@s.whatsapp.net", "3EB0POLLMSG", EncKey, Voter)));
            Assert.Catch(() => PollEventUtils.DecryptPollVote(vote, new PollContext(Creator, "OTHER", EncKey, Voter)));
            Assert.Catch(() => PollEventUtils.DecryptPollVote(vote, new PollContext(Creator, "3EB0POLLMSG", new byte[32], Voter)));
            // a poll vote must not decrypt as an event response (different label in the key derivation)
            Assert.Catch(() => PollEventUtils.DecryptEventResponse(vote, new EventContext(Creator, "3EB0POLLMSG", EncKey, Voter)));
        }

        [Test]
        public void GetKeyAuthor_FollowsBaileys()
        {
            Assert.That(PollEventUtils.GetKeyAuthor(new MessageKey { FromMe = true, RemoteJid = "a@s.whatsapp.net" }, "me@s.whatsapp.net"), Is.EqualTo("me@s.whatsapp.net"));
            Assert.That(PollEventUtils.GetKeyAuthor(new MessageKey { RemoteJid = "chat@g.us", Participant = "p@lid", ParticipantAlt = "p@s.whatsapp.net" }), Is.EqualTo("p@s.whatsapp.net"));
            Assert.That(PollEventUtils.GetKeyAuthor(new MessageKey { RemoteJid = "a@lid", RemoteJidAlt = "a@s.whatsapp.net" }), Is.EqualTo("a@s.whatsapp.net"));
            Assert.That(PollEventUtils.GetKeyAuthor(new MessageKey { RemoteJid = "chat@g.us", Participant = "p@s.whatsapp.net" }), Is.EqualTo("p@s.whatsapp.net"));
            Assert.That(PollEventUtils.GetKeyAuthor(new MessageKey { RemoteJid = "a@s.whatsapp.net" }), Is.EqualTo("a@s.whatsapp.net"));
            Assert.That(PollEventUtils.GetKeyAuthor(null), Is.EqualTo(""));
        }

        private static Message CreationMessage(byte[]? secret) => new()
        {
            MessageContextInfo = secret == null ? new MessageContextInfo() : new MessageContextInfo { MessageSecret = ByteString.CopyFrom(secret) },
        };

        private static WebMessageInfo PollVoteMessage() => new()
        {
            Key = new MessageKey { RemoteJid = Voter, FromMe = false, Id = "VOTE1" },
            MessageTimestamp = 1_800_000_100,
            Message = new Message
            {
                PollUpdateMessage = new PollUpdateMessage
                {
                    PollCreationMessageKey = new MessageKey { RemoteJid = Creator, FromMe = false, Id = "3EB0POLLMSG" },
                    Vote = new Message.Types.PollEncValue { EncPayload = Hex(PollVoteHex), EncIv = ByteString.CopyFrom(Iv) },
                    SenderTimestampMs = 1_800_000_099_000,
                },
            },
        };

        private static WebMessageInfo EventResponseMessageInfo() => new()
        {
            Key = new MessageKey { RemoteJid = Voter, FromMe = false, Id = "RESP1" },
            MessageTimestamp = 1_800_000_100,
            Message = new Message
            {
                EncEventResponseMessage = new EncEventResponseMessage
                {
                    EventCreationMessageKey = new MessageKey { RemoteJid = Creator, FromMe = false, Id = "3EB0EVENTMSG" },
                    EncPayload = Hex(EventResponseHex),
                    EncIv = ByteString.CopyFrom(Iv),
                },
            },
        };

        private sealed class Harness : IDisposable
        {
            public WASocket Socket { get; }
            public List<IReadOnlyList<MessageUpdate>> Updates { get; } = [];
            public List<GroupJoinRequest> JoinRequests { get; } = [];
            public List<GroupParticipantUpdateModel> ParticipantUpdates { get; } = [];
            public List<GroupMemberTagUpdate> MemberTags { get; } = [];
            public List<IReadOnlyList<GroupMetadataModel>> GroupUpserts { get; } = [];
            private readonly SocketConfig _config;
            private readonly List<IDisposable> _taps = [];

            public Harness(Func<MessageKey, Task<Message?>>? getMessage = null)
            {
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MeId, LID = "9000000001:3@lid" };
                _config = new SocketConfig
                {
                    SessionName = "m6c-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                    Logger = Log,
                    TransportFactory = () => new FakeTransport(),
                    TimeProvider = new FakeTimeProvider(Start),
                };
                if (getMessage != null) _config.GetMessage = (key, _) => getMessage(key);
                Socket = new WASocket(_config);
                _taps.Add(Socket.EV.OnSync(BaileysEvents.MessagesUpdate, Updates.Add));
                _taps.Add(Socket.EV.OnSync(BaileysEvents.GroupJoinRequest, JoinRequests.Add));
                _taps.Add(Socket.EV.OnSync(BaileysEvents.GroupParticipantsUpdate, ParticipantUpdates.Add));
                _taps.Add(Socket.EV.OnSync(BaileysEvents.GroupMemberTagUpdate, MemberTags.Add));
                _taps.Add(Socket.EV.OnSync(BaileysEvents.GroupsUpsert, GroupUpserts.Add));
            }

            public Task Process(WebMessageInfo message, Func<MessageKey, Task<Message?>>? getMessage = null)
                => ProcessMessageUtil.ProcessMessage(message, false, Socket.Creds, Socket.Keys, NullSocketStateReader.Instance, Socket.EV, _config.Logger, null, Socket.PlaceholderResends, getMessage);

            public void Dispose()
            {
                foreach (var tap in _taps) tap.Dispose();
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(_config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public async Task ProcessMessage_PollVote_EmitsMessagesUpdateWithPollUpdates()
        {
            using var h = new Harness();
            await h.Process(PollVoteMessage(), _ => Task.FromResult<Message?>(CreationMessage(EncKey)));

            var update = h.Updates.Single().Single();
            Assert.That(update.Key.Id, Is.EqualTo("3EB0POLLMSG"));
            var poll = update.Update.PollUpdates!.Single();
            Assert.That(poll.PollUpdateMessageKey.Id, Is.EqualTo("VOTE1"));
            Assert.That(poll.SenderTimestampMs, Is.EqualTo(1_800_000_099_000));
            Assert.That(poll.Vote.SelectedOptions, Has.Count.EqualTo(2));
            Assert.That(Convert.ToHexString(poll.Vote.SelectedOptions[0].ToByteArray()).ToLowerInvariant(), Is.EqualTo(OptionAHash));
        }

        [Test]
        public async Task ProcessMessage_EventResponse_EmitsMessagesUpdateWithEventResponses()
        {
            using var h = new Harness();
            await h.Process(EventResponseMessageInfo(), _ => Task.FromResult<Message?>(CreationMessage(EncKey)));

            var update = h.Updates.Single().Single();
            Assert.That(update.Key.Id, Is.EqualTo("3EB0EVENTMSG"));
            var response = update.Update.EventResponses!.Single();
            Assert.That(response.EventResponseMessageKey.Id, Is.EqualTo("RESP1"));
            Assert.That(response.TimestampMs, Is.EqualTo(1_800_000_123_456));
            Assert.That(response.EventResponseMessage.Response, Is.EqualTo(EventResponseMessage.Types.EventResponseType.Going));
        }

        [Test]
        public async Task ProcessMessage_Poll_CanUseTheSocketGetMessageCallback()
        {
            MessageKey? asked = null;
            using var h = new Harness(key => { asked = key; return Task.FromResult<Message?>(CreationMessage(EncKey)); });
            // ChatSocket hands SocketConfig.GetMessage to ProcessMessage in exactly this shape
            await h.Process(PollVoteMessage(), key => h.Socket.SocketConfig.GetMessage(key, CancellationToken.None));

            Assert.That(asked?.Id, Is.EqualTo("3EB0POLLMSG"));
            Assert.That(h.Updates, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task ProcessMessage_PollOrEvent_WithoutCreationMessageOrSecret_EmitsNothing()
        {
            using var h = new Harness();
            await h.Process(PollVoteMessage(), null);
            await h.Process(PollVoteMessage(), _ => Task.FromResult<Message?>(null));
            await h.Process(PollVoteMessage(), _ => Task.FromResult<Message?>(CreationMessage(null)));
            await h.Process(EventResponseMessageInfo(), _ => Task.FromResult<Message?>(CreationMessage(null)));
            await h.Process(EventResponseMessageInfo(), _ => Task.FromResult<Message?>(CreationMessage(new byte[32])));

            Assert.That(h.Updates, Is.Empty);
        }

        [Test]
        public async Task EventResponse_ForALidCreator_ResolvesTheCreatorToItsPhoneNumber()
        {
            using var h = new Harness();
            var message = EventResponseMessageInfo();
            message.Message.EncEventResponseMessage.EventCreationMessageKey = new MessageKey { RemoteJid = "120363000000000000@g.us", Participant = "9000000009@lid", Id = "3EB0EVENTMSG" };

            await PollEventUtils.ProcessEventResponseAsync(message, message.Message.EncEventResponseMessage, MeId,
                _ => Task.FromResult<Message?>(CreationMessage(EncKey)),
                lid => Task.FromResult<string?>(lid == "9000000009@lid" ? Creator : null), h.Socket.EV, Log);

            Assert.That(h.Updates.Single().Single().Update.EventResponses, Has.Count.EqualTo(1));
        }

        private const string GroupJid = "120363316366781779@g.us";
        private const string OwnLid = "272855514276008@lid";
        private const string OwnPn = "27772888549@s.whatsapp.net";
        private const string OtherLid = "150641817182376@lid";
        private const string OtherPn = "27333333333@s.whatsapp.net";

        private static Message.Types.PollEncValue EncryptVote(string creatorJid, string voterJid)
        {
            var vote = new PollVoteMessage();
            vote.SelectedOptions.Add(ByteString.CopyFrom(Convert.FromHexString(OptionAHash)));
            var sign = Encoding.UTF8.GetBytes("3EB0POLLMSG" + creatorJid + voterJid + "Poll Vote").Concat(new byte[] { 1 }).ToArray();
            var decKey = CryptoUtils.HmacSign(sign, CryptoUtils.HmacSign(EncKey, new byte[32]));
            var aad = Encoding.UTF8.GetBytes($"3EB0POLLMSG {voterJid}");
            var encrypted = CryptoUtils.EncryptAESGCM(vote.ToByteArray(), decKey, Iv, aad);
            return new Message.Types.PollEncValue { EncPayload = ByteString.CopyFrom(encrypted), EncIv = ByteString.CopyFrom(Iv) };
        }

        private static async Task<Harness> RunVote(string creatorJid, string voterJid, MessageKey voteKey, MessageKey creationKey, bool withMappings)
        {
            var h = new Harness();
            var message = new WebMessageInfo
            {
                Key = voteKey,
                Message = new Message { PollUpdateMessage = new PollUpdateMessage { PollCreationMessageKey = creationKey, Vote = EncryptVote(creatorJid, voterJid), SenderTimestampMs = 5 } },
            };
            var map = new Dictionary<string, string> { [OtherLid] = OtherPn, [OwnLid] = OwnPn };
            var rev = map.ToDictionary(kv => kv.Value, kv => kv.Key);
            await PollEventUtils.ProcessPollUpdateAsync(message, message.Message.PollUpdateMessage, OwnPn + "", _ => Task.FromResult<Message?>(CreationMessage(EncKey)),
                jid => Task.FromResult(withMappings && map.TryGetValue(jid, out var pn) ? pn : null), h.Socket.EV, Log,
                OwnLid, jid => Task.FromResult(withMappings && rev.TryGetValue(jid, out var lid) ? lid : null));
            return h;
        }

        [Test]
        public async Task PollVote_InALidGroup_DecryptsWithLidJids()
        {
            // creator is us (fromMe=false but participant is our own LID), voter is another member
            using var h = await RunVote(OwnLid, OtherLid,
                new MessageKey { RemoteJid = GroupJid, Participant = OtherLid, ParticipantAlt = OtherPn, Id = "VOTE1" },
                new MessageKey { RemoteJid = GroupJid, Participant = OwnLid, Id = "3EB0POLLMSG" }, true);
            Assert.That(h.Updates.Single().Single().Update.PollUpdates, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task PollVote_WithPhoneNumberJids_Decrypts()
        {
            using var h = await RunVote(OwnPn, OtherPn,
                new MessageKey { RemoteJid = GroupJid, Participant = OtherLid, ParticipantAlt = OtherPn, Id = "VOTE1" },
                new MessageKey { RemoteJid = GroupJid, Participant = OwnLid, Id = "3EB0POLLMSG" }, true);
            Assert.That(h.Updates.Single().Single().Update.PollUpdates, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task PollVote_MixedAddressing_DecryptsAndMissingFormsComeFromTheMappingStore()
        {
            using var h = await RunVote(OwnLid, OtherPn,
                new MessageKey { RemoteJid = GroupJid, Participant = OtherLid, Id = "VOTE1" },
                new MessageKey { RemoteJid = GroupJid, Participant = OwnPn, Id = "3EB0POLLMSG" }, true);
            Assert.That(h.Updates.Single().Single().Update.PollUpdates, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task PollVote_WhenNoCandidateMatches_EmitsNothing()
        {
            using var h = await RunVote("27000000999@s.whatsapp.net", OtherLid,
                new MessageKey { RemoteJid = GroupJid, Participant = OtherLid, Id = "VOTE1" },
                new MessageKey { RemoteJid = GroupJid, Participant = OwnLid, Id = "3EB0POLLMSG" }, true);
            Assert.That(h.Updates, Is.Empty);
        }

        [Test]
        public void UpdateMessageWith_PollUpdate_KeepsOneVotePerAuthorAndRetractsEmptyVotes()
        {
            var msg = new WebMessageInfo();
            PollUpdate Vote(string author, params string[] options)
            {
                var update = new PollUpdate { PollUpdateMessageKey = new MessageKey { RemoteJid = author, Id = Guid.NewGuid().ToString() }, Vote = new PollVoteMessage() };
                foreach (var option in options) update.Vote.SelectedOptions.Add(ByteString.CopyFromUtf8(option));
                return update;
            }

            PollEventUtils.UpdateMessageWithPollUpdate(msg, Vote("a@s.whatsapp.net", "x"));
            PollEventUtils.UpdateMessageWithPollUpdate(msg, Vote("b@s.whatsapp.net", "y"));
            PollEventUtils.UpdateMessageWithPollUpdate(msg, Vote("a@s.whatsapp.net", "z"));
            Assert.That(msg.PollUpdates, Has.Count.EqualTo(2));
            Assert.That(msg.PollUpdates.Single(p => p.PollUpdateMessageKey.RemoteJid == "a@s.whatsapp.net").Vote.SelectedOptions[0].ToStringUtf8(), Is.EqualTo("z"));

            PollEventUtils.UpdateMessageWithPollUpdate(msg, Vote("a@s.whatsapp.net"));
            Assert.That(msg.PollUpdates.Select(p => p.PollUpdateMessageKey.RemoteJid), Is.EqualTo(new[] { "b@s.whatsapp.net" }));
        }

        [Test]
        public void UpdateMessageWith_EventResponse_KeepsOneResponsePerAuthor()
        {
            var msg = new WebMessageInfo();
            EventResponse Resp(string author, long ts) => new() { EventResponseMessageKey = new MessageKey { RemoteJid = author }, TimestampMs = ts };
            PollEventUtils.UpdateMessageWithEventResponse(msg, Resp("a@s.whatsapp.net", 1));
            PollEventUtils.UpdateMessageWithEventResponse(msg, Resp("a@s.whatsapp.net", 2));
            Assert.That(msg.EventResponses.Single().TimestampMs, Is.EqualTo(2));
        }

        // ============================================================ 5.4 / 5.5 sync action events

        private sealed class Events : IDisposable
        {
            public EventEmitter Ev = new(Log, new FakeTimeProvider(Start));
            public List<SettingsUpdate> Settings = [];
            public List<ChatLock> Locks = [];
            public List<LidMapping> Mappings = [];
            public List<LabelEdit> LabelEdits = [];
            public List<LabelAssociationUpdate> Associations = [];
            public List<IReadOnlyList<ContactModel>> Contacts = [];
            public List<BlocklistSet> BlocklistSets = [];
            public List<BlocklistUpdate> BlocklistUpdates = [];
            private readonly List<IDisposable> _taps = [];

            public Events()
            {
                _taps.Add(Ev.OnSync(BaileysEvents.SettingsUpdate, Settings.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.ChatsLock, Locks.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.LidMappingUpdate, Mappings.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.LabelsEdit, LabelEdits.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.LabelsAssociation, Associations.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.ContactsUpsert, Contacts.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.BlocklistSet, BlocklistSets.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.BlocklistUpdate, BlocklistUpdates.Add));
            }

            public void Dispose()
            {
                foreach (var tap in _taps) tap.Dispose();
                Ev.Dispose();
            }
        }

        private static void Sync(Events e, SyncActionValue value, params string[] index)
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Me = new ContactModel { ID = MeId };
            ChatUtils.ProcessSyncAction(
                new ChatMutation { SyncAction = new SyncActionData { Value = value }, Index = index },
                e.Ev, creds, null, NullSocketStateReader.Instance, Log);
        }

        [Test]
        public void SyncAction_LocaleAndSettings_EmitSettingsUpdate()
        {
            using var e = new Events();
            Sync(e, new SyncActionValue { LocaleSetting = new SyncActionValue.Types.LocaleSetting { Locale = "af_ZA" } }, "setting_locale");
            Sync(e, new SyncActionValue { TimeFormatAction = new SyncActionValue.Types.TimeFormatAction { IsTwentyFourHourFormatEnabled = true } }, "time_format");
            Sync(e, new SyncActionValue { PrivacySettingRelayAllCalls = new SyncActionValue.Types.PrivacySettingRelayAllCalls { IsEnabled = true } }, "relay");
            Sync(e, new SyncActionValue { StatusPrivacy = new SyncActionValue.Types.StatusPrivacyAction { Mode = SyncActionValue.Types.StatusPrivacyAction.Types.StatusDistributionMode.Contacts } }, "status_privacy");
            Sync(e, new SyncActionValue { PrivacySettingDisableLinkPreviewsAction = new SyncActionValue.Types.PrivacySettingDisableLinkPreviewsAction { IsPreviewsDisabled = true } }, "links");
            Sync(e, new SyncActionValue { NotificationActivitySettingAction = new SyncActionValue.Types.NotificationActivitySettingAction { NotificationActivitySetting = SyncActionValue.Types.NotificationActivitySettingAction.Types.NotificationActivitySetting.Highlights } }, "notif");
            Sync(e, new SyncActionValue { PrivacySettingChannelsPersonalisedRecommendationAction = new SyncActionValue.Types.PrivacySettingChannelsPersonalisedRecommendationAction { IsUserOptedOut = true } }, "channels");

            Assert.That(e.Settings.Select(s => s.Setting), Is.EqualTo(new[]
            {
                "locale", "timeFormat", "privacySettingRelayAllCalls", "statusPrivacy", "disableLinkPreviews", "notificationActivitySetting", "channelsPersonalisedRecommendation",
            }));
            Assert.That(e.Settings[0].Value, Is.EqualTo("af_ZA"));
            Assert.That(((SyncActionValue.Types.TimeFormatAction)e.Settings[1].Value!).IsTwentyFourHourFormatEnabled, Is.True);
            Assert.That(e.Settings[5].Value, Is.EqualTo(SyncActionValue.Types.NotificationActivitySettingAction.Types.NotificationActivitySetting.Highlights));
        }

        [Test]
        public void SyncAction_EmptyLocale_IsNotAnEvent()
        {
            using var e = new Events();
            Sync(e, new SyncActionValue { LocaleSetting = new SyncActionValue.Types.LocaleSetting() }, "setting_locale");
            Assert.That(e.Settings, Is.Empty);
        }

        [Test]
        public void SyncAction_LockChat_EmitsChatsLock()
        {
            using var e = new Events();
            Sync(e, new SyncActionValue { LockChatAction = new SyncActionValue.Types.LockChatAction { Locked = true } }, "chat_lock", "27111111111@s.whatsapp.net");
            Sync(e, new SyncActionValue { LockChatAction = new SyncActionValue.Types.LockChatAction { Locked = false } }, "chat_lock", "27111111111@s.whatsapp.net");

            Assert.That(e.Locks, Is.EqualTo(new[] { new ChatLock("27111111111@s.whatsapp.net", true), new ChatLock("27111111111@s.whatsapp.net", false) }));
        }

        [Test]
        public void SyncAction_PnForLidChat_EmitsLidMappingUpdate()
        {
            using var e = new Events();
            Sync(e, new SyncActionValue { PnForLidChatAction = new SyncActionValue.Types.PnForLidChatAction { PnJid = "27111111111@s.whatsapp.net" } }, "pnForLidChat", "9000000009@lid");
            Sync(e, new SyncActionValue { PnForLidChatAction = new SyncActionValue.Types.PnForLidChatAction() }, "pnForLidChat", "9000000010@lid");

            Assert.That(e.Mappings, Is.EqualTo(new[] { new LidMapping("27111111111@s.whatsapp.net", "9000000009@lid") }));
        }

        [Test]
        public void SyncAction_ContactAction_EmitsContactAndMappingForAPnWithALid()
        {
            using var e = new Events();
            Sync(e, new SyncActionValue { ContactAction = new SyncActionValue.Types.ContactAction { FirstName = "Jan", LidJid = "9000000009@lid", Username = "jan" } }, "contact", "27111111111@s.whatsapp.net");

            var contact = e.Contacts.Single().Single();
            Assert.That(contact.ID, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(contact.Name, Is.EqualTo("Jan"));
            Assert.That(contact.LID, Is.EqualTo("9000000009@lid"));
            Assert.That(contact.Username, Is.EqualTo("jan"));
            Assert.That(contact.PhoneNumberJid, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(e.Mappings, Is.EqualTo(new[] { new LidMapping("27111111111@s.whatsapp.net", "9000000009@lid") }));
        }

        [Test]
        public void ProcessContactAction_LidIndexAndMissingIdCases()
        {
            var byLid = SyncActionUtils.ProcessContactAction(new SyncActionValue.Types.ContactAction { FullName = "Piet", PnJid = "27222222222@s.whatsapp.net" }, "9000000010@lid");
            Assert.That(byLid, Has.Count.EqualTo(1), "no mapping unless the index is a PN");
            Assert.That(byLid[0].Contact!.PhoneNumberJid, Is.EqualTo("27222222222@s.whatsapp.net"));
            Assert.That(byLid[0].Contact!.LID, Is.Null.Or.Empty);

            Assert.That(SyncActionUtils.ProcessContactAction(new SyncActionValue.Types.ContactAction { FullName = "x" }, null), Is.Empty);
            Assert.That(SyncActionUtils.ProcessContactAction(new SyncActionValue.Types.ContactAction { LidJid = "not-a-lid" }, "27111111111@s.whatsapp.net").Count, Is.EqualTo(1));
        }

        [Test]
        public void SyncAction_LidContact_EmitsAContactWithTheLid()
        {
            using var e = new Events();
            Sync(e, new SyncActionValue { LidContactAction = new SyncActionValue.Types.LidContactAction { FirstName = "Lid", Username = "lidder" } }, "lid_contact", "9000000009@lid");
            var contact = e.Contacts.Single().Single();
            Assert.That(contact.ID, Is.EqualTo("9000000009@lid"));
            Assert.That(contact.LID, Is.EqualTo("9000000009@lid"));
            Assert.That(contact.Name, Is.EqualTo("Lid"));
        }

        [Test]
        public void SyncAction_LabelEdit_EmitsLabelsEdit()
        {
            using var e = new Events();
            Sync(e, new SyncActionValue { LabelEditAction = new SyncActionValue.Types.LabelEditAction { Name = "Clients", Color = 4, PredefinedId = 3, Deleted = false } }, "label_edit", "7");
            Sync(e, new SyncActionValue { LabelEditAction = new SyncActionValue.Types.LabelEditAction { Name = "Old", Color = 1, Deleted = true } }, "label_edit", "8");

            Assert.That(e.LabelEdits, Is.EqualTo(new[] { new LabelEdit("7", "Clients", 4, false, "3"), new LabelEdit("8", "Old", 1, true) }));
        }

        [Test]
        public void SyncAction_LabelAssociation_EmitsChatAndMessageAssociations()
        {
            using var e = new Events();
            Sync(e, new SyncActionValue { LabelAssociationAction = new SyncActionValue.Types.LabelAssociationAction { Labeled = true } }, "label_jid", "7", "27111111111@s.whatsapp.net");
            Sync(e, new SyncActionValue { LabelAssociationAction = new SyncActionValue.Types.LabelAssociationAction { Labeled = false } }, "label_message", "7", "27111111111@s.whatsapp.net", "MSG1", "0", "0");

            Assert.That(e.Associations[0], Is.EqualTo(new LabelAssociationUpdate(new LabelAssociation("label_jid", "27111111111@s.whatsapp.net", "7", null), "add")));
            Assert.That(e.Associations[1], Is.EqualTo(new LabelAssociationUpdate(new LabelAssociation("label_message", "27111111111@s.whatsapp.net", "7", "MSG1"), "remove")));
        }

        // ============================================================ 5.5 label modification patches

        [Test]
        public void AddLabel_BuildsTheLabelEditPatch()
        {
            using var h = new Harness();
            var method = typeof(ChatSocket).GetMethod("ChatModificationToAppPatch", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var patch = (WAPatchCreate)method.Invoke(h.Socket, [new AddLabelChatModification { AddLabel = new LabelActionBody { Id = "9", Name = "VIP", Color = 5, PredefinedId = 2, Deleted = false } }, "ignored"])!;

            Assert.That(patch.Index, Is.EqualTo(new[] { "label_edit", "9" }));
            Assert.That(patch.Type, Is.EqualTo("regular"));
            Assert.That(patch.ApiVersion, Is.EqualTo(3));
            Assert.That(patch.SyncAction.LabelEditAction.Name, Is.EqualTo("VIP"));
            Assert.That(patch.SyncAction.LabelEditAction.Color, Is.EqualTo(5));
            Assert.That(patch.SyncAction.LabelEditAction.PredefinedId, Is.EqualTo(2));
        }

        // ============================================================ 5.6 blocklist

        private static Func<string, Task<string?>> Resolver(Dictionary<string, string> map) => key => Task.FromResult(map.TryGetValue(key, out var v) ? v : null);

        [Test]
        public async Task UpdateBlockStatus_BlockPn_SendsTheLidWithThePnJid()
        {
            var node = await BlocklistUtils.BuildUpdateBlockStatusNodeAsync("27111111111:5@s.whatsapp.net", "block",
                Resolver(new() { ["27111111111@s.whatsapp.net"] = "9000000009@lid" }), Resolver([]));

            Assert.That(node.tag, Is.EqualTo("iq"));
            Assert.That(node.attrs, Is.EqualTo(new Dictionary<string, string> { ["xmlns"] = "blocklist", ["to"] = Constants.S_WHATSAPP_NET, ["type"] = "set" }));
            var item = GenericUtils.GetBinaryNodeChild(node, "item")!;
            Assert.That(item.attrs, Is.EqualTo(new Dictionary<string, string> { ["action"] = "block", ["jid"] = "9000000009@lid", ["pn_jid"] = "27111111111@s.whatsapp.net" }));
            Assert.DoesNotThrow(() => BufferWriter.EncodeBinaryNode(node));
        }

        [Test]
        public async Task UpdateBlockStatus_BlockLid_ResolvesThePn()
        {
            var node = await BlocklistUtils.BuildUpdateBlockStatusNodeAsync("9000000009@lid", "block",
                Resolver([]), Resolver(new() { ["9000000009@lid"] = "27111111111:2@s.whatsapp.net" }));

            var item = GenericUtils.GetBinaryNodeChild(node, "item")!;
            Assert.That(item.attrs, Is.EqualTo(new Dictionary<string, string> { ["action"] = "block", ["jid"] = "9000000009@lid", ["pn_jid"] = "27111111111@s.whatsapp.net" }));
        }

        [Test]
        public async Task UpdateBlockStatus_Unblock_NeedsNoPnJid()
        {
            var fromLid = await BlocklistUtils.BuildUpdateBlockStatusNodeAsync("9000000009@lid", "unblock", Resolver([]), Resolver([]));
            Assert.That(GenericUtils.GetBinaryNodeChild(fromLid, "item")!.attrs, Is.EqualTo(new Dictionary<string, string> { ["action"] = "unblock", ["jid"] = "9000000009@lid" }));

            var fromPn = await BlocklistUtils.BuildUpdateBlockStatusNodeAsync("27111111111@s.whatsapp.net", "unblock", Resolver(new() { ["27111111111@s.whatsapp.net"] = "9000000009@lid" }), Resolver([]));
            Assert.That(GenericUtils.GetBinaryNodeChild(fromPn, "item")!.attrs, Is.EqualTo(new Dictionary<string, string> { ["action"] = "unblock", ["jid"] = "9000000009@lid" }));
        }

        [Test]
        public void UpdateBlockStatus_MissingMappingsAndBadJids_Fail400()
        {
            var noLid = Assert.ThrowsAsync<Boom>(() => BlocklistUtils.BuildUpdateBlockStatusNodeAsync("27111111111@s.whatsapp.net", "block", Resolver([]), Resolver([])));
            Assert.That(noLid!.Message, Does.StartWith("Unable to resolve LID for PN JID"));
            Assert.That(noLid.Data.StatusCode, Is.EqualTo(400));

            var noPn = Assert.ThrowsAsync<Boom>(() => BlocklistUtils.BuildUpdateBlockStatusNodeAsync("9000000009@lid", "block", Resolver([]), Resolver([])));
            Assert.That(noPn!.Message, Does.StartWith("Unable to resolve PN JID for LID"));

            var invalid = Assert.ThrowsAsync<Boom>(() => BlocklistUtils.BuildUpdateBlockStatusNodeAsync("120363000000000000@g.us", "block", Resolver([]), Resolver([])));
            Assert.That(invalid!.Message, Does.StartWith("Invalid jid"));
            Assert.That(invalid.Data.StatusCode, Is.EqualTo(400));

            Assert.ThrowsAsync<ArgumentException>(() => BlocklistUtils.BuildUpdateBlockStatusNodeAsync("9000000009@lid", "mute", Resolver([]), Resolver([])));
        }

        [Test]
        public void FetchBlocklist_RequestAndParse()
        {
            var request = BlocklistUtils.BuildFetchBlocklistNode();
            Assert.That(request.attrs, Is.EqualTo(new Dictionary<string, string> { ["xmlns"] = "blocklist", ["to"] = Constants.S_WHATSAPP_NET, ["type"] = "get" }));

            var result = new BinaryNode("iq")
            {
                content = new[] { new BinaryNode("list") { content = new[] {
                    new BinaryNode("item") { attrs = { ["jid"] = "9000000009@lid" } },
                    new BinaryNode("item") { attrs = { ["jid"] = "9000000010@lid" } } } } },
            };
            Assert.That(BlocklistUtils.ParseBlocklist(result), Is.EqualTo(new[] { "9000000009@lid", "9000000010@lid" }));
        }

        [Test]
        public void BlocklistNotification_EmitsOneUpdatePerItem()
        {
            using var e = new Events();
            var node = new BinaryNode("blocklist")
            {
                content = new[] {
                    new BinaryNode("item") { attrs = { ["jid"] = "9000000009@lid", ["action"] = "block" } },
                    new BinaryNode("item") { attrs = { ["jid"] = "9000000010@lid", ["action"] = "unblock" } } },
            };
            BlocklistUtils.EmitBlocklistNotification(node, e.Ev);

            Assert.That(e.BlocklistUpdates.Select(u => (u.Blocklist.Single(), u.Type)), Is.EqualTo(new[] { ("9000000009@lid", "add"), ("9000000010@lid", "remove") }));
        }

        [Test]
        public async Task AccountSyncBlocklistNotification_GoesThroughTheSocketAndEmits()
        {
            using var h = new Harness();
            var updates = new List<BlocklistUpdate>();
            using var tap = h.Socket.EV.OnSync(BaileysEvents.BlocklistUpdate, updates.Add);
            var node = new BinaryNode("notification")
            {
                attrs = { ["type"] = "account_sync", ["from"] = "s.whatsapp.net", ["id"] = "N1" },
                content = new[] { new BinaryNode("blocklist") { content = new[] { new BinaryNode("item") { attrs = { ["jid"] = "9000000009@lid", ["action"] = "block" } } } } },
            };

            await h.Socket.ProcessNotification(node);
            Assert.That(updates.Single().Type, Is.EqualTo("add"));
        }

        // ============================================================ 6.3 newsletter

        [Test]
        public void SocketLayers_FollowBaileysOrder()
        {
            Assert.That(typeof(NewsletterSocket).BaseType, Is.EqualTo(typeof(GroupSocket)));
            Assert.That(typeof(MessagesSendSocket).BaseType, Is.EqualTo(typeof(NewsletterSocket)));
            Assert.That(typeof(MessagesReceiveSocket).BaseType, Is.EqualTo(typeof(MessagesSendSocket)));
            Assert.That(typeof(BusinessSocket).BaseType, Is.EqualTo(typeof(MessagesReceiveSocket)));
            Assert.That(typeof(CommunitiesSocket).BaseType, Is.EqualTo(typeof(BusinessSocket)));
            Assert.That(typeof(WASocket).BaseType, Is.EqualTo(typeof(CommunitiesSocket)));
            Assert.That(typeof(WASocket).GetMethod("NewsletterFollow"), Is.Not.Null, "the newsletter API stays reachable from WASocket");
            Assert.That(typeof(WASocket).GetMethod("SendNewsletterMessage"), Is.Not.Null);
        }

        [Test]
        public void NewsletterQueryIds_AreTheV7Values()
        {
            Assert.That(NewsletterSocket.WAWebMexCreateNewsletterJobMutation, Is.EqualTo("8823471724422422"));
            Assert.That(NewsletterSocket.WAWebMexUpdateNewsletterJobMutation, Is.EqualTo("24250201037901610"));
            Assert.That(NewsletterSocket.WAWebMexMetaDataNewsletterJobMutation, Is.EqualTo("6563316087068696"));
            Assert.That(NewsletterSocket.WAWebMexFollowNewsletter, Is.EqualTo("24404358912487870"));
            Assert.That(NewsletterSocket.WAWebMexUnfollowNewsletter, Is.EqualTo("9767147403369991"));
            Assert.That(NewsletterSocket.WAWebMexMuteNewsletterJobMutation, Is.EqualTo("29766401636284406"));
            Assert.That(NewsletterSocket.WAWebMexUnmuteNewsletterJobMutation, Is.EqualTo("9864994326891137"));
            Assert.That(NewsletterSocket.WAWebMexDeleteNewsletterJobMutation, Is.EqualTo("30062808666639665"));
            Assert.That(NewsletterSocket.WAWebMexAdminCountNewsletterJobMutation, Is.EqualTo("7130823597031706"));
        }

        private sealed class NewsletterEvents : IDisposable
        {
            public EventEmitter Ev = new(Log, new FakeTimeProvider(Start));
            public List<NewsletterReaction> Reactions = [];
            public List<NewsletterView> Views = [];
            public List<NewsletterParticipantsUpdate> Participants = [];
            public List<NewsletterSettingsUpdate> Settings = [];
            public List<(WebMessageInfo Msg, MessageEventType Type)> Upserts = [];
            private readonly List<IDisposable> _taps = [];

            public NewsletterEvents()
            {
                _taps.Add(Ev.OnSync(BaileysEvents.NewsletterReaction, Reactions.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.NewsletterView, Views.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.NewsletterParticipantsUpdate, Participants.Add));
                _taps.Add(Ev.OnSync(BaileysEvents.NewsletterSettingsUpdate, Settings.Add));
            }

            public Task Handle(BinaryNode node) => NewsletterNotificationUtils.HandleAsync(node, Ev, (m, t) => { Upserts.Add((m, t)); return Task.CompletedTask; }, Log);

            public void Dispose()
            {
                foreach (var tap in _taps) tap.Dispose();
                Ev.Dispose();
            }
        }

        private static BinaryNode NewsletterNotification(params BinaryNode[] children)
            => new("notification") { attrs = { ["type"] = "newsletter", ["from"] = "120363000000000001@newsletter", ["participant"] = "9000000009@lid", ["id"] = "N1" }, content = children };

        [Test]
        public async Task NewsletterNotification_ReactionViewParticipantAndSettings_EmitEvents()
        {
            using var e = new NewsletterEvents();
            await e.Handle(NewsletterNotification(
                new BinaryNode("reaction") { attrs = { ["message_id"] = "77" }, content = new[] { new BinaryNode("reaction") { content = Encoding.UTF8.GetBytes("\U0001F44D") } } },
                new BinaryNode("view") { attrs = { ["message_id"] = "77" }, content = Encoding.UTF8.GetBytes("42") },
                new BinaryNode("participant") { attrs = { ["jid"] = "9000000011@lid", ["action"] = "promote", ["role"] = "ADMIN" } },
                new BinaryNode("update")
                {
                    content = new[] { new BinaryNode("settings") { content = new[] {
                        new BinaryNode("name") { content = Encoding.UTF8.GetBytes("New name") },
                        new BinaryNode("description") { content = Encoding.UTF8.GetBytes("New desc") } } } },
                }));

            const string channel = "120363000000000001@newsletter";
            Assert.That(e.Reactions.Single(), Is.EqualTo(new NewsletterReaction(channel, "77", "\U0001F44D", 1, null)));
            Assert.That(e.Views.Single(), Is.EqualTo(new NewsletterView(channel, "77", 42)));
            Assert.That(e.Participants.Single(), Is.EqualTo(new NewsletterParticipantsUpdate(channel, "9000000009@lid", "9000000011@lid", "ADMIN", "promote")));
            Assert.That(e.Settings.Single().Id, Is.EqualTo(channel));
            Assert.That((Dictionary<string, string>)e.Settings.Single().Update!, Is.EqualTo(new Dictionary<string, string> { ["name"] = "New name", ["description"] = "New desc" }));
        }

        [Test]
        public async Task NewsletterNotification_ViewWithoutCountAndUpdateWithoutSettings()
        {
            using var e = new NewsletterEvents();
            await e.Handle(NewsletterNotification(
                new BinaryNode("view") { attrs = { ["message_id"] = "5" } },
                new BinaryNode("update") { content = new[] { new BinaryNode("other") } },
                new BinaryNode("surprise")));

            Assert.That(e.Views.Single().Count, Is.EqualTo(0));
            Assert.That(e.Settings, Is.Empty);
        }

        [Test]
        public async Task NewsletterNotification_PlaintextMessage_IsUpsertedAsAppend()
        {
            using var e = new NewsletterEvents();
            var message = new Message { Conversation = "hello channel" };
            await e.Handle(NewsletterNotification(new BinaryNode("message")
            {
                attrs = { ["message_id"] = "CHAN1", ["t"] = "1800000050" },
                content = new[] { new BinaryNode("plaintext") { content = message.ToByteArray() } },
            }));

            var (msg, type) = e.Upserts.Single();
            Assert.That(type, Is.EqualTo(MessageEventType.Append));
            Assert.That(msg.Key.RemoteJid, Is.EqualTo("120363000000000001@newsletter"));
            Assert.That(msg.Key.Id, Is.EqualTo("CHAN1"));
            Assert.That(msg.Key.FromMe, Is.False);
            Assert.That(msg.MessageTimestamp, Is.EqualTo(1_800_000_050UL));
            Assert.That(msg.Message.Conversation, Is.EqualTo("hello channel"));
        }

        [Test]
        public async Task NewsletterNotification_GarbagePlaintext_IsSwallowed()
        {
            using var e = new NewsletterEvents();
            await e.Handle(NewsletterNotification(new BinaryNode("message") { content = new[] { new BinaryNode("plaintext") { content = new byte[] { 0xff, 0xff, 0xff } } } }));
            Assert.That(e.Upserts, Is.Empty);
        }

        [Test]
        public async Task NewsletterNotification_ThroughTheSocket_Emits()
        {
            using var h = new Harness();
            var views = new List<NewsletterView>();
            using var tap = h.Socket.EV.OnSync(BaileysEvents.NewsletterView, views.Add);
            await h.Socket.ProcessNotification(NewsletterNotification(new BinaryNode("view") { attrs = { ["message_id"] = "9" }, content = Encoding.UTF8.GetBytes("3") }));
            Assert.That(views.Single().Count, Is.EqualTo(3));
        }

        [Test]
        public void NewsletterReact_And_FetchMessages_NodeShapes()
        {
            var react = NewsletterSocket.BuildNewsletterReactNode("120363000000000001@newsletter", "77", "\U0001F44D", "T1");
            Assert.That(react.tag, Is.EqualTo("message"));
            Assert.That(react.attrs, Is.EqualTo(new Dictionary<string, string> { ["to"] = "120363000000000001@newsletter", ["type"] = "reaction", ["server_id"] = "77", ["id"] = "T1" }));
            Assert.That(GenericUtils.GetBinaryNodeChild(react, "reaction")!.attrs, Is.EqualTo(new Dictionary<string, string> { ["code"] = "\U0001F44D" }));

            var unreact = NewsletterSocket.BuildNewsletterReactNode("120363000000000001@newsletter", "77", null, "T2");
            Assert.That(unreact.attrs["edit"], Is.EqualTo("7"));
            Assert.That(GenericUtils.GetBinaryNodeChild(unreact, "reaction")!.attrs, Is.Empty);
            Assert.DoesNotThrow(() => BufferWriter.EncodeBinaryNode(unreact));

            var fetch = NewsletterSocket.BuildNewsletterFetchMessagesNode("jid", "120363000000000001@newsletter", 20, 5, 0, "T3");
            Assert.That(fetch.attrs, Is.EqualTo(new Dictionary<string, string> { ["id"] = "T3", ["type"] = "get", ["to"] = "@s.whatsapp.net", ["xmlns"] = "newsletter" }));
            Assert.That(GenericUtils.GetBinaryNodeChild(fetch, "messages")!.attrs, Is.EqualTo(new Dictionary<string, string> { ["type"] = "jid", ["jid"] = "120363000000000001@newsletter", ["count"] = "20", ["before"] = "5" }));
            var withAfter = NewsletterSocket.BuildNewsletterFetchMessagesNode("jid", "j@newsletter", 1, null, 9, "T4");
            Assert.That(GenericUtils.GetBinaryNodeChild(withAfter, "messages")!.attrs, Is.EqualTo(new Dictionary<string, string> { ["type"] = "jid", ["jid"] = "j@newsletter", ["count"] = "1", ["after"] = "9" }));
        }

        // ============================================================ 6.5 groups

        private static BinaryNode GroupResult()
        {
            var group = new BinaryNode("group")
            {
                attrs =
                {
                    ["id"] = "120363111111111111", ["notify"] = "Group", ["addressing_mode"] = "lid", ["subject"] = "Dev chat",
                    ["s_o"] = "9000000009@lid", ["s_o_pn"] = "27111111111@s.whatsapp.net", ["s_o_username"] = "owner_u", ["s_t"] = "1700000001",
                    ["creation"] = "1700000000", ["creator"] = "9000000009:4@lid", ["creator_pn"] = "27111111111:4@s.whatsapp.net",
                    ["creator_username"] = "owner_u", ["creator_country_code"] = "ZA",
                },
                content = new[]
                {
                    new BinaryNode("description") { attrs = { ["id"] = "D1", ["participant"] = "9000000009:4@lid", ["participant_pn"] = "27111111111:4@s.whatsapp.net", ["participant_username"] = "owner_u", ["t"] = "1700000002" },
                        content = new[] { new BinaryNode("body") { content = Encoding.UTF8.GetBytes("About us") } } },
                    new BinaryNode("linked_parent") { attrs = { ["jid"] = "120363222222222222@g.us" } },
                    new BinaryNode("announcement"),
                    new BinaryNode("membership_approval_mode"),
                    new BinaryNode("member_add_mode") { content = Encoding.UTF8.GetBytes("all_member_add") },
                    new BinaryNode("ephemeral") { attrs = { ["expiration"] = "86400" } },
                    new BinaryNode("participant") { attrs = { ["jid"] = "9000000009@lid", ["phone_number"] = "27111111111@s.whatsapp.net", ["type"] = "superadmin", ["participant_username"] = "owner_u" } },
                    new BinaryNode("participant") { attrs = { ["jid"] = "27333333333@s.whatsapp.net", ["lid"] = "9000000033@lid" } },
                    new BinaryNode("participant") { attrs = { ["jid"] = "9000000044@lid", ["phone_number"] = "not-a-pn", ["username"] = "plain_u", ["type"] = "admin" } },
                },
            };
            return new BinaryNode("iq") { content = new[] { group } };
        }

        [Test]
        public void ExtractGroupMetadata_ParsesTheLidAwareFields()
        {
            var m = GroupUtils.ExtractGroupMetadata(GroupResult());

            Assert.That(m.ID, Is.EqualTo("120363111111111111@g.us"));
            Assert.That(m.Notify, Is.EqualTo("Group"));
            Assert.That(m.AddressingMode, Is.EqualTo("lid"));
            Assert.That(m.Subject, Is.EqualTo("Dev chat"));
            Assert.That(m.SubjectOwner, Is.EqualTo("9000000009@lid"));
            Assert.That(m.SubjectOwnerPn, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(m.SubjectOwnerUsername, Is.EqualTo("owner_u"));
            Assert.That(m.SubjectTime, Is.EqualTo(1700000001UL));
            Assert.That(m.Creation, Is.EqualTo(1700000000UL));
            Assert.That(m.Owner, Is.EqualTo("9000000009@lid"), "device is stripped");
            Assert.That(m.OwnerPn, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(m.OwnerUsername, Is.EqualTo("owner_u"));
            Assert.That(m.OwnerCountryCode, Is.EqualTo("ZA"));
            Assert.That(m.Desc, Is.EqualTo("About us"));
            Assert.That(m.DescID, Is.EqualTo("D1"));
            Assert.That(m.DescOwner, Is.EqualTo("9000000009@lid"));
            Assert.That(m.DescOwnerPn, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(m.DescOwnerUsername, Is.EqualTo("owner_u"));
            Assert.That(m.DescTime, Is.EqualTo(1700000002UL));
            Assert.That(m.LinkedParent, Is.EqualTo("120363222222222222@g.us"));
            Assert.That(m.Announce, Is.True);
            Assert.That(m.Restrict, Is.False);
            Assert.That(m.JoinApprovalMode, Is.True);
            Assert.That(m.MemberAddMode, Is.True);
            Assert.That(m.EphemeralDuration, Is.EqualTo(86400UL));
            Assert.That(m.Size, Is.EqualTo(3UL), "no size attribute: the participant count");
        }

        [Test]
        public void ExtractGroupMetadata_Participants_KeepOnlyTheOtherKindOfAddress()
        {
            var p = GroupUtils.ExtractGroupMetadata(GroupResult()).Participants;

            Assert.That(p[0].ID, Is.EqualTo("9000000009@lid"));
            Assert.That(p[0].PhoneNumber, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(p[0].Lid, Is.Null);
            Assert.That(p[0].ParticipantType, Is.EqualTo("superadmin"));
            Assert.That(p[0].Username, Is.EqualTo("owner_u"));

            Assert.That(p[1].ID, Is.EqualTo("27333333333@s.whatsapp.net"));
            Assert.That(p[1].Lid, Is.EqualTo("9000000033@lid"));
            Assert.That(p[1].PhoneNumber, Is.Null);
            Assert.That(p[1].ParticipantType, Is.Null);

            Assert.That(p[2].PhoneNumber, Is.Null, "an invalid phone_number is dropped");
            Assert.That(p[2].Username, Is.EqualTo("plain_u"));
            Assert.That(p[2].ParticipantType, Is.EqualTo("admin"));
        }

        [Test]
        public void ExtractGroupMetadata_DefaultsAndErrors()
        {
            var m = GroupUtils.ExtractGroupMetadata(new BinaryNode("iq") { content = new[] { new BinaryNode("group") { attrs = { ["id"] = "123@g.us", ["subject"] = "S", ["creation"] = "1", ["size"] = "50" } } } });
            Assert.That(m.AddressingMode, Is.EqualTo("pn"));
            Assert.That(m.Size, Is.EqualTo(50UL));
            Assert.That(m.Owner, Is.Null);
            Assert.That(m.Desc, Is.Null);
            Assert.That(m.LinkedParent, Is.Null);

            var noGroup = Assert.Throws<Boom>(() => GroupUtils.ExtractGroupMetadata(new BinaryNode("iq")));
            Assert.That(noGroup!.Message, Does.Contain("missing <group> node"));

            var error = Assert.Throws<Boom>(() => GroupUtils.ExtractGroupMetadata(new BinaryNode("iq") { content = new[] { new BinaryNode("error") { attrs = { ["code"] = "403", ["text"] = "forbidden" } } } }));
            Assert.That(error!.Message, Is.EqualTo("forbidden"));
            Assert.That(error.Data.StatusCode, Is.EqualTo(403));

            var noId = Assert.Throws<Boom>(() => GroupUtils.ExtractGroupMetadata(new BinaryNode("iq") { content = new[] { new BinaryNode("group") } }));
            Assert.That(noId!.Message, Does.Contain("missing group id"));
        }

        [Test]
        public void ParticipantStubParameters_RoundTripAndAcceptPlainJids()
        {
            var participant = new GroupParticipantModel { ID = "9000000009@lid", PhoneNumber = "27111111111@s.whatsapp.net", ParticipantType = "admin", Username = "u" };
            var json = GroupUtils.SerializeParticipant(participant);
            Assert.That(JsonDocument.Parse(json).RootElement.GetProperty("phoneNumber").GetString(), Is.EqualTo("27111111111@s.whatsapp.net"));

            var back = GroupUtils.ParseStubParticipant(json);
            Assert.That(back.ID, Is.EqualTo(participant.ID));
            Assert.That(back.PhoneNumber, Is.EqualTo(participant.PhoneNumber));
            Assert.That(back.ParticipantType, Is.EqualTo("admin"));
            Assert.That(back.Username, Is.EqualTo("u"));

            var plain = GroupUtils.ParseStubParticipant("27111111111@s.whatsapp.net");
            Assert.That(plain.ID, Is.EqualTo("27111111111@s.whatsapp.net"));
        }

        private static BinaryNode GroupNotification(BinaryNode child, string? participant = "9000000009@lid", string? participantPn = "27111111111@s.whatsapp.net")
        {
            var node = new BinaryNode("notification") { attrs = { ["type"] = "w:gp2", ["from"] = "120363111111111111@g.us", ["id"] = "N1", ["t"] = "1800000100" }, content = new[] { child } };
            if (participant != null) node.attrs["participant"] = participant;
            if (participantPn != null) node.attrs["participant_pn"] = participantPn;
            node.attrs["participant_username"] = "actor_u";
            return node;
        }

        [Test]
        public async Task GroupNotification_Add_CarriesLidAwareParticipantsAsStubParameters()
        {
            using var h = new Harness();
            var msg = await h.Socket.ProcessNotification(GroupNotification(new BinaryNode("add")
            {
                content = new[] { new BinaryNode("participant") { attrs = { ["jid"] = "9000000044@lid", ["phone_number"] = "27444444444@s.whatsapp.net" } } },
            }));

            Assert.That(msg!.MessageStubType, Is.EqualTo(WebMessageInfo.Types.StubType.GroupParticipantAdd));
            var parsed = GroupUtils.ParseStubParticipant(msg.MessageStubParameters.Single());
            Assert.That(parsed.ID, Is.EqualTo("9000000044@lid"));
            Assert.That(parsed.PhoneNumber, Is.EqualTo("27444444444@s.whatsapp.net"));
        }

        [Test]
        public async Task GroupNotification_RemoveBySelf_IsLeave_ByLidOrPn()
        {
            using var h = new Harness();
            var byLid = await h.Socket.ProcessNotification(GroupNotification(new BinaryNode("remove") { content = new[] { new BinaryNode("participant") { attrs = { ["jid"] = "9000000009@lid" } } } }));
            Assert.That(byLid!.MessageStubType, Is.EqualTo(WebMessageInfo.Types.StubType.GroupParticipantLeave));

            var byPn = await h.Socket.ProcessNotification(GroupNotification(new BinaryNode("remove") { content = new[] { new BinaryNode("participant") { attrs = { ["jid"] = "27111111111@s.whatsapp.net" } } } }, participant: null));
            Assert.That(byPn!.MessageStubType, Is.EqualTo(WebMessageInfo.Types.StubType.GroupParticipantLeave));

            var other = await h.Socket.ProcessNotification(GroupNotification(new BinaryNode("remove") { content = new[] { new BinaryNode("participant") { attrs = { ["jid"] = "9000000055@lid" } } } }));
            Assert.That(other!.MessageStubType, Is.EqualTo(WebMessageInfo.Types.StubType.GroupParticipantRemove));
        }

        [Test]
        public async Task GroupNotification_Create_UpsertsGroupWithTheAuthorFields()
        {
            using var h = new Harness();
            var create = new BinaryNode("create") { content = ((BinaryNode[])GroupResult().content) };
            var msg = await h.Socket.ProcessNotification(GroupNotification(create));

            Assert.That(msg!.MessageStubType, Is.EqualTo(WebMessageInfo.Types.StubType.GroupCreate));
            Assert.That(msg.Key.Participant, Is.EqualTo("9000000009@lid"));
            Assert.That(msg.Key.ParticipantAlt, Is.EqualTo("27111111111@s.whatsapp.net"));
            var upsert = h.GroupUpserts.Single().Single();
            Assert.That(upsert.Author, Is.EqualTo("9000000009@lid"));
            Assert.That(upsert.AuthorPn, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(upsert.AuthorUsername, Is.EqualTo("actor_u"));
            Assert.That(upsert.OwnerPn, Is.EqualTo("27111111111@s.whatsapp.net"));
        }

        [Test]
        public async Task GroupNotification_MembershipRequests_BuildTheJoinRequestStub()
        {
            using var h = new Harness();
            var created = await h.Socket.ProcessNotification(GroupNotification(new BinaryNode("created_membership_requests")
            {
                attrs = { ["request_method"] = "invite_link" },
                content = new[] { new BinaryNode("participant") { attrs = { ["jid"] = "9000000066@lid", ["phone_number"] = "27666666666@s.whatsapp.net" } } },
            }, participant: "9000000066@lid", participantPn: "27666666666@s.whatsapp.net"));
            Assert.That(created!.MessageStubType, Is.EqualTo(WebMessageInfo.Types.StubType.GroupMembershipJoinApprovalRequestNonAdminAdd));
            Assert.That(created.MessageStubParameters[1], Is.EqualTo("created"));
            Assert.That(created.MessageStubParameters[2], Is.EqualTo("invite_link"));
            Assert.That(GroupUtils.ParseJoinRequestParticipant(created.MessageStubParameters[0]), Is.EqualTo(("9000000066@lid", "27666666666@s.whatsapp.net")));

            // the requester withdrew: affected == acting -> revoked; an admin acting -> rejected
            var revoked = await h.Socket.ProcessNotification(GroupNotification(new BinaryNode("revoked_membership_requests") { content = new[] { new BinaryNode("participant") { attrs = { ["jid"] = "9000000066@lid" } } } }, participant: "9000000066@lid"));
            Assert.That(revoked!.MessageStubParameters[1], Is.EqualTo("revoked"));
            var rejected = await h.Socket.ProcessNotification(GroupNotification(new BinaryNode("revoked_membership_requests") { content = new[] { new BinaryNode("participant") { attrs = { ["jid"] = "9000000066@lid" } } } }, participant: "9000000009@lid"));
            Assert.That(rejected!.MessageStubParameters[1], Is.EqualTo("rejected"));
        }

        [Test]
        public async Task GroupNotification_Description_SetsTheStub()
        {
            using var h = new Harness();
            var msg = await h.Socket.ProcessNotification(GroupNotification(new BinaryNode("description") { content = new[] { new BinaryNode("body") { content = Encoding.UTF8.GetBytes("New description") } } }));
            Assert.That(msg!.MessageStubType, Is.EqualTo(WebMessageInfo.Types.StubType.GroupChangeDescription));
            Assert.That(msg.MessageStubParameters, Is.EqualTo(new[] { "New description" }));
        }

        [Test]
        public async Task ProcessMessage_JoinRequestStub_EmitsGroupJoinRequest()
        {
            using var h = new Harness();
            var message = new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = "120363111111111111@g.us", Participant = "9000000066@lid", ParticipantAlt = "27666666666@s.whatsapp.net", ParticipantUsername = "req_u", Id = "N1" },
                MessageStubType = WebMessageInfo.Types.StubType.GroupMembershipJoinApprovalRequestNonAdminAdd,
                MessageTimestamp = 1_800_000_100,
            };
            message.MessageStubParameters.Add(GroupUtils.SerializeJoinRequestParticipant("9000000066@lid", "27666666666@s.whatsapp.net"));
            message.MessageStubParameters.Add("created");
            message.MessageStubParameters.Add("non_admin_add");
            await h.Process(message);

            Assert.That(h.JoinRequests.Single(), Is.EqualTo(new GroupJoinRequest("120363111111111111@g.us", "9000000066@lid", "27666666666@s.whatsapp.net", "req_u", "9000000066@lid", "27666666666@s.whatsapp.net", "created", "non_admin_add")));
        }

        [Test]
        public async Task ProcessMessage_ParticipantStub_EmitsParticipantsWithPhoneNumbers()
        {
            using var h = new Harness();
            var message = new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = "120363111111111111@g.us", Participant = "9000000009@lid", ParticipantAlt = "27111111111@s.whatsapp.net", Id = "N2" },
                MessageStubType = WebMessageInfo.Types.StubType.GroupParticipantAdd,
                MessageTimestamp = 1_800_000_100,
            };
            message.MessageStubParameters.Add(GroupUtils.SerializeParticipant(new GroupParticipantModel { ID = "9000000044@lid", PhoneNumber = "27444444444@s.whatsapp.net" }));
            // the legacy plain-jid form is still understood
            message.MessageStubParameters.Add("27555555555@s.whatsapp.net");
            await h.Process(message);

            var update = h.ParticipantUpdates.Single();
            Assert.That(update.Action, Is.EqualTo("add"));
            Assert.That(update.Author, Is.EqualTo("9000000009@lid"));
            Assert.That(update.AuthorPn, Is.EqualTo("27111111111@s.whatsapp.net"));
            Assert.That(update.Participants.Select(p => p.ID), Is.EqualTo(new[] { "9000000044@lid", "27555555555@s.whatsapp.net" }));
            Assert.That(update.Participants[0].PhoneNumber, Is.EqualTo("27444444444@s.whatsapp.net"));
        }

        [Test]
        public async Task ProcessMessage_GroupMemberLabelChange_EmitsTheMemberTagUpdate()
        {
            using var h = new Harness();
            var message = new WebMessageInfo
            {
                Key = new MessageKey { RemoteJid = "120363111111111111@g.us", Participant = "9000000009@lid", ParticipantAlt = "27111111111@s.whatsapp.net", Id = "N3" },
                MessageTimestamp = 1_800_000_100,
                Message = new Message
                {
                    ProtocolMessage = new ProtocolMessage
                    {
                        Type = ProtocolMessage.Types.Type.GroupMemberLabelChange,
                        MemberLabel = new MemberLabel { Label = "Moderator", LabelTimestamp = 1_800_000_090 },
                    },
                },
            };
            await h.Process(message);

            Assert.That(h.MemberTags.Single(), Is.EqualTo(new GroupMemberTagUpdate("120363111111111111@g.us", "9000000009@lid", "27111111111@s.whatsapp.net", "Moderator", 1_800_000_100)));

            // an empty label means the member removed their tag: still an update, with an empty label
            message.Message.ProtocolMessage.MemberLabel = new MemberLabel();
            await h.Process(message);
            Assert.That(h.MemberTags, Has.Count.EqualTo(2));
            Assert.That(h.MemberTags[1].Label, Is.EqualTo(""));
        }
    }
}
