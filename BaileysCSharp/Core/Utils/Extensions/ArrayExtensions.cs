using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BaileysCSharp.Core.Utils.Extensions
{
    public static class ArrayExtensions
    {
        public static T[] SubArray<T>(this T[] array, int startIndex, int length)
        {
            int num;
            if (array == null || (num = array.Length) == 0)
            {
                return new T[0];
            }

            if (startIndex < 0 || length <= 0 || startIndex + length > num)
            {
                return new T[0];
            }

            if (startIndex == 0 && length == num)
            {
                return array;
            }

            T[] array2 = new T[length];
            Array.Copy(array, startIndex, array2, 0, length);
            return array2;
        }


        public static void Set<T>(this T[] array, T[] copy, int index = 0)
        {
            Array.Copy(copy, 0, array, index, copy.Length);
        }


        /// <summary>Array.prototype.slice(start, end): negative indices count from the end, out of range indices are clamped.</summary>
        public static T[] Slice<T>(this T[] bytes, int start, int end)
        {
            var length = bytes.Length;
            var from = start < 0 ? Math.Max(length + start, 0) : Math.Min(start, length);
            var to = end < 0 ? Math.Max(length + end, 0) : Math.Min(end, length);
            if (to <= from)
            {
                return Array.Empty<T>();
            }
            return bytes.AsSpan(from, to - from).ToArray();
        }

        public static TResult[] Map<TSource, TResult>(this IEnumerable<TSource> source, Func<TSource, IEnumerable<TResult>> selector)
        {
            return source.SelectMany(selector).ToArray();
        }

        public static int Compare<T>(this T[] source, T[] target)
        {
            var total = 0;
            if (source.Length != target.Length)
            {
                return -1;
            }
            for (int i = 0; i < source.Length; i++)
            {
                if (!source[i].Equals(target[i]))
                {
                    total++;
                }
            }
            return total;
        }

        public static T[] Slice<T>(this T[] bytes, int start)
        {
            if (start > 0)
            {
                return bytes.Skip(start).ToArray();
            }

            return bytes.Slice(start, bytes.Length - start);
        }
}
}
