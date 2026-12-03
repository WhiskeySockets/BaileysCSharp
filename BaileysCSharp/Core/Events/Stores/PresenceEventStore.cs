using BaileysCSharp.Core.Types.Chats;

namespace BaileysCSharp.Core.Events.Stores
{
    public class PresenceEventStore : DataEventStore<PresenceModel>
    {
        public PresenceEventStore() : base(false)
        {
        }

        public event EventHandler<PresenceModel> Update;

        public override void Execute(EmitType value, PresenceModel[] args)
        {
            foreach (var item in args)
            {
                switch (value)
                {
                    case EmitType.Update:
                        Update?.Invoke(this, item);
                        break;
                }
            }
        }
    }

}
