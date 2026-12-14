using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Sending;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Tests.Signal;
using Proto;
using System.Net;
using System.Text;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>
    /// M8 part C (sending): the stanza decisions of <c>relayMessage</c> (biz node, decrypt-fail, native_flow_name, view once meta, retry resend,
    /// own-device classification, sender-key memory, partial encryption failure, group addressing, status), tctoken atomicity, the status receipt
    /// class and the media safety checks. The relay tests run the real socket over a <see cref="FakeTransport"/> with a <see cref="FakeWaServer"/>.
    /// </summary>
    public class M8PartCTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly DefaultLogger Quiet = new() { Level = LogLevel.Fatal };

        private const string MePn = "27000000001:3@s.whatsapp.net";
        private const string MeLid = "9000000001:3@lid";
        private const string PeerPn = "27123456789@s.whatsapp.net";
        private const string PeerLid = "150641817182376@lid";
        private const string Group = "120363000000000001@g.us";

        // ------------------------------------------------------------------ rig

        private sealed class TestSocket : WASocket
        {
            public TestSocket(SocketConfig config) : base(config) { }
            public Task Inject(string jid, Party party) => Repository.InjectE2ESessionAsync(jid, party.Bundle());
            public SignalRepository Signal => Repository;
        }

        private sealed class Rig : IDisposable
        {
            public FakeTransport Transport { get; } = new();
            public FakeWaServer Server { get; }
            public InMemorySignalKeyStore Keys { get; } = new();
            public TestSocket Socket { get; }
            private readonly SocketConfig config;

            public Rig(GroupMetadataModel? group = null, bool connected = true)
            {
                Server = new FakeWaServer(Transport);
                var creds = AuthenticationUtils.InitAuthCreds();
                creds.Me = new ContactModel { ID = MePn, LID = MeLid };
                creds.Account = new BaileysCSharp.Core.Auth.Account { Details = [1], AccountSignature = [2], AccountSignatureKey = [3], DeviceSignature = [4] };
                config = new SocketConfig
                {
                    SessionName = "m8c-" + Guid.NewGuid().ToString("N"),
                    Auth = new AuthenticationState { Creds = creds, Keys = Keys },
                    Logger = Quiet,
                    TransportFactory = () => Transport,
                    NoiseCertificateRoot = Server.Root,
                    CachedGroupMetadata = (jid, _) => group != null && jid == group.ID
                        ? Task.FromResult<GroupMetadataModel?>(group)
                        : throw new InvalidOperationException("no group metadata expected for " + jid),
                };
                Socket = new TestSocket(config);
                // my own account has no other devices: a group send looks my account up too
                Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("9000000001", [])]).GetAwaiter().GetResult();
                Connected = connected;
            }

            public bool Connected { get; }

            public async Task ConnectAsync()
            {
                if (!Connected) return;
                var connect = Socket.ConnectAsync();
                var handshake = Server.HandshakeAsync();
                await Task.WhenAll(connect, handshake).WaitAsync(Wait);
            }

            /// <summary>A known PN / LID pair: sessions of the PN live under the LID address (no usync needed).</summary>
            public async Task Map(string pn, string lid)
            {
                var pnUser = pn.Split('@')[0];
                var lidUser = lid.Split('@')[0];
                await Keys.SetOneAsync(SignalKeyTypes.LidMapping, pnUser, lidUser);
                await Keys.SetOneAsync(SignalKeyTypes.LidMapping, lidUser + "_reverse", pnUser);
            }

            public async Task<string> Session(string jid)
            {
                await Socket.Inject(jid, Party.Create());
                return jid;
            }

            public Task Cache(string user, string server, params uint[] devices)
                => Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>(user,
                    devices.Select(d => new FullJid { User = user, Device = d, Server = server }).ToArray())]);

            public BinaryNode NextMessage()
            {
                var node = Server.WaitFor(n => n.tag == "message", "a message stanza");
                return node;
            }

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        private static async Task<Rig> ConnectedRig(GroupMetadataModel? group = null)
        {
            var rig = new Rig(group);
            await rig.ConnectAsync();
            return rig;
        }

        private static GroupMetadataModel LidGroup(string? addressingMode = "lid", ulong? ephemeral = null) => new()
        {
            ID = Group,
            AddressingMode = addressingMode,
            EphemeralDuration = ephemeral,
            Participants = [new GroupParticipantModel { ID = PeerLid }],
        };

        private static BinaryNode[] Children(BinaryNode node) => node.content as BinaryNode[] ?? [];
        private static BinaryNode? Child(BinaryNode node, string tag) => Children(node).FirstOrDefault(c => c.tag == tag);
        private static BinaryNode[] Participants(BinaryNode stanza) => Children(Child(stanza, "participants")!);
        private static BinaryNode EncOf(BinaryNode to) => Children(to).Single(c => c.tag == "enc");

        private static Message Reaction() => new() { ReactionMessage = new Message.Types.ReactionMessage { Text = "x", Key = new MessageKey { Id = "A", RemoteJid = Group } } };
        private static Message Text() => new() { Conversation = "hi" };
        private static Message Image() => new() { ImageMessage = new Message.Types.ImageMessage { Mimetype = "image/jpeg" } };

        private static Message NativeFlowResponse(string name) => new()
        {
            InteractiveResponseMessage = new Message.Types.InteractiveResponseMessage
            {
                NativeFlowResponseMessage = new Message.Types.InteractiveResponseMessage.Types.NativeFlowResponseMessage { Name = name },
            },
        };

        private static Message ViewOnce(Message inner) => new() { ViewOnceMessage = new Message.Types.FutureProofMessage { Message = inner } };

        // ================================================================== 1. biz node

        private static Message Buttons(params string[] nativeFlowNames)
        {
            var message = new Message.Types.InteractiveMessage { NativeFlowMessage = new Message.Types.InteractiveMessage.Types.NativeFlowMessage() };
            foreach (var name in nativeFlowNames)
            {
                message.NativeFlowMessage.Buttons.Add(new Message.Types.InteractiveMessage.Types.NativeFlowMessage.Types.NativeFlowButton { Name = name });
            }
            return new Message { InteractiveMessage = message };
        }

        private static string Describe(BinaryNode? biz)
        {
            if (biz == null) return "none";
            var child = Children(biz).Single();
            var inner = Children(child).FirstOrDefault();
            return $"{biz.tag}>{child.tag}[{string.Join(",", child.attrs.Select(a => a.Key + "=" + a.Value))}]" + (inner == null ? "" : $">{inner.tag}[{string.Join(",", inner.attrs.Select(a => a.Key + "=" + a.Value))}]");
        }

        [Test]
        public void Biz_ListMessage_NamesTheListType()
        {
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(new Message { ListMessage = new Message.Types.ListMessage { ListType = Message.Types.ListMessage.Types.ListType.SingleSelect } })),
                Is.EqualTo("biz>list[type=single_select,v=2]"));
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(new Message { ListMessage = new Message.Types.ListMessage { ListType = Message.Types.ListMessage.Types.ListType.ProductList } })),
                Is.EqualTo("biz>list[type=product_list,v=2]"));
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(new Message { ListMessage = new Message.Types.ListMessage() })), Is.EqualTo("biz>list[type=single_select,v=2]"));
        }

        [TestCase("review_and_pay", "order_details")]
        [TestCase("booking_status", "booking_confirmation")]
        [TestCase("quick_reply", "quick_reply")]
        [TestCase("single_select", "mixed")]
        [TestCase("constructor", "mixed")]
        [TestCase(null, "mixed")]
        public void Biz_NativeFlow_UsesTheFlowOfTheFirstButton(string? button, string flow)
        {
            var message = button == null ? Buttons() : Buttons(button, "cta_url");
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(message)),
                Is.EqualTo($"biz>interactive[type=native_flow,v=1]>native_flow[name={flow}]"));
        }

        [Test]
        public void Biz_ShopStorefront_HasNoNode_AndLegacyButtonsUseTheirNativeFlowOrPlainButtons()
        {
            Assert.That(InteractiveMessageUtil.GetBizNodeForMessage(new Message { InteractiveMessage = new Message.Types.InteractiveMessage { ShopStorefrontMessage = new Message.Types.InteractiveMessage.Types.ShopMessage() } }), Is.Null);

            var legacyFlow = new Message { ButtonsMessage = new Message.Types.ButtonsMessage() };
            legacyFlow.ButtonsMessage.Buttons.Add(new Message.Types.ButtonsMessage.Types.Button { NativeFlowInfo = new Message.Types.ButtonsMessage.Types.Button.Types.NativeFlowInfo { Name = "cta_call" } });
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(legacyFlow)), Is.EqualTo("biz>interactive[type=native_flow,v=1]>native_flow[name=cta_call]"));

            var plain = new Message { ButtonsMessage = new Message.Types.ButtonsMessage() };
            plain.ButtonsMessage.Buttons.Add(new Message.Types.ButtonsMessage.Types.Button { ButtonId = "1" });
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(plain)), Is.EqualTo("biz>buttons[]"));
        }

        [Test]
        public void Biz_LooksThroughWrappers_AndIgnoresOtherMessages()
        {
            var buttons = new Message { ButtonsMessage = new Message.Types.ButtonsMessage() };
            const string expected = "biz>buttons[]";
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(ViewOnce(buttons))), Is.EqualTo(expected));
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(new Message { DocumentWithCaptionMessage = new Message.Types.FutureProofMessage { Message = buttons } })), Is.EqualTo(expected));
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(new Message { EphemeralMessage = new Message.Types.FutureProofMessage { Message = ViewOnce(buttons) } })), Is.EqualTo(expected));
            Assert.That(Describe(InteractiveMessageUtil.GetBizNodeForMessage(new Message { DeviceSentMessage = new Message.Types.DeviceSentMessage { Message = buttons } })), Is.EqualTo(expected));

            Assert.That(InteractiveMessageUtil.GetBizNodeForMessage(Text()), Is.Null);
            Assert.That(InteractiveMessageUtil.GetBizNodeForMessage(null), Is.Null);
            Assert.That(InteractiveMessageUtil.GetBizNodeForMessage(NativeFlowResponse("x")), Is.Null);
            Assert.That(InteractiveMessageUtil.GetBizNodeForMessage(new Message { TemplateMessage = new Message.Types.TemplateMessage() }), Is.Null);
        }

        // ================================================================== 2. decrypt-fail=hide

        [Test]
        public void DecryptFail_HidesReactionsEditsVotesAndTheListedProtocolTypes()
        {
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(Reaction()), Is.True);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { EncReactionMessage = new Message.Types.EncReactionMessage() }), Is.True);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { PollUpdateMessage = new Message.Types.PollUpdateMessage { Vote = new Message.Types.PollEncValue() } }), Is.True);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { KeepInChatMessage = new Message.Types.KeepInChatMessage() }), Is.True);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { PinInChatMessage = new Message.Types.PinInChatMessage() }), Is.True);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { EncEventResponseMessage = new Message.Types.EncEventResponseMessage() }), Is.True);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { MessageHistoryNotice = new Message.Types.MessageHistoryNotice() }), Is.True);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { StatusNotificationMessage = new Message.Types.StatusNotificationMessage() }), Is.True);

            foreach (var type in new[]
                     {
                         Message.Types.ProtocolMessage.Types.Type.EphemeralSyncResponse,
                         Message.Types.ProtocolMessage.Types.Type.RequestWelcomeMessage,
                         Message.Types.ProtocolMessage.Types.Type.GroupMemberLabelChange,
                     })
            {
                Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { ProtocolMessage = new Message.Types.ProtocolMessage { Type = type } }), Is.True, type.ToString());
            }

            foreach (var type in new[] { Message.Types.SecretEncryptedMessage.Types.SecretEncType.EventEdit, Message.Types.SecretEncryptedMessage.Types.SecretEncType.MessageEdit })
            {
                Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { SecretEncryptedMessage = new Message.Types.SecretEncryptedMessage { SecretEncType = type } }), Is.True, type.ToString());
            }

            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message
            {
                ProtocolMessage = new Message.Types.ProtocolMessage { EditedMessage = Text() },
            }), Is.True);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message
            {
                BotInvokeMessage = new Message.Types.FutureProofMessage { Message = new Message { ProtocolMessage = new Message.Types.ProtocolMessage { Type = Message.Types.ProtocolMessage.Types.Type.RequestWelcomeMessage } } },
            }), Is.True);
        }

        [Test]
        public void DecryptFail_SeesThroughWrappers_AndLeavesOrdinaryMessagesVisible()
        {
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { EphemeralMessage = new Message.Types.FutureProofMessage { Message = Reaction() } }), Is.True);

            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(Text()), Is.False);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(Image()), Is.False);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(null), Is.False);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { ProtocolMessage = new Message.Types.ProtocolMessage { Type = Message.Types.ProtocolMessage.Types.Type.Revoke } }), Is.False);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { PollUpdateMessage = new Message.Types.PollUpdateMessage() }), Is.False);
            Assert.That(MessageStanzaUtil.ShouldHideDecryptFail(new Message { SecretEncryptedMessage = new Message.Types.SecretEncryptedMessage() }), Is.False);
        }

        // ================================================================== 3. native_flow_name, enc attributes

        [Test]
        public void EncAttrs_CarryMediaTypeNativeFlowNameAndDecryptFail()
        {
            var response = MessageStanzaUtil.BuildEncAttrs(NativeFlowResponse("review_and_pay"), "native_flow_response");
            Assert.That(response, Is.EqualTo(new Dictionary<string, string> { ["mediatype"] = "native_flow_response", ["native_flow_name"] = "review_and_pay" }));

            var wrapped = MessageStanzaUtil.BuildEncAttrs(new Message { EphemeralMessage = new Message.Types.FutureProofMessage { Message = NativeFlowResponse("cta_url") } }, null);
            Assert.That(wrapped, Is.EqualTo(new Dictionary<string, string> { ["native_flow_name"] = "cta_url" }));

            Assert.That(MessageStanzaUtil.BuildEncAttrs(Reaction(), null), Is.EqualTo(new Dictionary<string, string> { ["decrypt-fail"] = "hide" }));
            Assert.That(MessageStanzaUtil.BuildEncAttrs(Text(), null), Is.Empty);
            Assert.That(MessageStanzaUtil.BuildEncAttrs(new Message { InteractiveResponseMessage = new Message.Types.InteractiveResponseMessage() }, "native_flow_response"),
                Is.EqualTo(new Dictionary<string, string> { ["mediatype"] = "native_flow_response" }), "no flow name, no attribute");
        }

        // ================================================================== 4. view once meta

        [Test]
        public void ViewOnce_IsMetaTaggedForMediaOnly_AlsoThroughAnEphemeralWrapper()
        {
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(ViewOnce(Image())), Is.True);
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(ViewOnce(new Message { VideoMessage = new Message.Types.VideoMessage() })), Is.True);
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(ViewOnce(new Message { PtvMessage = new Message.Types.VideoMessage() })), Is.True);
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(ViewOnce(new Message { AudioMessage = new Message.Types.AudioMessage() })), Is.True);
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(new Message { ViewOnceMessageV2 = new Message.Types.FutureProofMessage { Message = Image() } }), Is.True);
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(new Message { ViewOnceMessageV2Extension = new Message.Types.FutureProofMessage { Message = Image() } }), Is.True);
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(new Message { EphemeralMessage = new Message.Types.FutureProofMessage { Message = ViewOnce(Image()) } }), Is.True);

            Assert.That(MessageStanzaUtil.IsViewOnceMedia(Image()), Is.False);
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(ViewOnce(Text())), Is.False, "a view once wrapper around other content is not tagged");
            Assert.That(MessageStanzaUtil.IsViewOnceMedia(null), Is.False);

            var meta = MessageStanzaUtil.ViewOnceMetaNode();
            Assert.That(meta.tag, Is.EqualTo("meta"));
            Assert.That(meta.attrs, Is.EqualTo(new Dictionary<string, string> { ["view_once"] = "true" }));
        }

        [Test]
        public async Task ViewOnce_Stanza_HasAMetaNode_AlsoOnARetryResend()
        {
            using var rig = await ConnectedRig();
            var device = await rig.Session("150641817182376:2@lid");

            await rig.Socket.RelayMessage(PeerLid, ViewOnce(Image()), new MessageRelayOptions { MessageID = "VO1", Participant = new MessageParticipant { Jid = device, Count = 1 } });
            var viewOnce = rig.NextMessage();
            Assert.That(Children(viewOnce).Where(c => c.tag == "meta").Select(c => c.attrs.GetValueOrDefault("view_once")), Is.EqualTo(new[] { "true" }));

            await rig.Socket.RelayMessage(PeerLid, ViewOnce(Text()), new MessageRelayOptions { MessageID = "VO2", Participant = new MessageParticipant { Jid = device, Count = 1 } });
            var plain = rig.Server.WaitFor(n => n.tag == "message" && n.attrs["id"] == "VO2", "the second stanza");
            Assert.That(Child(plain, "meta"), Is.Null);
        }

        // ================================================================== 5. retry resend

        [Test]
        public async Task Retry_OfAWrappedImage_CarriesTheMediaTypeOfTheInnerMessage()
        {
            // upstream #3085 era fix: mediatype is picked after unwrapping view once, ephemeral and caption wrappers
            using var rig = await ConnectedRig();
            var device = await rig.Session("150641817182376:2@lid");
            var wrapped = new Message { EphemeralMessage = new Message.Types.FutureProofMessage { Message = ViewOnce(Image()) } };

            await rig.Socket.RelayMessage(PeerLid, wrapped, new MessageRelayOptions { MessageID = "W1", Participant = new MessageParticipant { Jid = device, Count = 1 } });
            var stanza = rig.NextMessage();
            Assert.That(Children(stanza).Where(c => c.tag == "enc").Select(c => c.attrs.GetValueOrDefault("mediatype")), Is.EqualTo(new[] { "image" }));

            await rig.Socket.RelayMessage(PeerLid, ViewOnce(Text()), new MessageRelayOptions { MessageID = "W2", Participant = new MessageParticipant { Jid = device, Count = 1 } });
            var text = rig.Server.WaitFor(n => n.tag == "message" && n.attrs["id"] == "W2", "the text resend");
            Assert.That(Child(text, "enc")!.attrs.ContainsKey("mediatype"), Is.False);
        }

        [Test]
        public async Task Retry_OneToOne_CarriesCountMediaTypeAndDecryptFailOnTheEnc()
        {
            using var rig = await ConnectedRig();
            var device = await rig.Session("150641817182376:2@lid");

            await rig.Socket.RelayMessage(PeerLid, Image(), new MessageRelayOptions { MessageID = "R1", Participant = new MessageParticipant { Jid = device, Count = 3 } });
            var image = rig.NextMessage();
            Assert.That(image.attrs["to"], Is.EqualTo(device));
            Assert.That(image.attrs["device_fanout"], Is.EqualTo("false"));
            Assert.That(image.attrs.ContainsKey("recipient"), Is.False);
            Assert.That(Child(image, "participants"), Is.Null, "a resend is one enc, not a fan-out");
            var enc = Child(image, "enc")!;
            Assert.That(enc.attrs["v"], Is.EqualTo("2"));
            Assert.That(enc.attrs["type"], Is.EqualTo("pkmsg"));
            Assert.That(enc.attrs["count"], Is.EqualTo("3"));
            Assert.That(enc.attrs["mediatype"], Is.EqualTo("image"));
            Assert.That(enc.attrs.ContainsKey("decrypt-fail"), Is.False);
            Assert.That(Child(image, "device-identity"), Is.Not.Null, "a resend always carries the device identity");

            await rig.Socket.RelayMessage(PeerLid, Reaction(), new MessageRelayOptions { MessageID = "R2", Participant = new MessageParticipant { Jid = device, Count = 4 } });
            var reaction = rig.Server.WaitFor(n => n.tag == "message" && n.attrs["id"] == "R2", "the reaction resend");
            var reactionEnc = Child(reaction, "enc")!;
            Assert.That(reactionEnc.attrs["decrypt-fail"], Is.EqualTo("hide"));
            Assert.That(reactionEnc.attrs["count"], Is.EqualTo("4"));
            Assert.That(reactionEnc.attrs.ContainsKey("mediatype"), Is.False);
        }

        [Test]
        public async Task Retry_ForAGroup_IsAPairwiseEncAddressedToTheParticipant()
        {
            using var rig = await ConnectedRig(LidGroup());
            var device = await rig.Session("150641817182376:2@lid");

            await rig.Socket.RelayMessage(Group, Image(), new MessageRelayOptions { MessageID = "G1", Participant = new MessageParticipant { Jid = device, Count = 2 } });
            var stanza = rig.NextMessage();

            Assert.That(stanza.attrs["to"], Is.EqualTo(Group));
            Assert.That(stanza.attrs["participant"], Is.EqualTo(device));
            Assert.That(stanza.attrs.ContainsKey("device_fanout"), Is.False);
            Assert.That(stanza.attrs.ContainsKey("addressing_mode"), Is.False, "a resend is not a first send");
            var enc = Child(stanza, "enc")!;
            Assert.That(enc.attrs["type"], Is.EqualTo("pkmsg"));
            Assert.That(enc.attrs["count"], Is.EqualTo("2"));
            Assert.That(enc.attrs["mediatype"], Is.EqualTo("image"));
            Assert.That(Child(stanza, "participants"), Is.Null);
        }

        // ================================================================== 6. own devices

        [TestCase(MePn, null, MePn, true)]
        [TestCase("27000000001:7@s.whatsapp.net", MeLid, MePn, true)]
        [TestCase("9000000001:7@lid", MeLid, MePn, true)]
        [TestCase("9000000001:7@hosted.lid", MeLid, MePn, true)]
        [TestCase(PeerPn, MeLid, MePn, false)]
        [TestCase(PeerLid, MeLid, MePn, false)]
        // a PN that shares its digits with our LID is not ours, and neither is a LID with the digits of our PN
        [TestCase("9000000001:7@s.whatsapp.net", MeLid, MePn, false)]
        [TestCase("27000000001:7@lid", MeLid, MePn, false)]
        // without a LID of our own no LID device is ours
        [TestCase("9000000001:7@lid", null, MePn, false)]
        public void IsOwnDevice_ComparesPnDevicesWithOurPnAndLidDevicesWithOurLid(string device, string? meLid, string meId, bool expected)
            => Assert.That(MessagesSendSocket.IsOwnDevice(device, meId, meLid), Is.EqualTo(expected));

        [Test]
        public async Task Retry_ToOwnLidDevice_NamesTheChatAsRecipient()
        {
            using var rig = await ConnectedRig();
            var ownLidDevice = await rig.Session("9000000001:5@lid");

            await rig.Socket.RelayMessage(PeerLid, Text(), new MessageRelayOptions { MessageID = "O1", Participant = new MessageParticipant { Jid = ownLidDevice, Count = 1 } });
            var stanza = rig.NextMessage();
            Assert.That(stanza.attrs["to"], Is.EqualTo(ownLidDevice));
            Assert.That(stanza.attrs["recipient"], Is.EqualTo(PeerLid));
            Assert.That(stanza.attrs.ContainsKey("participant"), Is.False);
        }


        // ================================================================== 7. sender key memory

        [Test]
        public async Task GroupSend_WritesSenderKeyMemoryAfterTheSend_ForTheDevicesThatGotTheKey()
        {
            using var rig = await ConnectedRig(LidGroup());
            await rig.Cache("150641817182376", "lid", 0);
            var device0 = await rig.Session("150641817182376@lid");

            await rig.Socket.RelayMessage(Group, Text(), new MessageRelayOptions { MessageID = "S1" });
            var stanza = rig.NextMessage();

            Assert.That(Participants(stanza).Select(p => p.attrs["jid"]), Is.EqualTo(new[] { device0 }));
            var memory = await rig.Keys.GetOneAsync(SignalKeyTypes.SenderKeyMemory, Group);
            Assert.That(memory, Is.Not.Null);
            Assert.That(memory!.Keys, Is.EquivalentTo(new[] { device0 }));
        }

        [Test]
        public async Task GroupSend_ASecondSendDoesNotDistributeTheKeyAgain_AndAResetDoes()
        {
            using var rig = await ConnectedRig(LidGroup());
            await rig.Cache("150641817182376", "lid", 0);
            await rig.Session("150641817182376@lid");

            await rig.Socket.RelayMessage(Group, Text(), new MessageRelayOptions { MessageID = "S2" });
            Assert.That(Child(rig.NextMessage(), "participants"), Is.Not.Null);

            await rig.Socket.RelayMessage(Group, Text(), new MessageRelayOptions { MessageID = "S3" });
            var second = rig.Server.WaitFor(n => n.tag == "message" && n.attrs["id"] == "S3", "the second send");
            Assert.That(Child(second, "participants"), Is.Null, "the device already holds the key");
            Assert.That(Child(second, "enc")!.attrs["type"], Is.EqualTo("skmsg"));

            await rig.Socket.ResetGroupSenderKeyMemory(Group);
            Assert.That(await rig.Keys.GetOneAsync(SignalKeyTypes.SenderKeyMemory, Group), Is.Null);

            await rig.Socket.RelayMessage(Group, Text(), new MessageRelayOptions { MessageID = "S4" });
            var third = rig.Server.WaitFor(n => n.tag == "message" && n.attrs["id"] == "S4", "the third send");
            Assert.That(Child(third, "participants"), Is.Not.Null, "after a reset the key goes out again");
        }

        [Test]
        public async Task GroupSend_AFailedSend_LeavesNoSenderKeyMemory()
        {
            using var rig = new Rig(LidGroup(), connected: false); // never connected: the send fails
            await rig.Cache("150641817182376", "lid", 0);
            await rig.Session("150641817182376@lid");

            Assert.ThrowsAsync<Boom>(() => rig.Socket.RelayMessage(Group, Text(), new MessageRelayOptions { MessageID = "F1" }));
            Assert.That(await rig.Keys.GetOneAsync(SignalKeyTypes.SenderKeyMemory, Group), Is.Null);
            await Task.CompletedTask;
        }

        // ================================================================== 8. partial encryption failure

        [Test]
        public async Task CreateParticipantNodes_ReturnsTheNodesThatWorked_AndReportsTheFailures()
        {
            using var rig = new Rig(connected: false);
            var good = await rig.Session("27123456789:1@s.whatsapp.net");
            const string bad = "27123456790:1@s.whatsapp.net"; // no session

            var result = await rig.Socket.CreateParticipantNodesAsync([good, bad], Text(), new Dictionary<string, string> { ["mediatype"] = "image" });

            Assert.That(result.Nodes.Select(n => n.attrs["jid"]), Is.EqualTo(new[] { good }));
            Assert.That(result.Failures.Select(f => f.Jid), Is.EqualTo(new[] { bad }));
            Assert.That(EncOf(result.Nodes[0]).attrs["mediatype"], Is.EqualTo("image"));
            Assert.That(result.ShouldIncludeDeviceIdentity, Is.True);
        }

        [Test]
        public async Task CreateParticipantNodes_FailsWith500WhenEveryRecipientFails_AndIsEmptyForNoRecipients()
        {
            using var rig = new Rig(connected: false);

            var error = Assert.ThrowsAsync<Boom>(() => rig.Socket.CreateParticipantNodesAsync(["27123456790:1@s.whatsapp.net", "27123456791:1@s.whatsapp.net"], Text(), null));
            Assert.That(error!.Data.StatusCode, Is.EqualTo(500));
            Assert.That(error.Message, Is.EqualTo("All encryptions failed"));

            var none = await rig.Socket.CreateParticipantNodesAsync([], Text(), null);
            Assert.That(none.Nodes, Is.Empty);
            Assert.That(none.Failures, Is.Empty);
        }

        // ================================================================== 9. group addressing mode

        [Test]
        public async Task GroupSend_LidGroup_UsesTheLidAsSenderIdentity_AndStatesTheAddressingMode()
        {
            using var rig = await ConnectedRig(LidGroup("lid", ephemeral: 604800));
            await rig.Cache("150641817182376", "lid", 0);
            await rig.Session("150641817182376@lid");

            await rig.Socket.RelayMessage(Group, Text(), new MessageRelayOptions { MessageID = "A1" });
            var stanza = rig.NextMessage();

            Assert.That(stanza.attrs["addressing_mode"], Is.EqualTo("lid"));
            Assert.That(stanza.attrs["expiration"], Is.EqualTo("604800"));
            Assert.That(await rig.Socket.Signal.HasSenderKeyAsync(Group, MeLid), Is.True);
            Assert.That(await rig.Socket.Signal.HasSenderKeyAsync(Group, MePn), Is.False);
        }

        [Test]
        public async Task GroupSend_PnGroup_UsesThePnAsSenderIdentity()
        {
            var group = LidGroup("pn");
            group.Participants = [];
            using var rig = await ConnectedRig(group);
            await rig.Socket.UserDevices.SetManyAsync([new KeyValuePair<string, FullJid[]>("27000000001", [])]);

            await rig.Socket.RelayMessage(Group, Text(), new MessageRelayOptions { MessageID = "A2" });
            var stanza = rig.NextMessage();

            Assert.That(stanza.attrs["addressing_mode"], Is.EqualTo("pn"));
            Assert.That(stanza.attrs.ContainsKey("expiration"), Is.False);
            Assert.That(await rig.Socket.Signal.HasSenderKeyAsync(Group, MePn), Is.True);
            Assert.That(await rig.Socket.Signal.HasSenderKeyAsync(Group, MeLid), Is.False);
        }

        [Test]
        public async Task GroupSend_AGroupWithoutAnAddressingMode_DefaultsToLid_AndTheCallersAttributesAreKept()
        {
            using var rig = await ConnectedRig(LidGroup(null));
            await rig.Cache("150641817182376", "lid", 0);
            await rig.Session("150641817182376@lid");
            var attributes = new Dictionary<string, string> { ["edit"] = "1" };

            await rig.Socket.RelayMessage(Group, Text(), new MessageRelayOptions { MessageID = "A3", AdditionalAttributes = attributes });
            var stanza = rig.NextMessage();

            Assert.That(stanza.attrs["addressing_mode"], Is.EqualTo("lid"));
            Assert.That(stanza.attrs["edit"], Is.EqualTo("1"));
            Assert.That(attributes, Is.EqualTo(new Dictionary<string, string> { ["edit"] = "1" }), "the caller's dictionary is not changed");
        }

        [Test]
        public async Task GroupSend_EncsAndParticipantEncsCarryTheMessageAttributes()
        {
            using var rig = await ConnectedRig(LidGroup());
            await rig.Cache("150641817182376", "lid", 0);
            await rig.Session("150641817182376@lid");

            await rig.Socket.RelayMessage(Group, NativeFlowResponse("review_and_pay"), new MessageRelayOptions { MessageID = "N1" });
            var stanza = rig.NextMessage();

            var skmsg = Children(stanza).Single(c => c.tag == "enc");
            Assert.That(skmsg.attrs["type"], Is.EqualTo("skmsg"));
            Assert.That(skmsg.attrs["mediatype"], Is.EqualTo("native_flow_response"));
            Assert.That(skmsg.attrs["native_flow_name"], Is.EqualTo("review_and_pay"));
            var distribution = EncOf(Participants(stanza).Single());
            Assert.That(distribution.attrs["native_flow_name"], Is.EqualTo("review_and_pay"));

            await rig.Socket.RelayMessage(Group, Reaction(), new MessageRelayOptions { MessageID = "N2" });
            var reaction = rig.Server.WaitFor(n => n.tag == "message" && n.attrs["id"] == "N2", "the reaction");
            Assert.That(Children(reaction).Single(c => c.tag == "enc").attrs["decrypt-fail"], Is.EqualTo("hide"));
        }

        // ================================================================== 12. status

        [Test]
        public async Task StatusSend_DoesNotAskForGroupMetadata_AndDistributesTheKeyToTheStatusAudience()
        {
            using var rig = await ConnectedRig(); // CachedGroupMetadata throws for any jid: a status has no group
            await rig.Cache("150641817182376", "lid", 0);
            var device = await rig.Session("150641817182376@lid");

            await rig.Socket.RelayMessage("status@broadcast", Text(), new MessageRelayOptions { MessageID = "ST1", StatusJidList = [PeerLid] });
            var stanza = rig.NextMessage();

            Assert.That(stanza.attrs["to"], Is.EqualTo("status@broadcast"));
            Assert.That(stanza.attrs.ContainsKey("addressing_mode"), Is.False);
            Assert.That(Participants(stanza).Select(p => p.attrs["jid"]), Is.EqualTo(new[] { device }));
            Assert.That(Children(stanza).Single(c => c.tag == "enc").attrs["type"], Is.EqualTo("skmsg"));

            // the sender key memory of a status is not read: every publication distributes the key again
            await rig.Socket.RelayMessage("status@broadcast", Text(), new MessageRelayOptions { MessageID = "ST2", StatusJidList = [PeerLid] });
            var second = rig.Server.WaitFor(n => n.tag == "message" && n.attrs["id"] == "ST2", "the second status");
            Assert.That(Participants(second).Select(p => p.attrs["jid"]), Is.EqualTo(new[] { device }));
        }

        // ================================================================== 11. receipt class

        [Test]
        public void Receipt_StatusClass_IsSetOnRequest_AndAbsentByDefault()
        {
            var plain = MessagesSendSocket.BuildReceiptNode(PeerPn, null, ["A"], "", 1_800_000_000);
            Assert.That(plain.attrs.ContainsKey("class"), Is.False);

            var status = MessagesSendSocket.BuildReceiptNode("status@broadcast", PeerPn, ["A", "B"], "", 1_800_000_000, "status");
            Assert.That(status.attrs["class"], Is.EqualTo("status"));
            Assert.That(status.attrs["id"], Is.EqualTo("A"));
            Assert.That(status.attrs["to"], Is.EqualTo("status@broadcast"));
            Assert.That(status.attrs["participant"], Is.EqualTo(PeerPn));

            var read = MessagesSendSocket.BuildReceiptNode("status@broadcast", PeerPn, ["A"], "read", 1_800_000_000, "status");
            Assert.That(read.attrs["class"], Is.EqualTo("status"));
            Assert.That(read.attrs["t"], Is.EqualTo("1800000000"));
            Assert.That(read.attrs["type"], Is.EqualTo("read"));
        }

        // ================================================================== 10. tctoken atomicity

        [Test]
        public async Task TcTokenCommit_ConcurrentCommitsKeepEveryAddedJid_AndTheEntryUpdateSeesTheStoredEntry()
        {
            var keys = new InMemorySignalKeyStore();
            await keys.SetOneAsync(SignalKeyTypes.TcToken, "existing@lid", new TcTokenEntry { Token = [9], Timestamp = "5" });
            await TcTokenUtils.CommitTcTokenWithIndexAsync(keys, ["existing@lid"]);

            var jids = Enumerable.Range(0, 40).Select(i => $"1{i:D4}@lid").ToArray();
            await Task.WhenAll(jids.Select(jid => Task.Run(() => TcTokenUtils.CommitTcTokenWithIndexAsync(keys, [jid],
                new Dictionary<string, Func<TcTokenEntry?, TcTokenEntry?>> { [jid] = current => new TcTokenEntry { Token = current?.Token ?? [1], SenderTimestamp = 77 } }))));

            var index = await TcTokenUtils.ReadIndexAsync(keys);
            Assert.That(index, Is.EquivalentTo(jids.Append("existing@lid")));
            foreach (var jid in jids)
            {
                Assert.That((await keys.GetOneAsync(SignalKeyTypes.TcToken, jid))!.SenderTimestamp, Is.EqualTo(77), jid);
            }

            // an update gets the stored entry and may delete it
            await TcTokenUtils.CommitTcTokenWithIndexAsync(keys, [], new Dictionary<string, Func<TcTokenEntry?, TcTokenEntry?>>
            {
                ["existing@lid"] = current => { Assert.That(current!.Timestamp, Is.EqualTo("5")); return null; },
            });
            Assert.That(await keys.GetOneAsync(SignalKeyTypes.TcToken, "existing@lid"), Is.Null);
            Assert.That(await TcTokenUtils.ReadIndexAsync(keys), Does.Contain("existing@lid"), "the index keeps listing it until pruned");
        }

        [TestCase("27123456789@s.whatsapp.net", true)]
        [TestCase("27123456789:5@s.whatsapp.net", true)]
        [TestCase("150641817182376@lid", true)]
        [TestCase("150641817182376:3@lid", true)]
        [TestCase("27123456789@c.us", true)]
        [TestCase("0@c.us", false)]
        [TestCase("0@s.whatsapp.net", false)]
        [TestCase("13135551234@s.whatsapp.net", false)]
        [TestCase("1234@bot", false)]
        [TestCase("120363000000000001@g.us", false)]
        [TestCase("no-server", false)]
        [TestCase("@s.whatsapp.net", false)]
        [TestCase(null, false)]
        public void IsRegularUser_DecodesTheJid(string? jid, bool expected)
            => Assert.That(TcTokenUtils.IsRegularUser(jid), Is.EqualTo(expected));

        // ================================================================== 13a. media url validation

        [TestCase("/v/t62.7118-24/abc?x=1", "https://mmg.whatsapp.net/v/t62.7118-24/abc?x=1")]
        [TestCase("/", "https://mmg.whatsapp.net/")]
        public void DirectPath_IsAppendedToTheMediaHost(string directPath, string expected)
            => Assert.That(MediaMessageUtil.GetUrlFromDirectPath(directPath), Is.EqualTo(expected));

        [Test]
        public void DirectPath_UsesTheGivenHost_IncludingAPort()
        {
            Assert.That(MediaMessageUtil.GetUrlFromDirectPath("/v/x", "media-x.cdn.whatsapp.net"), Is.EqualTo("https://media-x.cdn.whatsapp.net/v/x"));
            Assert.That(MediaMessageUtil.GetUrlFromDirectPath("/v/x", "host.test:8443"), Is.EqualTo("https://host.test:8443/v/x"));
        }

        [TestCase("@attacker.example/x")]
        [TestCase(".attacker.example/x")]
        [TestCase("//attacker.example/x")]
        [TestCase("v/t/x")]
        [TestCase("")]
        [TestCase(null)]
        public void DirectPath_ThatCouldChangeTheHost_IsRejectedWith400(string? directPath)
        {
            var error = Assert.Throws<Boom>(() => MediaMessageUtil.GetUrlFromDirectPath(directPath!));
            Assert.That(error!.Data.StatusCode, Is.EqualTo(400));
        }

        [TestCase("mmg.whatsapp.net", true)]
        [TestCase("media-jnb1-1.cdn.whatsapp.net", true)]
        [TestCase("MMG.WhatsApp.NET", true)]
        [TestCase("a.whatsapp.net", false)] // the placeholder host of stickers and voice notes
        [TestCase("A.WHATSAPP.NET", false)]
        [TestCase("whatsapp.net", false)]
        [TestCase("evilwhatsapp.net", false)]
        [TestCase("mmg.whatsapp.net.evil.example", false)]
        [TestCase("example.com", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void IsWhatsAppMediaHost_AcceptsOnlyWhatsAppsDomain(string? host, bool expected)
            => Assert.That(MediaMessageUtil.IsWhatsAppMediaHost(host), Is.EqualTo(expected));

        [TestCase("https://other.whatsapp.net/v/y", "mmg.whatsapp.net", true)]
        [TestCase("https://mmg.whatsapp.net/v/y", "mmg.whatsapp.net", true)]
        [TestCase("https://host.test/v/y", "host.test", true)]
        [TestCase("https://HOST.test/v/y", "host.test", true)]
        [TestCase("https://host.test:8443/v/y", "host.test:8443", true)]
        [TestCase("https://host.test:8443/v/y", "host.test", false)]
        [TestCase("https://evil.example/v/y", "mmg.whatsapp.net", false)]
        [TestCase("http://other.whatsapp.net/v/y", "mmg.whatsapp.net", false)]
        [TestCase("https://other.whatsapp.net:444/v/y", "mmg.whatsapp.net", false)]
        [TestCase("https://user:pw@other.whatsapp.net/v/y", "mmg.whatsapp.net", false)]
        [TestCase("https://a.whatsapp.net/v/y", "mmg.whatsapp.net", false)]
        public void RedirectTargets_MustStayOnTheHostOrGoToAWhatsAppMediaHost(string next, string initialAuthority, bool expected)
            => Assert.That(MediaMessageUtil.IsAllowedMediaRedirect(new Uri(next), initialAuthority), Is.EqualTo(expected));

        private sealed class ScriptedHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            public List<HttpRequestMessage> Requests { get; } = new();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                lock (Requests) Requests.Add(request);
                return respond(request, cancellationToken);
            }
        }

        private static HttpResponseMessage Redirect(string location, HttpStatusCode status = HttpStatusCode.Found)
            => new(status) { Headers = { Location = new Uri(location) } };

        [Test]
        public async Task MediaDownload_FollowsRedirectsToWhatsAppHosts_KeepingTheRangeAndOrigin()
        {
            var handler = new ScriptedHandler((r, _) => Task.FromResult(r.RequestUri!.Host == "mmg.whatsapp.net"
                ? Redirect("https://media-2.cdn.whatsapp.net/v/y")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) }));

            using var response = await MediaMessageUtil.SendMediaRequestAsync(new HttpClient(handler), "https://mmg.whatsapp.net/v/x", "bytes=16-32", CancellationToken.None);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(handler.Requests.Select(r => r.RequestUri!.Host), Is.EqualTo(new[] { "mmg.whatsapp.net", "media-2.cdn.whatsapp.net" }));
            Assert.That(handler.Requests.All(r => r.Headers.GetValues("Range").Single() == "bytes=16-32"), Is.True);
            Assert.That(handler.Requests.All(r => r.Headers.GetValues("Origin").Single() == "https://web.whatsapp.com"), Is.True);
        }

        [TestCase("https://evil.example/steal")]
        [TestCase("http://mmg.whatsapp.net/v/x")]
        [TestCase("https://a.whatsapp.net/v/x")]
        [TestCase("https://user:pw@other.whatsapp.net/v/x")]
        public async Task MediaDownload_RefusesRedirectsOffTheAllowedHosts(string location)
        {
            var handler = new ScriptedHandler((_, _) => Task.FromResult(Redirect(location, HttpStatusCode.MovedPermanently)));

            var error = Assert.ThrowsAsync<Boom>(() => MediaMessageUtil.SendMediaRequestAsync(new HttpClient(handler), "https://mmg.whatsapp.net/v/x", null, CancellationToken.None));
            Assert.That(error!.Data.StatusCode, Is.EqualTo(400));
            Assert.That(handler.Requests, Has.Count.EqualTo(1), "the target is never requested");
            await Task.CompletedTask;
        }

        [Test]
        public async Task MediaDownload_FollowsAtMostFiveRedirects_AndA304WithALocationIsNotOne()
        {
            var hops = 0;
            var chain = new ScriptedHandler((_, _) => Task.FromResult(++hops <= 5 ? Redirect($"https://h{hops}.whatsapp.net/v/x") : new HttpResponseMessage(HttpStatusCode.OK)));
            using var ok = await MediaMessageUtil.SendMediaRequestAsync(new HttpClient(chain), "https://mmg.whatsapp.net/v/x", null, CancellationToken.None);
            Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(chain.Requests, Has.Count.EqualTo(6));

            var endless = new ScriptedHandler((r, _) => Task.FromResult(Redirect($"https://h{r.RequestUri!.Host.Length}x{Guid.NewGuid():N}.whatsapp.net/v/x")));
            Assert.ThrowsAsync<Boom>(() => MediaMessageUtil.SendMediaRequestAsync(new HttpClient(endless), "https://mmg.whatsapp.net/v/x", null, CancellationToken.None));
            Assert.That(endless.Requests, Has.Count.EqualTo(MediaMessageUtil.MaxMediaRedirects + 1));

            var notModified = new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified) { Headers = { Location = new Uri("https://evil.example/") } }));
            using var response = await MediaMessageUtil.SendMediaRequestAsync(new HttpClient(notModified), "https://mmg.whatsapp.net/v/x", null, CancellationToken.None);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotModified));
            Assert.That(notModified.Requests, Has.Count.EqualTo(1));
        }

        // ================================================================== 13b. upload idle timeout

        private static MediaConnInfo Conn(params string[] hosts) => new()
        {
            Auth = "auth",
            Ttl = 300,
            FetchDate = DateTime.Now,
            Hosts = hosts.Select(h => new MediaHost { HostName = h }).ToArray(),
        };

        [Test]
        public void UploadIdleTimeout_DefaultIsSixtySeconds()
            => Assert.That(MediaMessageUtil.DefaultUploadIdleTimeoutMs, Is.EqualTo(60_000));

        [Test]
        public async Task Upload_AStalledHost_IsAbandonedAfterTheIdleTimeout_AndTheNextHostIsTried()
        {
            var handler = new ScriptedHandler(async (r, ct) =>
            {
                if (r.RequestUri!.Host == "stalled.example")
                {
                    await Task.Delay(Timeout.Infinite, ct); // the host went silent
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"direct_path\":\"/v/t/x\"}", Encoding.UTF8, "application/json") };
            });

            var started = DateTime.UtcNow;
            var result = await MediaMessageUtil.GetWAUploadToServer(new SocketConfig(), new MemoryStream(new byte[100]),
                new MediaUploadOptions { MediaType = "Image", FileEncSha256B64 = "x", TimeOutMs = 300 },
                _ => Task.FromResult(Conn("stalled.example", "good.example")), new HttpClient(handler));

            Assert.That(result.DirectPath, Is.EqualTo("/v/t/x"));
            Assert.That(handler.Requests.Select(r => r.RequestUri!.Host), Is.EqualTo(new[] { "stalled.example", "good.example" }));
            Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(8)));
        }

        /// <summary>A source that gives one chunk and then blocks until the read is cancelled.</summary>
        private sealed class StallingSource : Stream
        {
            private bool gaveChunk;
            public TaskCompletionSource<bool> ReadCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (!gaveChunk)
                {
                    gaveChunk = true;
                    buffer.Span[0] = 1;
                    return 1;
                }
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                catch (OperationCanceledException) { ReadCancelled.TrySetResult(true); throw; }
                return 0;
            }
        }

        [Test]
        public async Task Upload_AnAbandonedUpload_StopsReadingItsSource_AndFailsAfterAllHosts()
        {
            var source = new StallingSource();
            // a host that accepts the connection and then reads the body: the body source stalls
            var handler = new ScriptedHandler(async (r, ct) =>
            {
                await r.Content!.CopyToAsync(Stream.Null, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });

            var error = Assert.ThrowsAsync<Boom>(() => MediaMessageUtil.GetWAUploadToServer(new SocketConfig(), source,
                new MediaUploadOptions { MediaType = "Image", FileEncSha256B64 = "x", TimeOutMs = 300 },
                _ => Task.FromResult(Conn("h1.example")), new HttpClient(handler)));

            Assert.That(error!.Data.StatusCode, Is.EqualTo(500));
            Assert.That(await Task.WhenAny(source.ReadCancelled.Task, Task.Delay(Wait)), Is.SameAs(source.ReadCancelled.Task), "the read of the source was cancelled");
            await Task.CompletedTask;
        }

        [Test]
        public async Task Upload_AnUploadThatKeepsMoving_IsNotCutByTheIdleTimeout()
        {
            // 40 chunks, 25 ms apart: 1 s in total, far beyond the 300 ms idle timeout, but never idle for that long
            var handler = new ScriptedHandler(async (r, ct) =>
            {
                await r.Content!.CopyToAsync(Stream.Null, ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"direct_path\":\"/p\"}", Encoding.UTF8, "application/json") };
            });

            var result = await MediaMessageUtil.GetWAUploadToServer(new SocketConfig(), new SlowSource(40, 25),
                new MediaUploadOptions { MediaType = "Image", FileEncSha256B64 = "x", TimeOutMs = 300 },
                _ => Task.FromResult(Conn("h1.example")), new HttpClient(handler));

            Assert.That(result.DirectPath, Is.EqualTo("/p"));
        }

        private sealed class SlowSource(int chunks, int delayMs) : Stream
        {
            private int given;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (given >= chunks) return 0;
                await Task.Delay(delayMs, cancellationToken);
                given++;
                buffer.Span[0] = 7;
                return 1;
            }
        }

        // ================================================================== 13c. reupload on 404 / 410

        [Test]
        public void Reupload_IsRequiredFor404And410Only()
        {
            Assert.That(MediaMessageUtil.IsReuploadRequired(new HttpRequestException("x", null, HttpStatusCode.NotFound)), Is.True);
            Assert.That(MediaMessageUtil.IsReuploadRequired(new HttpRequestException("x", null, HttpStatusCode.Gone)), Is.True);
            Assert.That(MediaMessageUtil.IsReuploadRequired(new Boom("x", new BoomData(404))), Is.True);
            Assert.That(MediaMessageUtil.IsReuploadRequired(new Boom("x", new BoomData(410))), Is.True);

            Assert.That(MediaMessageUtil.IsReuploadRequired(new HttpRequestException("x", null, HttpStatusCode.InternalServerError)), Is.False);
            Assert.That(MediaMessageUtil.IsReuploadRequired(new HttpRequestException("x")), Is.False);
            Assert.That(MediaMessageUtil.IsReuploadRequired(new Boom("x", new BoomData(400))), Is.False);
            Assert.That(MediaMessageUtil.IsReuploadRequired(new Boom("x")), Is.False);
            Assert.That(MediaMessageUtil.IsReuploadRequired(new InvalidOperationException()), Is.False);
            Assert.That(MediaMessageUtil.IsReuploadRequired(null), Is.False);
        }

        [TestCase(HttpStatusCode.NotFound)]
        [TestCase(HttpStatusCode.Gone)]
        public async Task Download_AnExpiredMedia_FailsWithTheStatusThatMeansReupload(HttpStatusCode status)
        {
            var keys = MediaMessageUtil.GetMediaKeys(new byte[32], "Image");
            using var client = new HttpClient(new ScriptedHandler((_, _) => Task.FromResult(new HttpResponseMessage(status))));

            var error = Assert.ThrowsAsync<HttpRequestException>(() => MediaMessageUtil.DownloadEncryptedContentAsync("https://mmg.whatsapp.net/v/x", keys, new MediaDownloadOptions(), new MemoryStream(), client: client));
            Assert.That(MediaMessageUtil.IsReuploadRequired(error), Is.True);
            await Task.CompletedTask;
        }

        // ================================================================== 13d. link preview address guard

        private static readonly Func<string, CancellationToken, Task<IPAddress[]>> Dns = (host, _) => Task.FromResult(host switch
        {
            "private.example" => new[] { IPAddress.Parse("10.1.2.3") },
            "mixed.example" => new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("192.168.0.9") },
            "empty.example" => Array.Empty<IPAddress>(),
            "v6.example" => new[] { IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946") },
            _ => new[] { IPAddress.Parse("93.184.216.34") },
        });

        [TestCase("8.8.8.8", true)]
        [TestCase("1.1.1.1", true)]
        [TestCase("93.184.216.34", true)]
        [TestCase("172.32.0.1", true)]
        [TestCase("100.63.255.255", true)]
        [TestCase("2606:4700:4700::1111", true)]
        [TestCase("2001:4860:4860::8888", true)]
        [TestCase("::ffff:8.8.8.8", true)]
        [TestCase("0.0.0.0", false)]
        [TestCase("10.255.255.255", false)]
        [TestCase("100.64.0.1", false)]
        [TestCase("127.0.0.1", false)]
        [TestCase("169.254.169.254", false)]
        [TestCase("172.16.0.1", false)]
        [TestCase("172.31.255.255", false)]
        [TestCase("192.0.0.8", false)]
        [TestCase("192.0.2.1", false)]
        [TestCase("192.168.1.1", false)]
        [TestCase("198.18.0.1", false)]
        [TestCase("198.19.255.255", false)]
        [TestCase("198.51.100.7", false)]
        [TestCase("203.0.113.7", false)]
        [TestCase("224.0.0.1", false)]
        [TestCase("239.255.255.250", false)]
        [TestCase("240.0.0.1", false)]
        [TestCase("255.255.255.255", false)]
        [TestCase("::", false)]
        [TestCase("::1", false)]
        [TestCase("::1.2.3.4", false)]
        [TestCase("::ffff:127.0.0.1", false)]
        [TestCase("::ffff:10.0.0.1", false)]
        [TestCase("::ffff:0:1.2.3.4", false)]
        [TestCase("64:ff9b::808:808", false)]
        [TestCase("64:ff9b:1::1", false)]
        [TestCase("100::1", false)]
        [TestCase("2001:db8::1", false)]
        [TestCase("2002:808:808::1", false)]
        [TestCase("3fff::1", false)]
        [TestCase("fc00::1", false)]
        [TestCase("fd12:3456::1", false)]
        [TestCase("fe80::1", false)]
        [TestCase("febf::1", false)]
        [TestCase("fec0::1", false)]
        [TestCase("ff02::1", false)]
        [TestCase("example.com", false)]
        [TestCase("", false)]
        public void IsPublicAddress_RejectsLoopbackPrivateLinkLocalAndOtherNonPublicRanges(string address, bool expected)
            => Assert.That(LinkPreviewUtil.IsPublicAddress(address), Is.EqualTo(expected));

        [TestCase("https://127.0.0.1/", 403)]
        [TestCase("http://[::1]/x", 403)]
        [TestCase("http://169.254.169.254/latest/meta-data", 403)]
        [TestCase("https://private.example/", 403)]
        [TestCase("https://mixed.example/", 403)] // one non-public address is enough
        [TestCase("https://empty.example/", 403)]
        [TestCase("ftp://example.com/", 400)]
        [TestCase("file:///etc/passwd", 400)]
        [TestCase("not a url", 400)]
        public async Task AssertPublicHttpUrl_RejectsNonPublicTargets(string url, int status)
        {
            var error = Assert.ThrowsAsync<Boom>(() => LinkPreviewUtil.AssertPublicHttpUrlAsync(url, Dns, CancellationToken.None));
            Assert.That(error!.Data.StatusCode, Is.EqualTo(status));
            await Task.CompletedTask;
        }

        [Test]
        public async Task AssertPublicHttpUrl_AcceptsPublicTargets_AndReturnsTheFirstAddress()
        {
            Assert.That(await LinkPreviewUtil.AssertPublicHttpUrlAsync("https://example.com/", Dns, CancellationToken.None), Is.EqualTo(IPAddress.Parse("93.184.216.34")));
            Assert.That(await LinkPreviewUtil.AssertPublicHttpUrlAsync("http://8.8.8.8/", Dns, CancellationToken.None), Is.EqualTo(IPAddress.Parse("8.8.8.8")));
            Assert.That(await LinkPreviewUtil.AssertPublicHttpUrlAsync("https://v6.example/", Dns, CancellationToken.None), Is.EqualTo(IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946")));
            Assert.That(await LinkPreviewUtil.AssertPublicHttpUrlAsync("https://[2606:4700:4700::1111]/", Dns, CancellationToken.None), Is.EqualTo(IPAddress.Parse("2606:4700:4700::1111")));
        }

        private static HttpResponseMessage Page(string html)
            => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(html)) { Headers = { { "Content-Type", "text/html; charset=utf-8" } } } };

        private const string TitledPage = "<html><head><title>Hello</title></head></html>";

        [TestCase("https://private.example/")]
        [TestCase("https://127.0.0.1/")]
        [TestCase("http://169.254.169.254/latest/")]
        public async Task LinkPreview_NeverRequestsANonPublicAddress(string url)
        {
            var handler = new ScriptedHandler((_, _) => Task.FromResult(Page(TitledPage)));
            var info = await LinkPreviewUtil.GetUrlInfoAsync(url, new LinkPreviewOptions { ResolveHost = Dns }, new HttpClient(handler));
            Assert.That(info, Is.Null);
            Assert.That(handler.Requests, Is.Empty);
        }

        [Test]
        public async Task LinkPreview_ARedirectToAnInternalAddress_IsNotFollowed()
        {
            var resolver = new Func<string, CancellationToken, Task<IPAddress[]>>((host, _) => Task.FromResult(host == "www.example.com" ? new[] { IPAddress.Parse("10.0.0.5") } : new[] { IPAddress.Parse("93.184.216.34") }));
            var sameSite = new ScriptedHandler((r, _) => Task.FromResult(r.RequestUri!.Host == "example.com"
                ? Redirect("https://www.example.com/admin", HttpStatusCode.MovedPermanently)
                : Page(TitledPage)));

            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", new LinkPreviewOptions { ResolveHost = resolver }, new HttpClient(sameSite));

            Assert.That(info, Is.Null);
            Assert.That(sameSite.Requests.Select(r => r.RequestUri!.Host), Is.EqualTo(new[] { "example.com" }), "the second hop was refused before any request");
            await Task.CompletedTask;
        }

        [Test]
        public async Task LinkPreview_FollowsFiveRedirects_AndTheSixthIsAnError()
        {
            LinkPreviewOptions Options() => new() { ResolveHost = Dns };

            var five = 0;
            var ok = new ScriptedHandler((r, _) => Task.FromResult(five++ < 5 ? Redirect($"https://www.example.com/{five}") : Page(TitledPage)));
            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", Options(), new HttpClient(ok));
            Assert.That(info!.Title, Is.EqualTo("Hello"));
            Assert.That(ok.Requests, Has.Count.EqualTo(6));

            var endless = new ScriptedHandler((r, _) => Task.FromResult(Redirect($"https://www.example.com/{Guid.NewGuid():N}")));
            Assert.That(await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", Options(), new HttpClient(endless)), Is.Null);
            Assert.That(endless.Requests, Has.Count.EqualTo(6), "the sixth redirect is not followed");
        }

        [Test]
        public async Task LinkPreview_CallerHeaders_GoOnlyToTheRequestedOrigin()
        {
            var png = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
            const string html = "<html><head><title>T</title><meta property=\"og:image\" content=\"https://cdn.other.example/i.png\"></head></html>";
            var handler = new ScriptedHandler((r, _) => Task.FromResult(r.RequestUri!.Host == "example.com"
                ? Page(html)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) { Headers = { { "Content-Type", "image/png" } } } }));
            var options = new LinkPreviewOptions
            {
                ResolveHost = Dns,
                Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret", ["X-Api-Key"] = "k", ["Cache-Control"] = "no-cache" },
            };

            await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/post", options, new HttpClient(handler));

            var page = handler.Requests.Single(r => r.RequestUri!.Host == "example.com");
            Assert.That(page.Headers.GetValues("Authorization").Single(), Is.EqualTo("Bearer secret"));
            Assert.That(page.Headers.GetValues("X-Api-Key").Single(), Is.EqualTo("k"));

            var image = handler.Requests.Single(r => r.RequestUri!.Host == "cdn.other.example");
            Assert.That(image.Headers.Contains("Authorization"), Is.False, "a credential for the page origin is not sent to the image host");
            Assert.That(image.Headers.Contains("X-Api-Key"), Is.False);
            Assert.That(image.Headers.GetValues("Cache-Control").Single(), Is.EqualTo("no-cache"), "harmless headers still go along");
            Assert.That(image.Headers.GetValues("User-Agent"), Is.Not.Empty);
        }

        [Test]
        public void CrossOriginHeaders_AreTheHarmlessOnes()
            => Assert.That(LinkPreviewUtil.CrossOriginHeaders, Is.EquivalentTo(new[] { "accept", "accept-language", "accept-encoding", "user-agent", "cache-control", "pragma" }));

        [Test]
        public async Task LinkPreview_OnlyA2xxBodyIsRead()
        {
            var read = false;
            var handler = new ScriptedHandler((_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StreamContent(new CallbackStream(() => read = true)) };
                return Task.FromResult(response);
            });

            var info = await LinkPreviewUtil.GetUrlInfoAsync("https://example.com/", new LinkPreviewOptions { ResolveHost = Dns }, new HttpClient(handler));

            Assert.That(info, Is.Null);
            Assert.That(read, Is.False, "an error body is dropped without being read (or decoded)");
            await Task.CompletedTask;
        }

        private sealed class CallbackStream(Action onRead) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) { onRead(); return 0; }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { onRead(); return Task.FromResult(0); }
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { onRead(); return ValueTask.FromResult(0); }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
