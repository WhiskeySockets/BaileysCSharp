using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Groups;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Newsletters;
using Proto;

namespace BaileysCSharp.Core.Events.Stores
{
    [Obsolete("Use socket.Ev.On(BaileysEvents.NewsletterMetadataUpsert/Update/Delete, ...) or socket.Ev.Process")]
    public class NewsletterMetaDataEventStore : LegacyEventStore
    {
        internal NewsletterMetaDataEventStore(EventEmitter owner) : base(owner)
        {
        }

        private EventHandler<NewsletterMetaData[]>? upsert;
        private EventHandler<NewsletterMetaData[]>? update;
        private EventHandler<NewsletterMetaData[]>? delete;
        public event EventHandler<NewsletterMetaData[]> Upsert { add { upsert += value; EnsureSubscribed(); } remove { upsert -= value; } }
        public event EventHandler<NewsletterMetaData[]> Update { add { update += value; EnsureSubscribed(); } remove { update -= value; } }
        public event EventHandler<NewsletterMetaData[]> Delete { add { delete += value; EnsureSubscribed(); } remove { delete -= value; } }

        protected override void Handle(EventBatch batch)
        {
            if (batch.Get(BaileysEvents.NewsletterMetadataUpsert) is { } upserts) Raise(upsert, upserts.ToArray());
            if (batch.Get(BaileysEvents.NewsletterMetadataUpdate) is { } updates) Raise(update, updates.ToArray());
            if (batch.Get(BaileysEvents.NewsletterMetadataDelete) is { } deletes) Raise(delete, deletes.ToArray());
        }
    }
}
