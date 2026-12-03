namespace BaileysCSharp.Core.Events.Stores
{
    public interface IEventStore
    {
        void Flush();
    }
    public interface IEventStore<T> : IEventStore
    {
        void Emit(EmitType action, params T[] data);
    }
}
