using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// A minimal <c>JSON.stringify</c> look-alike: compact output, keys in insertion order, null values kept, and the same string escaping
    /// (non-ASCII, <c>&lt;&gt;&amp;</c> and <c>'</c> stay raw). Used for the JSON strings WhatsApp parses (<c>buttonParamsJson</c>, <c>paramsJson</c>).
    /// </summary>
    internal static class JsJson
    {
        public static string Quote(string value)
        {
            var sb = new StringBuilder(value.Length + 2);
            AppendString(sb, value);
            return sb.ToString();
        }

        /// <summary>An object from key / value pairs; pairs whose value is <see cref="Omit"/> are skipped (JS <c>undefined</c>).</summary>
        public static string Object(params (string Key, object? Value)[] pairs) => Stringify(pairs.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal), pairs.Select(p => p.Key));

        /// <summary>JS <c>undefined</c>: the property is left out.</summary>
        public static readonly object Omit = new();

        private static string Stringify(IDictionary<string, object?> map, IEnumerable<string> order)
        {
            var sb = new StringBuilder();
            AppendObject(sb, order.Select(k => new KeyValuePair<string, object?>(k, map[k])));
            return sb.ToString();
        }

        public static string Stringify(object? value)
        {
            var sb = new StringBuilder();
            Append(sb, value);
            return sb.ToString();
        }

        private static void AppendObject(StringBuilder sb, IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            sb.Append('{');
            var first = true;
            foreach (var pair in pairs)
            {
                if (ReferenceEquals(pair.Value, Omit))
                {
                    continue;
                }

                if (!first) sb.Append(',');
                first = false;
                AppendString(sb, pair.Key);
                sb.Append(':');
                Append(sb, pair.Value);
            }
            sb.Append('}');
        }

        private static void Append(StringBuilder sb, object? value)
        {
            switch (value)
            {
                case null: sb.Append("null"); break;
                case string s: AppendString(sb, s); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case int or long or short or byte or uint or ulong or ushort or sbyte: sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
                case float f: AppendDouble(sb, f); break;
                case double d: AppendDouble(sb, d); break;
                case decimal m: sb.Append(m.ToString(CultureInfo.InvariantCulture)); break;
                case JsonElement e: AppendElement(sb, e); break;
                case IDictionary<string, object?> dict: AppendObject(sb, dict); break;
                case System.Collections.IEnumerable list: // arrays; a string was handled above
                    sb.Append('[');
                    var first = true;
                    foreach (var item in list)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        // JS writes undefined array items as null
                        Append(sb, ReferenceEquals(item, Omit) ? null : item);
                    }
                    sb.Append(']');
                    break;
                default: throw new ArgumentException("Cannot serialise " + value.GetType().Name);
            }
        }

        private static void AppendDouble(StringBuilder sb, double d)
        {
            // JSON.stringify writes NaN and Infinity as null
            if (double.IsNaN(d) || double.IsInfinity(d))
            {
                sb.Append("null");
                return;
            }

            sb.Append(d == Math.Floor(d) && Math.Abs(d) < 1e21 ? ((decimal)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void AppendElement(StringBuilder sb, JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    AppendObject(sb, e.EnumerateObject().Select(p => new KeyValuePair<string, object?>(p.Name, p.Value)));
                    break;
                case JsonValueKind.Array:
                    sb.Append('[');
                    var first = true;
                    foreach (var item in e.EnumerateArray())
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        AppendElement(sb, item);
                    }
                    sb.Append(']');
                    break;
                case JsonValueKind.String: AppendString(sb, e.GetString()!); break;
                case JsonValueKind.Number: sb.Append(e.GetRawText()); break;
                case JsonValueKind.True: sb.Append("true"); break;
                case JsonValueKind.False: sb.Append("false"); break;
                default: sb.Append("null"); break;
            }
        }

        private static void AppendString(StringBuilder sb, string value)
        {
            sb.Append('"');
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        var lone = char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                            && !(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(value[i - 1]));
                        if (c < 0x20 || lone)
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
