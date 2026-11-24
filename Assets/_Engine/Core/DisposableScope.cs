using System;
using System.Collections.Generic;

namespace Cnc.Core
{
    /// <summary>
    /// Deterministic LIFO resource lifetime container for maps, hot reloads, and GPU/native assets.
    /// Keeps Cnc.Core engine-agnostic while supporting UnityEngine.Object via custom releaser delegates.
    /// </summary>
    public sealed class DisposableScope : IDisposable
    {
        private readonly object _gate = new object();
        private readonly Stack<Action> _cleanups = new Stack<Action>();
        private bool _disposed;

        public string Name { get; }
        public bool IsDisposed => _disposed;

        public int RegisteredCount
        {
            get
            {
                lock (_gate)
                {
                    return _cleanups.Count;
                }
            }
        }

        public DisposableScope(string name = "Scope")
        {
            Name = string.IsNullOrEmpty(name) ? "Scope" : name;
        }

        public T Track<T>(T disposable) where T : IDisposable
        {
            if (disposable == null)
            {
                return default;
            }

            Register(disposable.Dispose);
            return disposable;
        }

        public T Track<T>(T resource, Action<T> releaser) where T : class
        {
            if (resource == null)
            {
                return null;
            }

            if (releaser == null)
            {
                throw new ArgumentNullException(nameof(releaser));
            }

            Register(() => releaser(resource));
            return resource;
        }

        public void Register(Action cleanup)
        {
            if (cleanup == null)
            {
                return;
            }

            bool runImmediately = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    runImmediately = true;
                }
                else
                {
                    _cleanups.Push(cleanup);
                }
            }

            if (runImmediately)
            {
                cleanup();
            }
        }

        public DisposableScope CreateChild(string childName)
        {
            var child = new DisposableScope($"{Name}/{childName}");
            Track(child);
            return child;
        }

        public void Dispose()
        {
            List<Action> toRun = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_cleanups.Count > 0)
                {
                    toRun = new List<Action>(_cleanups.Count);
                    while (_cleanups.Count > 0)
                    {
                        toRun.Add(_cleanups.Pop());
                    }
                }
            }

            if (toRun == null)
            {
                return;
            }

            List<Exception> exceptions = null;
            for (int i = 0; i < toRun.Count; i++)
            {
                try
                {
                    toRun[i]?.Invoke();
                }
                catch (Exception ex)
                {
                    exceptions ??= new List<Exception>();
                    exceptions.Add(ex);
                }
            }

            if (exceptions != null && exceptions.Count > 0)
            {
                throw new AggregateException($"One or more errors occurred while disposing scope '{Name}'.", exceptions);
            }
        }
    }
}
