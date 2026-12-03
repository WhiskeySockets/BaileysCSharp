using System.Text.Json;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Utils.Json;

namespace BaileysCSharp.Core.Signal.Group
{
    public class SenderKeyRecord
    {
        private const int MAX_STATES = 5;

        public List<SenderKeyState> SenderKeys { get; set; }

        public SenderKeyRecord()
        {
            SenderKeys = new List<SenderKeyState>();
        }

        public bool IsEmpty
        {
            get
            {
                return SenderKeys.Count == 0;
            }
        }

        /// <summary>The most recently added state (used for sending), or null when empty.</summary>
        public SenderKeyState? GetLatestSenderKeyState()
        {
            return SenderKeys.Count > 0 ? SenderKeys[SenderKeys.Count - 1] : null;
        }

        /// <summary>The state with exactly this key id (used for receiving), or null.</summary>
        public SenderKeyState? GetSenderStateKey(uint keyId)
        {
            return SenderKeys.FirstOrDefault(x => x.SenderKeyId == keyId);
        }

        internal void AddSenderKeyState(uint id, uint iteration, byte[] chainKey, byte[] signatureKey)
        {
            SenderKeys.Add(new SenderKeyState()
            {
                SenderKeyId = id,
                SenderChainKey = new SenderChainKeyStructure()
                {
                    Iteration = iteration,
                    Seed = chainKey
                },
                SenderSigningKey = new SenderSigningKeyStructure()
                {
                    Public = signatureKey
                }
            });
            if (SenderKeys.Count > MAX_STATES)
            {
                SenderKeys.RemoveAt(0);
            }
        }

        internal void SetSenderKeyState(uint id, uint iteration, byte[] chainKey, KeyPair keyPair)
        {
            SenderKeys = [new SenderKeyState(id, iteration, chainKey, keyPair)];
        }

        // ---- persisted form (Baileys SenderKeyRecord.serialize()) ----------------------------------------------------
        // The record is stored as the UTF-8 bytes of JSON.stringify(record.serialize()): an array of
        // { senderKeyId, senderChainKey: { iteration, seed }, senderSigningKey: { public, private? },
        //   senderMessageKeys: [ { iteration, seed } ] } with every byte array in Node's Buffer.toJSON form,
        // {"type":"Buffer","data":[n,...]}. Reading also accepts base64 Buffer forms and the old C# shape
        // ({"SenderKeys":[{..., "senderMessage":[{"Iteration":n,"Seed":"b64"}]}]}).

        /// <summary>UTF-8 JSON bytes in the exact form Baileys stores.</summary>
        internal byte[] SerializeToBytes()
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, BufferJson.WriterOptions))
            {
                w.WriteStartArray();
                foreach (var state in SenderKeys)
                {
                    w.WriteStartObject();
                    w.WriteNumber("senderKeyId", state.SenderKeyId);

                    w.WriteStartObject("senderChainKey");
                    w.WriteNumber("iteration", state.SenderChainKey.Iteration);
                    WriteBuffer(w, "seed", state.SenderChainKey.Seed);
                    w.WriteEndObject();

                    w.WriteStartObject("senderSigningKey");
                    WriteBuffer(w, "public", state.SenderSigningKey.Public);
                    WriteBuffer(w, "private", state.SenderSigningKey.Private);
                    w.WriteEndObject();

                    w.WriteStartArray("senderMessageKeys");
                    foreach (var key in state.SenderMessages)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("iteration", key.Iteration);
                        WriteBuffer(w, "seed", key.Seed);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();

                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            return ms.ToArray();
        }

        private static void WriteBuffer(Utf8JsonWriter w, string name, byte[]? bytes)
        {
            w.WriteStartObject(name);
            w.WriteString("type", "Buffer");
            w.WriteStartArray("data");
            if (bytes != null)
                foreach (var b in bytes) w.WriteNumberValue(b);
            w.WriteEndArray();
            w.WriteEndObject();
        }

        /// <summary>Reads the Baileys form (and the legacy C# form).</summary>
        internal static SenderKeyRecord Deserialize(ReadOnlySpan<byte> utf8Json)
        {
            var reader = new Utf8JsonReader(utf8Json);
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            JsonElement states;
            if (root.ValueKind == JsonValueKind.Array)
            {
                states = root;
            }
            else if (root.ValueKind == JsonValueKind.Object && TryGet(root, out states, "senderKeys") && states.ValueKind == JsonValueKind.Array)
            {
                // legacy C# shape
            }
            else
            {
                throw new JsonException("A sender-key record must be a JSON array of states.");
            }

            var record = new SenderKeyRecord();
            foreach (var s in states.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid sender key state.");
                var state = new SenderKeyState();
                if (TryGet(s, out var id, "senderKeyId") && id.TryGetUInt32(out var idValue)) state.SenderKeyId = idValue;

                state.SenderChainKey = new SenderChainKeyStructure { Seed = [] };
                if (TryGet(s, out var chain, "senderChainKey") && chain.ValueKind == JsonValueKind.Object)
                {
                    if (TryGet(chain, out var it, "iteration") && it.TryGetUInt32(out var itValue)) state.SenderChainKey.Iteration = itValue;
                    state.SenderChainKey.Seed = ReadBuffer(chain, "seed") ?? [];
                }

                state.SenderSigningKey = new SenderSigningKeyStructure();
                if (TryGet(s, out var signing, "senderSigningKey") && signing.ValueKind == JsonValueKind.Object)
                {
                    state.SenderSigningKey.Public = ReadBuffer(signing, "public")!;
                    var priv = ReadBuffer(signing, "private");
                    state.SenderSigningKey.Private = priv is { Length: > 0 } ? priv : null!;
                }

                if ((TryGet(s, out var keys, "senderMessageKeys") || TryGet(s, out keys, "senderMessage")) && keys.ValueKind == JsonValueKind.Array)
                {
                    foreach (var k in keys.EnumerateArray())
                    {
                        if (!TryGet(k, out var kIt, "iteration") || !kIt.TryGetUInt32(out var kItValue)) throw new JsonException("Invalid sender message key.");
                        state.SenderMessages.Add(new SenderMessageKeyStructure(kItValue, ReadBuffer(k, "seed") ?? []));
                    }
                }
                record.SenderKeys.Add(state);
            }
            return record;
        }

        public static SenderKeyRecord Deserialize(byte[] utf8Json) => Deserialize(new ReadOnlySpan<byte>(utf8Json));

        // case-insensitive property lookup (legacy files used PascalCase for some members)
        private static bool TryGet(JsonElement obj, out JsonElement value, string name)
        {
            if (obj.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in obj.EnumerateObject())
                {
                    if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = p.Value;
                        return value.ValueKind != JsonValueKind.Null;
                    }
                }
            }
            value = default;
            return false;
        }

        private static byte[]? ReadBuffer(JsonElement obj, string name)
        {
            if (!TryGet(obj, out var e, name)) return null;
            return BufferJson.TryReadBytes(e, out var bytes) ? bytes : throw new JsonException($"Invalid {name}.");
        }
    }
}
