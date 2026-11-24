using System;
using System.Collections.Concurrent;

namespace Cnc.Core
{
    /// <summary>
    /// Lock-free queue for delivering background-thread work (FileSystemWatcher, LLM/WebSocket streams)
    /// to the main thread at the beginning of each frame.
    /// </summary>
    public sealed class MainThreadInbox
    {
        private readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();

        public int PendingCount => _queue.Count;

        public void Enqueue(Action work)
        {
            if (work != null)
            {
                _queue.Enqueue(work);
            }
        }

        public int Drain(int maxItems = int.MaxValue)
        {
            int processed = 0;
            while (processed < maxItems && _queue.TryDequeue(out var work))
            {
                work();
                processed++;
            }

            return processed;
        }
    }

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
