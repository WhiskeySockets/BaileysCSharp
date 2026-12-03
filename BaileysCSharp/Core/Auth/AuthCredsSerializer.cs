using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Utils.Json;
using Proto;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>JSON (de)serialisation of <see cref="AuthenticationCreds"/> in the Baileys <c>creds.json</c> shape (BufferJSON for byte arrays).</summary>
    public static class AuthCredsSerializer
    {
        private static readonly string[] NeverWritten = ["deviceId", "phoneId", "identityId", "backupToken", "registration", "lastAccountTypeSync"];

        public static JsonSerializerOptions Options { get; } = CreateOptions();

        private static JsonSerializerOptions CreateOptions()
        {
            var options = new JsonSerializerOptions(BufferJson.Options)
            {
                PropertyNameCaseInsensitive = true,
                TypeInfoResolver = new DefaultJsonTypeInfoResolver
                {
                    Modifiers =
                    {
                        typeInfo =>
                        {
                            if (typeInfo.Type != typeof(AuthenticationCreds)) return;
                            foreach (var property in typeInfo.Properties)
                                if (Array.IndexOf(NeverWritten, property.Name) >= 0)
                                    property.ShouldSerialize = static (_, _) => false;
                        }
                    }
                }
            };
            return options;
        }

        public static string Serialize(AuthenticationCreds? creds) => JsonSerializer.Serialize(creds, Options);

        public static byte[] SerializeToUtf8Bytes(AuthenticationCreds? creds) => JsonSerializer.SerializeToUtf8Bytes(creds, Options);

        public static AuthenticationCreds? Deserialize(string json)
            => JsonSerializer.Deserialize<AuthenticationCreds>(json.TrimStart('﻿'), Options);
    }

    /// <summary>
    /// <c>creds.me</c> as Baileys <c>Contact</c> (<c>id, lid, name, notify, verifiedName, imgUrl, status</c>); reads any property-name casing,
    /// so the PascalCase form older versions wrote (<c>ID, LID, Name, ...</c>) loads too.
    /// </summary>
    internal sealed class CredsContactConverter : JsonConverter<ContactModel>
    {
        public override ContactModel? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("creds.me must be an object.");
            var contact = new ContactModel();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String) continue;
                var value = p.Value.GetString();
                switch (p.Name.ToLowerInvariant())
                {
                    case "id": contact.ID = value!; break;
                    case "lid": contact.LID = value!; break;
                    case "name": contact.Name = value!; break;
                    case "notify": contact.Notify = value!; break;
                    case "verifiedname": contact.VerifiedName = value!; break;
                    case "imgurl": contact.ImgUrl = value; break;
                    case "status": contact.Status = value!; break;
                }
            }
            return contact;
        }

        public override void Write(Utf8JsonWriter writer, ContactModel value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            if (value.ID != null) writer.WriteString("id", value.ID);
            if (value.LID != null) writer.WriteString("lid", value.LID);
            if (value.Name != null) writer.WriteString("name", value.Name);
            if (value.Notify != null) writer.WriteString("notify", value.Notify);
            if (value.VerifiedName != null) writer.WriteString("verifiedName", value.VerifiedName);
            if (value.ImgUrl != null) writer.WriteString("imgUrl", value.ImgUrl);
            if (value.Status != null) writer.WriteString("status", value.Status);
            writer.WriteEndObject();
        }
    }

    /// <summary>
    /// Baileys <c>SignedKeyPair</c>: <c>{ keyPair: { private, public }, signature, keyId, timestampS? }</c>. Reads that shape and the
    /// flat shape older versions wrote (<c>{ private, public, Signature, KeyId }</c>); always writes the nested shape.
    /// </summary>
    internal sealed class SignedPreKeyConverter : JsonConverter<SignedPreKey>
    {
        public override SignedPreKey? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("signedPreKey must be an object.");

            var result = new SignedPreKey();
            var pairSource = root;
            if (TryGet(root, "keyPair", out var nested) && nested.ValueKind == JsonValueKind.Object) pairSource = nested;

            result.Private = ReadBytes(pairSource, "private")!;
            result.Public = ReadBytes(pairSource, "public")!;
            result.Signature = ReadBytes(root, "signature")!;
            if (TryGet(root, "keyId", out var id) && BufferJson.TryReadLong(id, out var keyId)) result.KeyId = checked((uint)keyId);
            if (TryGet(root, "timestampS", out var ts) && BufferJson.TryReadLong(ts, out var timestamp)) result.TimestampS = timestamp;
            return result;
        }

        public override void Write(Utf8JsonWriter writer, SignedPreKey value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteStartObject("keyPair");
            WriteBuffer(writer, "private", value.Private);
            WriteBuffer(writer, "public", value.Public);
            writer.WriteEndObject();
            WriteBuffer(writer, "signature", value.Signature);
            writer.WriteNumber("keyId", value.KeyId);
            if (value.TimestampS != null) writer.WriteNumber("timestampS", value.TimestampS.Value);
            writer.WriteEndObject();
        }

        private static bool TryGet(JsonElement obj, string name, out JsonElement value)
        {
            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind != JsonValueKind.Null)
                {
                    value = p.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        private static byte[]? ReadBytes(JsonElement obj, string name)
        {
            if (!TryGet(obj, name, out var e)) return null;
            return BufferJson.TryReadBytes(e, out var bytes) ? bytes : throw new JsonException($"Invalid {name}.");
        }

        private static void WriteBuffer(Utf8JsonWriter writer, string name, byte[]? bytes)
        {
            if (bytes == null) return;
            writer.WriteStartObject(name);
            writer.WriteString("type", "Buffer");
            writer.WriteString("data", Convert.ToBase64String(bytes));
            writer.WriteEndObject();
        }
    }

    /// <summary>
    /// Proto <c>MessageKey</c> as Baileys writes it (<c>{ remoteJid, fromMe, id, participant? }</c>). Reads any casing, ignoring the
    /// <c>HasXxx</c> flags the generated proto class exposed in files written by older versions.
    /// </summary>
    internal sealed class MessageKeyJsonConverter : JsonConverter<MessageKey>
    {
        public override MessageKey? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("A message key must be an object.");
            var key = new MessageKey();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                switch (p.Name.ToLowerInvariant())
                {
                    case "remotejid" when p.Value.ValueKind == JsonValueKind.String: key.RemoteJid = p.Value.GetString(); break;
                    case "fromme" when p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False: key.FromMe = p.Value.GetBoolean(); break;
                    case "id" when p.Value.ValueKind == JsonValueKind.String: key.Id = p.Value.GetString(); break;
                    case "participant" when p.Value.ValueKind == JsonValueKind.String: key.Participant = p.Value.GetString(); break;
                }
            }
            return key;
        }

        public override void Write(Utf8JsonWriter writer, MessageKey value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            if (value.HasRemoteJid) writer.WriteString("remoteJid", value.RemoteJid);
            if (value.HasFromMe) writer.WriteBoolean("fromMe", value.FromMe);
            if (value.HasId) writer.WriteString("id", value.Id);
            if (value.HasParticipant && !string.IsNullOrEmpty(value.Participant)) writer.WriteString("participant", value.Participant);
            writer.WriteEndObject();
        }
    }

    /// <summary>Unsigned 64-bit integer from a JSON number, numeric string or protobuf-JS Long object; written as a plain number.</summary>
    public sealed class LenientUInt64Converter : JsonConverter<ulong>
    {
        public override ulong Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            if (!BufferJson.TryReadLong(doc.RootElement, out var value))
                throw new JsonException($"Cannot read a 64-bit integer from a JSON {doc.RootElement.ValueKind} value.");
            return unchecked((ulong)value);
        }

        public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
    }
}
