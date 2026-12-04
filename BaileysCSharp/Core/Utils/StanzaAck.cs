using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>NACK reason codes we send to the server (Baileys <c>NACK_REASONS</c>, client to server).</summary>
    public static class NackReasons
    {
        public const int SenderReachoutTimelocked = 463;
        public const int ParsingError = 487;
        public const int UnrecognizedStanza = 488;
        public const int UnrecognizedStanzaClass = 489;
        public const int UnrecognizedStanzaType = 490;
        public const int InvalidProtobuf = 491;
        public const int InvalidHostedCompanionStanza = 493;
        public const int MissingMessageSecret = 495;
        public const int SignalErrorOldCounter = 496;
        public const int MessageDeletedOnPeer = 499;
        public const int UnhandledError = 500;
        public const int UnsupportedAdminRevoke = 550;
        public const int UnsupportedLIDGroup = 551;
        public const int DBOperationFailed = 552;
    }

    /// <summary>Server-side error codes in ack stanzas (Baileys <c>SERVER_ERROR_CODES</c>, server to client).</summary>
    public static class ServerErrorCodes
    {
        /// <summary>1:1 message missing privacy token (tctoken); usually an account restriction.</summary>
        public const string MessageAccountRestriction = "463";
        /// <summary>Stanza validation failure (SMAX_INVALID), likely a stale device session.</summary>
        public const string SmaxInvalid = "479";
    }

    public static class StanzaAck
    {
        /// <summary>
        /// Port of Baileys <c>buildAckStanza</c> (pure): <c>id</c>, <c>to = from</c>, <c>class = tag</c>, optional <c>error</c>,
        /// <c>participant</c>, <c>recipient</c>, <c>type</c> (whenever present) and, for message stanzas, <c>from = meId</c>.
        /// </summary>
        public static BinaryNode Build(BinaryNode node, int? errorCode = null, string? meId = null)
        {
            var attrs = node.attrs ?? new Dictionary<string, string>();
            var stanza = new BinaryNode("ack");
            attrs.TryGetValue("id", out var id);
            attrs.TryGetValue("from", out var from);
            if (id != null) stanza.attrs["id"] = id;
            if (from != null) stanza.attrs["to"] = from;
            stanza.attrs["class"] = node.tag;

            if (errorCode is > 0)
            {
                stanza.attrs["error"] = errorCode.Value.ToString();
            }
            if (attrs.TryGetValue("participant", out var participant) && !string.IsNullOrEmpty(participant))
            {
                stanza.attrs["participant"] = participant;
            }
            if (attrs.TryGetValue("recipient", out var recipient) && !string.IsNullOrEmpty(recipient))
            {
                stanza.attrs["recipient"] = recipient;
            }
            // WA Web always includes type when present
            if (attrs.TryGetValue("type", out var type) && !string.IsNullOrEmpty(type))
            {
                stanza.attrs["type"] = type;
            }
            // WA Web includes `from` for every message-class ack
            if (node.tag == "message" && !string.IsNullOrEmpty(meId))
            {
                stanza.attrs["from"] = meId;
            }
            return stanza;
        }
    }
}
