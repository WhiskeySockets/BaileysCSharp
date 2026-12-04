using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.CredsUpdate, ...) or socket.Ev.Process")]
    public class AuthEventStore : LegacyEventStore
    {
        internal AuthEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<AuthenticationCreds>? update;
        public event EventHandler<AuthenticationCreds> Update
        {
            add { update += value; EnsureSubscribed(); }
            remove { update -= value; }
        }

        protected override void Handle(EventBatch batch)
        {
            var item = batch.CredsUpdate;
            if (item != null) Raise(update, item.Creds);
        }
    }
}
