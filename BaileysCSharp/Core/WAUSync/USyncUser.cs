namespace BaileysCSharp.Core.WAUSync
{
    /// <summary>Baileys <c>USyncUser</c>: one entry of a usync query list.</summary>
    public sealed class USyncUser
    {
        public string? Id { get; set; }
        public string? Lid { get; set; }
        public string? Phone { get; set; }
        public string? Username { get; set; }
        public string? UsernameKey { get; set; }
        public string? Type { get; set; }
        public string? PersonaId { get; set; }

        public USyncUser WithId(string id) { Id = id; return this; }
        public USyncUser WithLid(string lid) { Lid = lid; return this; }
        public USyncUser WithPhone(string phone) { Phone = phone; return this; }
        public USyncUser WithUsername(string username) { Username = username; return this; }
        public USyncUser WithUsernameKey(string usernameKey) { UsernameKey = usernameKey; return this; }
        public USyncUser WithType(string type) { Type = type; return this; }
        public USyncUser WithPersonaId(string personaId) { PersonaId = personaId; return this; }
    }
}
