using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Types.Chats;

namespace BaileysCSharp.Tests.Socket
{
    /// <summary>Sending to a group on a closed connection fails with a connection-closed Boom, not an ArgumentNullException from a LINQ call.</summary>
    public class SendAfterCloseTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private const string Group = "120363000000000001@g.us";

        private static async Task<(WASocket socket, SocketConfig config)> ClosedSocket(Func<string, CancellationToken, Task<GroupMetadataModel?>>? cache)
        {
            var transport = new FakeTransport();
            var server = new FakeWaServer(transport);
            var creds = AuthenticationUtils.InitAuthCreds();
            creds.Me = new ContactModel { ID = "27000000001:3@s.whatsapp.net", LID = "9000000001:3@lid" };
            var config = new SocketConfig
            {
                SessionName = "sendclosed-" + Guid.NewGuid().ToString("N"),
                Auth = new AuthenticationState { Creds = creds, Keys = new InMemorySignalKeyStore() },
                Logger = new DefaultLogger { Level = LogLevel.Fatal },
                TransportFactory = () => transport,
                NoiseCertificateRoot = server.Root,
                DefaultQueryTimeoutMs = 5000,
            };
            if (cache != null) config.CachedGroupMetadata = cache;
            var socket = new WASocket(config);
            await Task.WhenAll(socket.ConnectAsync(), server.HandshakeAsync()).WaitAsync(Wait);
            await socket.EndAsync();
            return (socket, config);
        }

        private static async Task AssertClosed(Func<string, CancellationToken, Task<GroupMetadataModel?>>? cache)
        {
            var (socket, config) = await ClosedSocket(cache);
            try
            {
                var ex = Assert.ThrowsAsync<Boom>(async () => await socket.SendMessage(Group, new TextMessageContent { Text = "hi", DisableLinkPreview = true }));
                Assert.That(ex!.Data?.StatusCode, Is.EqualTo((int)DisconnectReason.ConnectionClosed));
            }
            finally
            {
                try { socket.Dispose(); } catch { }
                try { Directory.Delete(config.CacheRoot, true); } catch { }
            }
        }

        [Test]
        public Task GroupSendOnClosedConnectionFailsCleanly() => AssertClosed(null);

        [Test]
        public Task GroupSendWithCachedMetadataOnClosedConnectionFailsCleanly()
            => AssertClosed((_, _) => Task.FromResult<GroupMetadataModel?>(new GroupMetadataModel { ID = Group, AddressingMode = "lid", Participants = [new GroupParticipantModel { ID = "150641817182376@lid" }] }));

        [Test]
        public Task GroupSendWithCachedMetadataWithoutParticipantsFailsCleanly()
            => AssertClosed((_, _) => Task.FromResult<GroupMetadataModel?>(new GroupMetadataModel { ID = Group }));
    }
}
