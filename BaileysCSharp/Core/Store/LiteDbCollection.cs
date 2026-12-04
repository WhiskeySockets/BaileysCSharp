using LiteDB;
using System.Collections;
using System.Linq.Expressions;

namespace BaileysCSharp.Core.Store
{
    /// <summary>
    /// Thin typed wrapper over a LiteDB collection keyed by <see cref="IMayHaveID.GetID"/>. Nothing is cached in memory: every read goes to
    /// LiteDB (by id or by index) and returns a fresh object. Enumeration streams from the database; callers that enumerate while other
    /// threads write should materialize it (<c>ToList()</c>) under their own lock.
    /// </summary>
    public class LiteDbCollection<T> : IEnumerable<T> where T : IMayHaveID
    {
        private readonly ILiteCollection<T> collection;

        public LiteDbCollection(LiteDatabase database)
        {
            collection = database.GetCollection<T>();
        }

        /// <summary>Creates (when missing) an index over <paramref name="expression"/>.</summary>
        public void EnsureIndex<K>(Expression<Func<T, K>> expression)
        {
            collection.EnsureIndex(expression);
        }

        public void Add(T item)
        {
            Upsert([item]);
        }

        public IEnumerator<T> GetEnumerator()
        {
            return collection.FindAll().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        public bool Delete(T item)
        {
            return collection.Delete(item.GetID());
        }

        public bool Delete(string id)
        {
            return collection.Delete(id);
        }

        /// <summary>Deletes every item matching <paramref name="predicate"/> (uses an index when the predicate allows it). Returns the count.</summary>
        public int DeleteMany(Expression<Func<T, bool>> predicate)
        {
            return collection.DeleteMany(predicate);
        }

        public void DeleteAll()
        {
            collection.DeleteAll();
        }

        public long Count()
        {
            return collection.LongCount();
        }

        public long Count(Expression<Func<T, bool>> predicate)
        {
            return collection.LongCount(predicate);
        }

        public bool Exists(string id)
        {
            return collection.Exists(Query.EQ("_id", id));
        }

        /// <summary>Inserts the items whose id is not in the collection yet; existing items are left as they are.</summary>
        public void InsertBulk(IEnumerable<T> toAdd)
        {
            InsertIfAbsent(toAdd);
        }

        /// <summary>Inserts new items and replaces existing ones with the same id.</summary>
        public void Upsert(IEnumerable<T> toAdd)
        {
            collection.Upsert(toAdd);
        }

        /// <summary>Inserts the items that are not stored yet (also de-duplicating within <paramref name="new"/>) and returns them.</summary>
        public T[] InsertIfAbsent(IEnumerable<T> @new)
        {
            var result = new List<T>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unique = new List<T>();
            foreach (var item in @new)
            {
                if (seen.Add(item.GetID()))
                    unique.Add(item);
            }

            // look the ids up in chunks (one indexed query per chunk instead of one per item)
            const int chunkSize = 500;
            for (var i = 0; i < unique.Count; i += chunkSize)
            {
                var chunk = unique.GetRange(i, Math.Min(chunkSize, unique.Count - i));
                var ids = new BsonArray(chunk.Select(x => new BsonValue(x.GetID())));
                var stored = collection.Query().Where("_id IN @0", ids).ToList().Select(x => x.GetID()).ToHashSet(StringComparer.Ordinal);
                result.AddRange(chunk.Where(x => !stored.Contains(x.GetID())));
            }

            if (result.Count > 0)
                collection.InsertBulk(result);
            return result.ToArray();
        }

        internal T? FindByID(string iD)
        {
            return iD == null ? default : collection.FindById(iD);
        }

        internal void Update(T existing)
        {
            collection.Update(existing);
        }

        /// <summary>Queries by predicate, ordered descending by <paramref name="orderBy"/>, with paging.</summary>
        internal List<T> Page<K>(Expression<Func<T, bool>>? predicate, Expression<Func<T, K>> orderBy, bool descending, int skip, int take)
        {
            var query = collection.Query();
            if (predicate != null)
                query = query.Where(predicate);
            var ordered = descending ? query.OrderByDescending(orderBy) : query.OrderBy(orderBy);
            return ordered.Skip(skip).Limit(take).ToList();
        }
    }
}
