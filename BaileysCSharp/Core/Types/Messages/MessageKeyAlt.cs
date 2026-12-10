namespace Proto
{
    /// <summary>
    /// Baileys' <c>WAMessageKey</c> carries extra, non-wire fields next to the protobuf ones (<c>remoteJidAlt</c>, <c>participantAlt</c>,
    /// <c>addressingMode</c>, usernames). They are plain properties here: not part of the protobuf encoding, not copied by <c>Clone()</c>.
    /// </summary>
    public partial class MessageKey
    {
        /// <summary>The other address (PN or LID) of <see cref="RemoteJid"/> in a 1:1 chat, when the stanza carried it.</summary>
        public string? RemoteJidAlt { get; set; }

        /// <summary>The other address (PN or LID) of <see cref="Participant"/> in a group, when the stanza carried it.</summary>
        public string? ParticipantAlt { get; set; }

        /// <summary><c>lid</c> or <c>pn</c>: how the sender is addressed in the stanza.</summary>
        public string? AddressingMode { get; set; }

        public string? RemoteJidUsername { get; set; }

        public string? ParticipantUsername { get; set; }

        /// <summary>Baileys <c>server_id</c>: the server id of a newsletter (channel) message.</summary>
        public string? ServerId { get; set; }

        /// <summary><see cref="Clone"/> plus the non-wire fields it does not copy.</summary>
        public MessageKey CloneWithExtras()
        {
            var clone = Clone();
            clone.RemoteJidAlt = RemoteJidAlt;
            clone.ParticipantAlt = ParticipantAlt;
            clone.AddressingMode = AddressingMode;
            clone.RemoteJidUsername = RemoteJidUsername;
            clone.ParticipantUsername = ParticipantUsername;
            clone.ServerId = ServerId;
            return clone;
        }
    }
}
