using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;

namespace BaileysCSharp.Core.Store
{
    /// <summary>
    /// Optional read access to application state (chats, contacts, messages, group metadata) that some notification and app-state-sync
    /// handlers use to turn an incoming change into an update of the full object. The socket works without one: such changes are then simply
    /// not turned into updates. <see cref="LiteDbStore"/> implements it; assign it to <see cref="Types.SocketConfig.StateReader"/>.
    /// </summary>
    public interface ISocketStateReader
    {
        ChatModel? GetChat(string? jid);
        ContactModel? GetContact(string jid);
        MessageModel? GetMessage(string id);
        GroupMetadataModel? GetGroup(string jid);
    }

    /// <summary>Reader used when the application did not configure one: knows nothing.</summary>
    internal sealed class NullSocketStateReader : ISocketStateReader
    {
        public static readonly NullSocketStateReader Instance = new();

        public ChatModel? GetChat(string? jid) => null;
        public ContactModel? GetContact(string jid) => null;
        public MessageModel? GetMessage(string id) => null;
        public GroupMetadataModel? GetGroup(string jid) => null;
    }
}
