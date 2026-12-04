using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.MessageReceiptUpdate, ...) or socket.Ev.Process")]
    public class MessageReceiptEventStore : LegacyEventStore
    {
        internal MessageReceiptEventStore(EventEmitter owner) : base(owner)
        {
        }

        /// <summary>Never raised any more (nothing emitted it); kept so existing code compiles.</summary>
        public event EventHandler<MessageReceipt[]>? Upsert { add { } remove { } }

        private EventHandler<MessageReceipt[]>? update;
        public event EventHandler<MessageReceipt[]> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }

        protected override void Handle(EventBatch batch)
        {
            var items = batch.MessageReceiptUpdate;
            if (items is not { Count: > 0 }) return;

            var legacy = items.Select(item =>
            {
                var receipt = item.Receipt;
                var status = item.Status ?? (receipt.PlayedTimestamp > 0 ? WebMessageInfo.Types.Status.Played
                    : receipt.ReadTimestamp > 0 ? WebMessageInfo.Types.Status.Read
                    : WebMessageInfo.Types.Status.DeliveryAck);
                var time = status == WebMessageInfo.Types.Status.Played ? receipt.PlayedTimestamp
                    : status == WebMessageInfo.Types.Status.Read ? receipt.ReadTimestamp
                    : receipt.ReceiptTimestamp;
                return new MessageReceipt
                {
                    MessageID = item.Key.Id,
                    RemoteJid = item.Key.RemoteJid,
                    Status = status,
                    Time = (long)time,
                };
            }).ToArray();
            Raise(update, legacy);
        }
    }
}
