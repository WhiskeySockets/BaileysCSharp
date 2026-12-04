using System.Diagnostics.CodeAnalysis;

namespace BaileysCSharp.Core.Events
{
    /// <summary>Insertion-ordered dictionary (like a JS object with string keys): removing and re-adding a key moves it to the end.</summary>
    internal sealed class OrderedMap<TKey, TValue> where TKey : notnull
    {
        private readonly Dictionary<TKey, LinkedListNode<KeyValuePair<TKey, TValue>>> map = new();
        private readonly LinkedList<KeyValuePair<TKey, TValue>> list = new();

        public int Count => map.Count;

        public bool ContainsKey(TKey key) => map.ContainsKey(key);

        public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value)
        {
            if (map.TryGetValue(key, out var node))
            {
                value = node.Value.Value;
                return true;
            }
            value = default;
            return false;
        }

        public TValue? GetOrDefault(TKey key) => map.TryGetValue(key, out var node) ? node.Value.Value : default;

        /// <summary>Adds or replaces; a replaced key keeps its position (JS assignment semantics).</summary>
        public void Set(TKey key, TValue value)
        {
            if (map.TryGetValue(key, out var node))
            {
                node.Value = new KeyValuePair<TKey, TValue>(key, value);
                return;
            }
            map[key] = list.AddLast(new KeyValuePair<TKey, TValue>(key, value));
        }

        public bool Remove(TKey key)
        {
            if (!map.Remove(key, out var node))
                return false;
            list.Remove(node);
            return true;
        }

        public void Clear()
        {
            map.Clear();
            list.Clear();
        }

        public IEnumerable<TValue> Values
        {
            get
            {
                for (var node = list.First; node != null; node = node.Next)
                    yield return node.Value.Value;
            }
        }

        public IEnumerable<TKey> Keys
        {
            get
            {
                for (var node = list.First; node != null; node = node.Next)
                    yield return node.Value.Key;
            }
        }

        public List<KeyValuePair<TKey, TValue>> ToList() => list.ToList();
    }
}
