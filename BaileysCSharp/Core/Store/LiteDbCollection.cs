using LiteDB;
using System.Collections;

namespace BaileysCSharp.Core.Store
{
    /// <summary>LiteDB collection with an in-memory index by id. Enumeration walks a snapshot, so it is safe while the collection changes.</summary>
    public class LiteDbCollection<T> : IEnumerable<T> where T : IMayHaveID
    {
        private readonly ILiteCollection<T> collection;
        private readonly Dictionary<string, T> byId = new(StringComparer.Ordinal);

        public LiteDbCollection(LiteDatabase database)
        {
            collection = database.GetCollection<T>();
            foreach (var item in collection.FindAll())
            {
                byId[item.GetID()] = item;
            }
        }

        public void Add(T item)
        {
            Upsert([item]);
        }

        public IEnumerator<T> GetEnumerator()
        {
            return byId.Values.ToList().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        public bool Delete(T item)
        {
            byId.Remove(item.GetID());
            return collection.Delete(item.GetID());
        }

        public void DeleteAll()
        {
            collection.DeleteAll();
            byId.Clear();
        }

        /// <summary>Inserts the items whose id is not in the collection yet; existing items are left as they are.</summary>
        public void InsertBulk(IEnumerable<T> toAdd)
        {
            InsertIfAbsent(toAdd);
        }

        /// <summary>Inserts new items and replaces existing ones with the same id.</summary>
        public void Upsert(IEnumerable<T> toAdd)
        {
            var items = new List<T>();
            foreach (var item in toAdd)
            {
                byId[item.GetID()] = item;
                items.Add(item);
            }
            if (items.Count > 0)
                collection.Upsert(items);
        }

        public T[] InsertIfAbsent(IEnumerable<T> @new)
        {
            List<T> result = new List<T>();
            foreach (var item in @new)
            {
                if (byId.ContainsKey(item.GetID()))
                {
                    continue;
                }
                byId[item.GetID()] = item;
                result.Add(item);
            }
            if (result.Count > 0)
                collection.InsertBulk(result);
            return result.ToArray();
        }

        internal T? FindByID(string iD)
        {
            return iD != null && byId.TryGetValue(iD, out var item) ? item : default;
        }

        internal void Update(T existing)
        {
            collection.Update(existing);
        }
    }
}
