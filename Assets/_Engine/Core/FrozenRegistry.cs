using System;
using System.Collections;
using System.Collections.Generic;

namespace Cnc.Core
{
    public interface IIdentifiableSpec
    {
        int SchemaVersion { get; }
        string Id { get; }
        string Extends { get; }
    }

    /// <summary>
    /// 4-byte dense integer handle baked at load time so runtime simulation and rendering
    /// perform O(1) flat array lookups with zero string hashing or GC allocation.
    /// </summary>
    public readonly struct DefHandle<T> : IEquatable<DefHandle<T>> where T : class
    {
        public static readonly DefHandle<T> Invalid = new DefHandle<T>(-1);

        public readonly int Index;
        public bool IsValid => Index >= 0;

        public DefHandle(int index)
        {
            Index = index;
        }

        public bool Equals(DefHandle<T> other) => Index == other.Index;
        public override bool Equals(object obj) => obj is DefHandle<T> other && Equals(other);
        public override int GetHashCode() => Index;
        public static bool operator ==(DefHandle<T> a, DefHandle<T> b) => a.Index == b.Index;
        public static bool operator !=(DefHandle<T> a, DefHandle<T> b) => a.Index != b.Index;
        public override string ToString() => IsValid ? $"Handle<{typeof(T).Name}>({Index})" : $"Handle<{typeof(T).Name}>(Invalid)";
    }

    public sealed class FrozenRegistry<T> : IReadOnlyList<T> where T : class, IIdentifiableSpec
    {
        private readonly T[] _items;
        private readonly Dictionary<string, DefHandle<T>> _idToHandle;

        public static readonly FrozenRegistry<T> Empty = new FrozenRegistry<T>(Array.Empty<T>());

        public int Count => _items.Length;

        public FrozenRegistry(IEnumerable<T> items)
        {
            var list = new List<T>();
            if (items != null)
            {
                foreach (var item in items)
                {
                    if (item != null && !string.IsNullOrWhiteSpace(item.Id))
                    {
                        list.Add(item);
                    }
                }
            }

            list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            _items = list.ToArray();
            _idToHandle = new Dictionary<string, DefHandle<T>>(_items.Length, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < _items.Length; i++)
            {
                _idToHandle[_items[i].Id] = new DefHandle<T>(i);
            }
        }

        public T this[int index] => _items[index];

        public T this[DefHandle<T> handle] =>
            handle.Index >= 0 && handle.Index < _items.Length
                ? _items[handle.Index]
                : throw new IndexOutOfRangeException($"Invalid {handle} for registry of size {_items.Length}.");

        public bool TryGet(DefHandle<T> handle, out T value)
        {
            if (handle.Index >= 0 && handle.Index < _items.Length)
            {
                value = _items[handle.Index];
                return true;
            }

            value = null;
            return false;
        }

        public bool TryGetHandle(string id, out DefHandle<T> handle)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                handle = DefHandle<T>.Invalid;
                return false;
            }

            return _idToHandle.TryGetValue(id, out handle);
        }

        public bool TryGetById(string id, out T value)
        {
            if (TryGetHandle(id, out var handle))
            {
                value = _items[handle.Index];
                return true;
            }

            value = null;
            return false;
        }

        public bool ContainsId(string id) => !string.IsNullOrWhiteSpace(id) && _idToHandle.ContainsKey(id);

        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < _items.Length; i++)
            {
                yield return _items[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
