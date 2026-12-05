namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Starts fire-and-forget work without the ambient <see cref="ExecutionContext"/>: AsyncLocal state (such as the key-store
    /// transaction of the caller) must not leak into work that outlives its starter.
    /// </summary>
    internal static class DetachedTask
    {
        public static Task Run(Func<Task> work)
        {
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(work);
            }
        }

        public static ITimer CreateTimer(TimeProvider time, TimerCallback callback, TimeSpan dueTime)
        {
            using (ExecutionContext.SuppressFlow())
            {
                return time.CreateTimer(callback, null, dueTime, Timeout.InfiniteTimeSpan);
            }
        }
    }
}
