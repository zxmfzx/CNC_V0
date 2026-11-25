using System;
using System.Collections.Concurrent;

namespace Cnc.Core
{
    /// <summary>
    /// Lock-free typed channel for delivering background-thread messages (FileSystemWatcher batches,
    /// LLM/TCP tactical stream envelopes) to the main thread without closure allocations.
    /// </summary>
    public sealed class MainThreadChannel<T>
    {
        private readonly ConcurrentQueue<T> _queue = new ConcurrentQueue<T>();

        public int PendingCount => _queue.Count;

        public void Post(T message) => _queue.Enqueue(message);

        public bool TryDequeue(out T message) => _queue.TryDequeue(out message);

        public int Drain(Action<T> handler, int maxItems = int.MaxValue)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }

            int processed = 0;
            while (processed < maxItems && _queue.TryDequeue(out var item))
            {
                handler(item);
                processed++;
            }

            return processed;
        }
    }
}
