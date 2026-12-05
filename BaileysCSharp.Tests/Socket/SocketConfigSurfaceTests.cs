using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using Proto;
using System.Reflection;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>M7 part C: the Baileys SocketConfig surface (defaults, overridable delegates, injected caches) and where each option is wired.</summary>
    public class SocketConfigSurfaceTests
    {
        private static readonly BindingFlags NonPublic = BindingFlags.NonPublic | BindingFlags.Instance;

        private static SocketConfig NewConfig(string session) => new()
        {
            SessionName = session,
            Auth = new AuthenticationState { Creds = AuthenticationUtils.InitAuthCreds(), Keys = new InMemorySignalKeyStore() },
            Logger = new DefaultLogger { Level = LogLevel.Fatal },
            TransportFactory = () => new FakeTransport(),
        };

        private sealed class Rig : IDisposable
        {
            public SocketConfig Config { get; }
            public WASocket Socket { get; }

            public Rig(Action<SocketConfig>? configure = null)
            {
                var root = Path.Combine(Path.GetTempPath(), "cfg-" + Guid.NewGuid().ToString("N"));
                Config = NewConfig("cfg");
                Config.CacheRoot = root;
                configure?.Invoke(Config);
                Socket = new WASocket(Config);
            }

            public T Invoke<T>(object target, string method, params object?[] args)
            {
                for (var type = target.GetType(); type != null; type = type.BaseType)
                {
                    var m = type.GetMethods(NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly).FirstOrDefault(x => x.Name == method && x.GetParameters().Length == args.Length);
                    if (m != null) return (T)m.Invoke(target, args)!;
                }
                throw new MissingMethodException(method);
            }

            public void Dispose()
            {
                try { Socket.Dispose(); } catch { /* best effort */ }
                try { Directory.Delete(Config.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        // ---------------------------------------------------------------- defaults equal Baileys DEFAULT_CONNECTION_CONFIG

        [Test]
        public void Defaults_EqualBaileys()
        {
            var c = new SocketConfig();

            Assert.That(c.Version, Is.EqualTo(new uint[] { 2, 3000, 1056491763 }));
            Assert.That(c.WaWebSocketUrl, Is.EqualTo("wss://web.whatsapp.com/ws/chat"));
            Assert.That(c.ConnectTimeoutMs, Is.EqualTo(20_000));
            Assert.That(c.KeepAliveIntervalMs, Is.EqualTo(30_000));
            Assert.That(c.DefaultQueryTimeoutMs, Is.EqualTo(60_000));
            Assert.That(c.EmitOwnEvents, Is.True);
            Assert.That(c.RetryRequestDelayMs, Is.EqualTo(250));
            Assert.That(c.MaxMsgRetryCount, Is.EqualTo(5));
            Assert.That(c.FireInitQueries, Is.True);
            Assert.That(c.MarkOnlineOnConnect, Is.True);
            Assert.That(c.SyncFullHistory, Is.True);
            Assert.That(c.LinkPreviewImageThumbnailWidth, Is.EqualTo(192));
            Assert.That(c.GenerateHighQualityLinkPreview, Is.False);
            Assert.That(c.EnableAutoSessionRecreation, Is.True);
            Assert.That(c.EnableRecentMessageCache, Is.True);
            Assert.That(c.CountryCode, Is.EqualTo("US"));
            Assert.That(c.TransactionOpts.MaxCommitRetries, Is.EqualTo(10));
            Assert.That(c.TransactionOpts.DelayBetweenTries, Is.EqualTo(TimeSpan.FromMilliseconds(3000)));
            Assert.That(c.QrTimeout, Is.EqualTo(0), "unset: Baileys' 60 s / 20 s");
            Assert.That(c.AppStateMacVerification.Patch, Is.False);
            Assert.That(c.AppStateMacVerification.Snapshot, Is.False);
            Assert.That(c.ShouldIgnoreJid("1@s.whatsapp.net"), Is.False);
            var msg = new Message();
            Assert.That(c.PatchMessageBeforeSending(msg, ["a"]), Is.SameAs(msg));
            Assert.That(c.GetMessage(new MessageKey { Id = "x" }, default).Result, Is.Null);
            Assert.That(c.CachedGroupMetadata("g@g.us", default).Result, Is.Null);
            Assert.That(c.StateReader, Is.Null);
            Assert.That(c.Logger, Is.InstanceOf<DefaultLogger>());
        }

        [TestCase(Message.Types.HistorySyncType.Full, false)]
        [TestCase(Message.Types.HistorySyncType.InitialBootstrap, true)]
        [TestCase(Message.Types.HistorySyncType.Recent, true)]
        [TestCase(Message.Types.HistorySyncType.PushName, true)]
        [TestCase(Message.Types.HistorySyncType.OnDemand, true)]
        public void DefaultShouldSyncHistoryMessage_SkipsOnlyFull(Message.Types.HistorySyncType type, bool expected)
        {
            var c = new SocketConfig();
            Assert.That(c.ShouldSyncHistoryMessage(new Message.Types.HistorySyncNotification { SyncType = type }), Is.EqualTo(expected));
        }

        [Test]
        public void Logger_IsTypedAsTheInterface_AndAcceptsAnyImplementation()
        {
            Assert.That(typeof(SocketConfig).GetProperty(nameof(SocketConfig.Logger))!.PropertyType, Is.EqualTo(typeof(BaileysCSharp.Core.Logging.ILogger)));
            Assert.That(typeof(BaseSocket).GetProperty(nameof(BaseSocket.Logger))!.PropertyType, Is.EqualTo(typeof(BaileysCSharp.Core.Logging.ILogger)));

            var custom = new CapturingLogger();
            using var rig = new Rig(c => c.Logger = custom);
            Assert.That(rig.Socket.Logger, Is.SameAs(custom));
        }

        private sealed class CapturingLogger : BaileysCSharp.Core.Logging.ILogger
        {
            public LogLevel Level { get; set; } = LogLevel.Trace;
            public void Debug(object? obj, string message) { }
            public void Debug(string message) { }
            public void Error(Exception ex, string message) { }
            public void Error(object? obj, string message) { }
            public void Error(string message) { }
            public void Info(object? obj, string message) { }
            public void Info(string message) { }
            public void Raw(object obj, string message) { }
            public void Trace(object? obj, string message) { }
            public void Trace(string message) { }
            public void Warn(object? obj, string message) { }
            public void Warn(string message) { }
        }

        // ---------------------------------------------------------------- CacheRoot

        [Test]
        public void CacheRoot_ExplicitAbsolutePath_IsUsedAndCreated()
        {
            var path = Path.Combine(Path.GetTempPath(), "explicit-" + Guid.NewGuid().ToString("N"), "nested");
            try
            {
                var c = new SocketConfig { SessionName = "ignored", CacheRoot = path };
                Assert.That(c.CacheRoot, Is.EqualTo(path));
                Assert.That(Directory.Exists(path), Is.True);
                Assert.That(c.CacheRoot, Does.Not.Contain("ignored"));
            }
            finally
            {
                try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public void CacheRoot_RelativePath_BecomesAbsolute()
        {
            var c = new SocketConfig { CacheRoot = "relative-cache-" + Guid.NewGuid().ToString("N") };
            try
            {
                Assert.That(Path.IsPathRooted(c.CacheRoot), Is.True);
            }
            finally
            {
                try { Directory.Delete(c.CacheRoot, true); } catch { /* best effort */ }
            }
        }

        [Test]
        public void CacheRoot_NotSet_KeepsTheOldDefault()
        {
            var name = "default-" + Guid.NewGuid().ToString("N");
            var c = new SocketConfig { SessionName = name };
            var expected = Path.Combine(Path.GetDirectoryName(typeof(BaseSocket).Assembly.Location)!, name);
            try
            {
                Assert.That(c.CacheRoot, Is.EqualTo(expected));
                Assert.That(Directory.Exists(expected), Is.True);
            }
            finally
            {
                try { Directory.Delete(expected, true); } catch { /* best effort */ }
            }
        }

        // ---------------------------------------------------------------- delegates wired into the socket

        [Test]
        public async Task ShouldIgnoreJid_Override_IsConsultedForIncomingNodes()
        {
            var seen = new List<string>();
            using var rig = new Rig(c => c.ShouldIgnoreJid = jid => { lock (seen) seen.Add(jid); return true; });

            var node = new BinaryNode("message") { attrs = { ["from"] = "27111111111@s.whatsapp.net", ["id"] = "A1" } };
            var task = rig.Invoke<Task<bool>>(rig.Socket, "ProcessNode", "message", node, "id", (Func<BinaryNode, Task>)(_ => Task.CompletedTask));
            try { await task; } catch { /* the ack cannot be sent on an unconnected socket */ }

            Assert.That(seen, Is.EqualTo(new[] { "27111111111@s.whatsapp.net" }));
        }

        [Test]
        public void ShouldSyncHistoryMessage_Override_IsUsedByTheSocket()
        {
            var seen = new List<Message.Types.HistorySyncType>();
            using var rig = new Rig(c => c.ShouldSyncHistoryMessage = n => { seen.Add(n.SyncType); return false; });

            var result = rig.Invoke<bool>(rig.Socket, "ShouldSyncHistoryMessage",
                new Message.Types.HistorySyncNotification { SyncType = Message.Types.HistorySyncType.Recent });

            Assert.That(result, Is.False);
            Assert.That(seen, Is.EqualTo(new[] { Message.Types.HistorySyncType.Recent }));
        }

        [Test]
        public void ShouldSyncHistoryMessage_Default_IsBaileysDefaultInTheSocket()
        {
            using var rig = new Rig();
            Assert.That(rig.Invoke<bool>(rig.Socket, "ShouldSyncHistoryMessage", new Message.Types.HistorySyncNotification { SyncType = Message.Types.HistorySyncType.Full }), Is.False);
            Assert.That(rig.Invoke<bool>(rig.Socket, "ShouldSyncHistoryMessage", new Message.Types.HistorySyncNotification { SyncType = Message.Types.HistorySyncType.Recent }), Is.True);
        }

        [Test]
        public async Task PatchMessageBeforeSending_Override_ChangesWhatIsEncoded()
        {
            string[]? recipients = null;
            using var rig = new Rig(c => c.PatchMessageBeforeSending = (m, jids) =>
            {
                recipients = jids;
                return new Message { Conversation = "patched" };
            });

            // no recipients: nothing is encrypted, but the message is patched and encoded first
            var result = await rig.Socket.CreateParticipantNodesAsync([], new Message { Conversation = "original" }, null);

            Assert.That(recipients, Is.Not.Null.And.Empty);
            Assert.That(result.Nodes, Is.Empty);
        }

        // ---------------------------------------------------------------- injected caches

        [Test]
        public void UserDevicesCache_Injected_IsUsedAndNotDisposedBySocket()
        {
            var cache = new UserDevicesCache();
            var rig = new Rig(c => c.UserDevicesCache = cache);
            Assert.That(rig.Socket.UserDevices, Is.SameAs(cache));

            rig.Dispose();

            // the injected cache belongs to the application: still usable after the socket is gone
            Assert.DoesNotThrowAsync(() => cache.RemoveAsync("27111111111"));
            cache.Dispose();
        }

        [Test]
        public void UserDevicesCache_NotInjected_SocketCreatesItsOwn()
        {
            using var rig = new Rig();
            Assert.That(rig.Socket.UserDevices, Is.Not.Null);
        }

        [Test]
        public void PlaceholderResendCache_Injected_IsUsed()
        {
            var cache = new PlaceholderResendCache();
            using var rig = new Rig(c => c.PlaceholderResendCache = cache);
            Assert.That(rig.Socket.PlaceholderResends, Is.SameAs(cache));
        }

        [Test]
        public void CallOfferCache_Injected_IsUsed()
        {
            var cache = new CallOfferCache();
            using var rig = new Rig(c => c.CallOfferCache = cache);
            var used = (CallOfferCache)typeof(MessagesReceiveSocket).GetProperty("CallOffers", NonPublic)!.GetValue(rig.Socket)!;
            Assert.That(used, Is.SameAs(cache));
        }

        private sealed class DictionaryCounters : IMsgRetryCounterCache
        {
            public readonly Dictionary<string, int> Data = new();
            public bool TryGet(string key, out int value) => Data.TryGetValue(key, out value);
            public void Set(string key, int value) => Data[key] = value;
            public void Remove(string key) => Data.Remove(key);
        }

        [Test]
        public void MsgRetryCounterCache_Injected_HoldsTheRetryCounters()
        {
            var counters = new DictionaryCounters();
            using var rig = new Rig(c => c.MsgRetryCounterCache = counters);
            var manager = (MessageRetryManager)typeof(MessagesSendSocket).GetProperty("RetryManager", NonPublic)!.GetValue(rig.Socket)!;

            Assert.That(manager.IncrementRetryCount("MSG1"), Is.EqualTo(1));
            Assert.That(manager.IncrementRetryCount("MSG1"), Is.EqualTo(2));
            manager.UpdateSendMessageAgainCount("MSG1", "p@s.whatsapp.net");

            Assert.That(counters.Data["MSG1"], Is.EqualTo(2));
            Assert.That(counters.Data["MSG1:p@s.whatsapp.net"], Is.EqualTo(1));

            manager.MarkRetrySuccess("MSG1");
            Assert.That(counters.Data.ContainsKey("MSG1"), Is.False);
        }

        // ---------------------------------------------------------------- numeric / flag options

        [Test]
        public void MaxMsgRetryCount_ReachesTheRetryManager()
        {
            using var rig = new Rig(c => c.MaxMsgRetryCount = 2);
            var manager = (MessageRetryManager)typeof(MessagesSendSocket).GetProperty("RetryManager", NonPublic)!.GetValue(rig.Socket)!;
            Assert.That(manager.MaxMsgRetryCount, Is.EqualTo(2));
            manager.IncrementRetryCount("M");
            Assert.That(manager.HasExceededMaxRetries("M"), Is.False);
            manager.IncrementRetryCount("M");
            Assert.That(manager.HasExceededMaxRetries("M"), Is.True);
        }

        [Test]
        public void TransactionOpts_ReachTheKeyStore()
        {
            var options = new TransactionOptions { MaxCommitRetries = 3, DelayBetweenTries = TimeSpan.FromMilliseconds(7) };
            using var rig = new Rig(c => c.TransactionOpts = options);

            var field = typeof(TransactionalSignalKeyStore).GetField("_options", NonPublic)!;
            Assert.That(field.GetValue(rig.Socket.Keys), Is.SameAs(options));
        }

        [Test]
        public void QrTimeout_UnsetKeepsBaileysTimings_SetAppliesToEveryQr()
        {
            Assert.That(BaseSocket.QrLifetimeMs(0, first: true), Is.EqualTo(60000));
            Assert.That(BaseSocket.QrLifetimeMs(0, first: false), Is.EqualTo(20000));
            Assert.That(BaseSocket.QrLifetimeMs(5000, first: true), Is.EqualTo(5000));
            Assert.That(BaseSocket.QrLifetimeMs(5000, first: false), Is.EqualTo(5000));
        }

        [Test]
        public void CountryCode_GoesIntoTheUserAgent()
        {
            var config = new SocketConfig { CountryCode = "ZA" };
            Assert.That(ValidateConnectionUtil.GetClientPayload(config).UserAgent.LocaleCountryIso31661Alpha2, Is.EqualTo("ZA"));
            Assert.That(ValidateConnectionUtil.GetClientPayload(new SocketConfig()).UserAgent.LocaleCountryIso31661Alpha2, Is.EqualTo("US"));
        }

        [Test]
        public void SyncFullHistory_GoesIntoTheRegistrationNode()
        {
            var creds = AuthenticationUtils.InitAuthCreds();
            foreach (var flag in new[] { true, false })
            {
                var payload = ValidateConnectionUtil.GenerateRegistrationNode(creds, new SocketConfig { SyncFullHistory = flag });
                var props = DeviceProps.Parser.ParseFrom(payload.DevicePairingData.DeviceProps);
                Assert.That(props.RequireFullSync, Is.EqualTo(flag));
            }
        }

        [Test]
        public void WebSubPlatform_DesktopBrowserWithFullSync_UsesTheDesktopPlatform()
        {
            var mac = new SocketConfig { Browser = ["Mac OS", "Desktop", "14"], SyncFullHistory = true };
            Assert.That(ValidateConnectionUtil.GetWebSubPlatform(mac), Is.EqualTo(ClientPayload.Types.WebInfo.Types.WebSubPlatform.Darwin));
            mac.SyncFullHistory = false;
            Assert.That(ValidateConnectionUtil.GetWebSubPlatform(mac), Is.EqualTo(ClientPayload.Types.WebInfo.Types.WebSubPlatform.WebBrowser));
            Assert.That(ValidateConnectionUtil.GetWebSubPlatform(new SocketConfig()), Is.EqualTo(ClientPayload.Types.WebInfo.Types.WebSubPlatform.WebBrowser));
        }

        // ---------------------------------------------------------------- no store at all

        [Test]
        public async Task SocketWorksWithoutAnyStore()
        {
            using var rig = new Rig();

            Assert.That(rig.Config.StateReader, Is.Null);
            // the library reads application state through delegates that default to "nothing": retries / group sends fall back to the server
            Assert.That(await rig.Config.GetMessage(new MessageKey { Id = "x" }, default), Is.Null);
            Assert.That(await rig.Config.CachedGroupMetadata("g@g.us", default), Is.Null);

            var reader = (BaileysCSharp.Core.Store.ISocketStateReader)typeof(BaseSocket).GetProperty("StateReader", NonPublic)!.GetValue(rig.Socket)!;
            Assert.That(reader.GetChat("a@s.whatsapp.net"), Is.Null);
            Assert.That(reader.GetContact("a@s.whatsapp.net"), Is.Null);
            Assert.That(reader.GetMessage("x"), Is.Null);
            Assert.That(reader.GetGroup("g@g.us"), Is.Null);
        }
    }
}
