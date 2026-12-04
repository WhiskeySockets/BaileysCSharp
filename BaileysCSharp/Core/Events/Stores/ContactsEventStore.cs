using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.ContactsUpsert/ContactsUpdate, ...) or socket.Ev.Process")]
    public class ContactsEventStore : LegacyEventStore
    {
        internal ContactsEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<ContactModel[]>? upsert;
        private EventHandler<ContactModel[]>? update;
        public event EventHandler<ContactModel[]> Upsert { add { upsert += value; EnsureSubscribed(); } remove { upsert -= value; } }
        public event EventHandler<ContactModel[]> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }

        protected override void Handle(EventBatch batch)
        {
            if (batch.ContactsUpsert is { Count: > 0 } upserts) Raise(upsert, upserts.ToArray());
            if (batch.ContactsUpdate is { Count: > 0 } updates) Raise(update, updates.ToArray());
        }
    }
}
