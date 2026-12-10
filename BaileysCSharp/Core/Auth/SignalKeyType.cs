using System.Text.Json;
using BaileysCSharp.Core.Signal.Group;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils.Json;
using Proto;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>Converts a key value to and from its persisted UTF-8 JSON form.</summary>
    public interface ISignalValueCodec<T> where T : class
    {
        byte[] Encode(T value);
        T Decode(ReadOnlySpan<byte> utf8Json);
    }

    /// <summary>Codec backed by System.Text.Json with a fixed set of options.</summary>
    public sealed class JsonSignalValueCodec<T> : ISignalValueCodec<T> where T : class
    {
        private readonly JsonSerializerOptions _options;
        public JsonSignalValueCodec(JsonSerializerOptions options) => _options = options;

        public byte[] Encode(T value) => JsonSerializer.SerializeToUtf8Bytes(value, _options);

        public T Decode(ReadOnlySpan<byte> utf8Json)
            => JsonSerializer.Deserialize<T>(utf8Json, _options)
               ?? throw new JsonException($"JSON null is not a valid {typeof(T).Name}.");
    }

    /// <summary>Non-generic view of a key type, for stores that handle values opaquely.</summary>
    public abstract class SignalKeyType
    {
        public string Name { get; }
        public Type ValueType { get; }
        private protected SignalKeyType(string name, Type valueType) { Name = name; ValueType = valueType; }

        public abstract byte[] EncodeObject(object value);
        public abstract object DecodeObject(ReadOnlySpan<byte> utf8Json);
        /// <summary>Copy of a mutable value, or the same instance when the type has no clone hook.</summary>
        public abstract object CloneObject(object value);

        public override string ToString() => Name;
    }

    /// <summary>A key type: wire name, value type and persisted JSON codec (Baileys <c>SignalDataTypeMap</c> entry).</summary>
    public sealed class SignalKeyType<T> : SignalKeyType where T : class
    {
        public ISignalValueCodec<T> Codec { get; }
        /// <summary>Copies mutable values on cache read/write; null when values are treated as immutable.</summary>
        public Func<T, T>? Clone { get; }

        internal SignalKeyType(string name, ISignalValueCodec<T> codec, Func<T, T>? clone = null) : base(name, typeof(T))
        {
            Codec = codec;
            Clone = clone;
        }

        public override byte[] EncodeObject(object value) => Codec.Encode((T)value);
        public override object DecodeObject(ReadOnlySpan<byte> utf8Json) => Codec.Decode(utf8Json);
        public override object CloneObject(object value) => Clone == null ? value : Clone((T)value);
    }

    /// <summary>The closed set of key types; wire names identical to Baileys (<c>Types/Auth.ts</c>).</summary>
    public static class SignalKeyTypes
    {
        private static ISignalValueCodec<V> Json<V>() where V : class => new JsonSignalValueCodec<V>(BufferJson.Options);

        // Sessions are persisted as the libsignal-node SessionRecord.serialize() object (plain base64 strings).
        private static readonly JsonSerializerOptions SessionOptions = new()
        {
            WriteIndented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Converters = { new LibSignalKeyPairConverter() }
        };

        public static readonly SignalKeyType<KeyPair> PreKey = new("pre-key", Json<KeyPair>(),
            k => new KeyPair { Private = k.Private, Public = k.Public });

        public static readonly SignalKeyType<SessionRecord> Session = CreateSession();

        /// <summary>UTF-8 JSON of a SenderKeyRecord; opaque bytes to the store.</summary>
        public static readonly SignalKeyType<byte[]> SenderKey = new("sender-key", Json<byte[]>(), b => (byte[])b.Clone());

        public static readonly SignalKeyType<SenderKeyMemory> SenderKeyMemory = new("sender-key-memory",
            new JsonSignalValueCodec<SenderKeyMemory>(BufferJson.Options),
            m => { var c = new SenderKeyMemory(); foreach (var kv in m) c[kv.Key] = kv.Value; return c; });

        public static readonly SignalKeyType<Message.Types.AppStateSyncKeyData> AppStateSyncKey = new("app-state-sync-key",
            new AppStateSyncKeyDataCodec(), d => d.Clone());

        public static readonly SignalKeyType<LTHashState> AppStateSyncVersion = new("app-state-sync-version",
            Json<LTHashState>(), s => s.DeepClone());

        public static readonly SignalKeyType<string> LidMapping = new("lid-mapping", Json<string>());

        public static readonly SignalKeyType<string[]> DeviceList = new("device-list", Json<string[]>(), a => (string[])a.Clone());

        public static readonly SignalKeyType<TcTokenEntry> TcToken = new("tctoken", Json<TcTokenEntry>(), t => t.DeepClone());

        public static readonly SignalKeyType<byte[]> IdentityKey = new("identity-key", Json<byte[]>(), b => (byte[])b.Clone());

        /// <summary>
        /// Secrets of sent, received and synced messages (Baileys 7.2 <c>message-secret</c>). Ids come from <c>MessageSecretStore.GetKeyId</c> and are
        /// escaped so they contain no character a file-based store would rewrite (colon, slash, backslash, Windows-reserved characters).
        /// </summary>
        public static readonly SignalKeyType<MessageSecretRecord> MessageSecret = new("message-secret", Json<MessageSecretRecord>(), r => r.DeepClone());

        public static IReadOnlyList<SignalKeyType> All { get; } =
        [
            PreKey, Session, SenderKey, SenderKeyMemory, AppStateSyncKey, AppStateSyncVersion,
            LidMapping, DeviceList, TcToken, IdentityKey, MessageSecret
        ];

        private static SignalKeyType<SessionRecord> CreateSession()
        {
            var codec = new JsonSignalValueCodec<SessionRecord>(SessionOptions);
            return new SignalKeyType<SessionRecord>("session", codec, r => codec.Decode(codec.Encode(r)));
        }
    }

    /// <summary>
    /// KeyPair as libsignal-node serialises it inside a session (<c>{"pubKey":b64,"privKey":b64}</c>, plain base64 strings).
    /// Also reads the <c>public</c>/<c>private</c> spelling the legacy C# files used.
    /// </summary>
    internal sealed class LibSignalKeyPairConverter : System.Text.Json.Serialization.JsonConverter<KeyPair>
    {
        public override KeyPair? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Key pair must be an object.");
            byte[]? Get(params string[] names)
            {
                foreach (var n in names)
                    if (root.TryGetProperty(n, out var e) && e.ValueKind != JsonValueKind.Null)
                        return BufferJson.TryReadBytes(e, out var b) ? b : throw new JsonException($"Invalid {n}.");
                return null;
            }
            return new KeyPair { Public = Get("pubKey", "public")!, Private = Get("privKey", "private")! };
        }

        public override void Write(Utf8JsonWriter writer, KeyPair value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("pubKey", Convert.ToBase64String(value.Public));
            writer.WriteString("privKey", Convert.ToBase64String(value.Private));
            writer.WriteEndObject();
        }
    }

    /// <summary>Key id builders matching the Baileys conventions (doc 31, 1.2).</summary>
    public static class SignalKeyIds
    {
        /// <summary><c>{groupId}::{senderId}::{deviceId}</c> (sender-key-name.ts).</summary>
        public static string SenderKey(string groupId, string senderId, int deviceId) => $"{groupId}::{senderId}::{deviceId}";

        /// <summary>lid-mapping reverse entry id: <c>{lidUser}_reverse</c>.</summary>
        public static string LidMappingReverse(string lidUser) => $"{lidUser}_reverse";
    }

    internal sealed class AppStateSyncKeyDataCodec : ISignalValueCodec<Message.Types.AppStateSyncKeyData>
    {
        public byte[] Encode(Message.Types.AppStateSyncKeyData value)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, BufferJson.WriterOptions))
            {
                w.WriteStartObject();
                if (value.HasKeyData)
                {
                    w.WriteStartObject("keyData");
                    w.WriteString("type", "Buffer");
                    w.WriteString("data", Convert.ToBase64String(value.KeyData.Span));
                    w.WriteEndObject();
                }
                if (value.Fingerprint != null)
                {
                    var f = value.Fingerprint;
                    w.WriteStartObject("fingerprint");
                    if (f.HasRawId) w.WriteNumber("rawId", f.RawId);
                    if (f.HasCurrentIndex) w.WriteNumber("currentIndex", f.CurrentIndex);
                    w.WriteStartArray("deviceIndexes");
                    foreach (var i in f.DeviceIndexes) w.WriteNumberValue(i);
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                if (value.HasTimestamp) w.WriteNumber("timestamp", value.Timestamp);
                w.WriteEndObject();
            }
            return ms.ToArray();
        }

        public Message.Types.AppStateSyncKeyData Decode(ReadOnlySpan<byte> utf8Json)
        {
            var reader = new Utf8JsonReader(utf8Json);
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("app-state-sync-key must be an object.");

            var result = new Message.Types.AppStateSyncKeyData();
            if (root.TryGetProperty("keyData", out var kd) && kd.ValueKind != JsonValueKind.Null)
            {
                if (!BufferJson.TryReadBytes(kd, out var bytes)) throw new JsonException("Invalid keyData.");
                result.KeyData = Google.Protobuf.ByteString.CopyFrom(bytes);
            }
            if (root.TryGetProperty("timestamp", out var ts) && ts.ValueKind != JsonValueKind.Null)
            {
                if (!BufferJson.TryReadLong(ts, out var t)) throw new JsonException("Invalid timestamp.");
                result.Timestamp = t;
            }
            if (root.TryGetProperty("fingerprint", out var fp) && fp.ValueKind == JsonValueKind.Object)
            {
                var f = new Message.Types.AppStateSyncKeyFingerprint();
                if (fp.TryGetProperty("rawId", out var r) && r.ValueKind == JsonValueKind.Number) f.RawId = r.GetUInt32();
                if (fp.TryGetProperty("currentIndex", out var c) && c.ValueKind == JsonValueKind.Number) f.CurrentIndex = c.GetUInt32();
                if (fp.TryGetProperty("deviceIndexes", out var di) && di.ValueKind == JsonValueKind.Array)
                    foreach (var item in di.EnumerateArray()) f.DeviceIndexes.Add(item.GetUInt32());
                result.Fingerprint = f;
            }
            return result;
        }
    }
}
