using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Utils.Json
{
    /// <summary>
    /// Baileys <c>BufferJSON</c> for <see cref="byte"/> arrays. Writes <c>{"type":"Buffer","data":"&lt;base64&gt;"}</c>.
    /// Reads that form, the legacy Node <c>toJSON</c> form (<c>data</c> as a number array), a bare number array,
    /// an object whose keys are all integers with numeric values (a serialised Uint8Array), and a bare base64 string.
    /// </summary>
    public sealed class BufferJsonConverter : JsonConverter<byte[]>
    {
        public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            if (!BufferJson.TryReadBytes(doc.RootElement, out var bytes))
                throw new JsonException($"Cannot read a Buffer from a JSON {doc.RootElement.ValueKind} value.");
            return bytes;
        }

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "Buffer");
            writer.WriteString("data", Convert.ToBase64String(value));
            writer.WriteEndObject();
        }
    }

    /// <summary>
    /// Reads 64-bit integers written as plain numbers, numeric strings, or protobuf-JS Long objects
    /// (<c>{"low":..,"high":..,"unsigned":..}</c>). Always writes a plain number.
    /// </summary>
    public sealed class LongJsonConverter : JsonConverter<long>
    {
        public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            if (!BufferJson.TryReadLong(doc.RootElement, out var value))
                throw new JsonException($"Cannot read a 64-bit integer from a JSON {doc.RootElement.ValueKind} value.");
            return value;
        }

        public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
            => writer.WriteNumberValue(value);
    }

    /// <summary>Reads a string from a JSON string or number; writes a string.</summary>
    internal sealed class LenientStringConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.Number => System.Text.Encoding.UTF8.GetString(reader.ValueSpan),
                _ => throw new JsonException($"Cannot read a string from {reader.TokenType}.")
            };
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }

    /// <summary>Shared JSON options and element readers for the Baileys-compatible persisted JSON.</summary>
    public static class BufferJson
    {
        /// <summary>Compact JSON, Buffer and Long converters, nulls omitted, no escaping of base64 '+'.</summary>
        public static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new BufferJsonConverter(), new LongJsonConverter() }
        };

        public static readonly JsonWriterOptions WriterOptions = new()
        {
            Indented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static bool TryReadBytes(JsonElement element, out byte[] bytes)
        {
            bytes = [];
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    return TryBase64(element.GetString(), out bytes);

                case JsonValueKind.Array:
                    return TryNumberArray(element, out bytes);

                case JsonValueKind.Object:
                    if (element.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                        && type.GetString() == "Buffer" && element.TryGetProperty("data", out var data))
                    {
                        if (data.ValueKind == JsonValueKind.String) return TryBase64(data.GetString(), out bytes);
                        if (data.ValueKind == JsonValueKind.Array) return TryNumberArray(data, out bytes);
                        return false;
                    }
                    return TryNumericKeys(element, out bytes);

                default:
                    return false;
            }
        }

        public static bool TryReadLong(JsonElement element, out long value)
        {
            value = 0;
            switch (element.ValueKind)
            {
                case JsonValueKind.Number:
                    if (element.TryGetInt64(out value)) return true;
                    if (element.TryGetUInt64(out var u)) { value = unchecked((long)u); return true; }
                    if (element.TryGetDouble(out var d)) { value = (long)d; return true; }
                    return false;

                case JsonValueKind.String:
                    return long.TryParse(element.GetString(), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out value);

                case JsonValueKind.Object:
                    if (element.TryGetProperty("low", out var low) && element.TryGetProperty("high", out var high)
                        && low.ValueKind == JsonValueKind.Number && high.ValueKind == JsonValueKind.Number
                        && TryInt32Lenient(low, out var lo) && TryInt32Lenient(high, out var hi))
                    {
                        value = ((long)hi << 32) | (uint)lo;
                        return true;
                    }
                    return false;

                default:
                    return false;
            }
        }

        private static bool TryInt32Lenient(JsonElement e, out int value)
        {
            if (e.TryGetInt32(out value)) return true;
            if (e.TryGetUInt32(out var u)) { value = unchecked((int)u); return true; }
            return false;
        }

        private static bool TryBase64(string? s, out byte[] bytes)
        {
            bytes = [];
            if (s == null) return false;
            try { bytes = Convert.FromBase64String(s); return true; }
            catch (FormatException) { return false; }
        }

        private static bool TryNumberArray(JsonElement array, out byte[] bytes)
        {
            bytes = new byte[array.GetArrayLength()];
            var i = 0;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var n)) return false;
                bytes[i++] = unchecked((byte)n);
            }
            return true;
        }

        // Baileys reviver: all keys integers and all values numbers -> Buffer.from(Object.values(...)).
        private static bool TryNumericKeys(JsonElement obj, out byte[] bytes)
        {
            bytes = [];
            var items = new List<(int Key, byte Value)>();
            foreach (var prop in obj.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var key)) return false;
                if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out var n)) return false;
                items.Add((key, unchecked((byte)n)));
            }
            if (items.Count == 0) return false;
            items.Sort((a, b) => a.Key.CompareTo(b.Key));
            bytes = items.Select(x => x.Value).ToArray();
            return true;
        }
    }
}
