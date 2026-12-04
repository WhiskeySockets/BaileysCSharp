using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.WAUSync.Protocols
{
    public sealed record BotProfileCommand(string? Name, string? Description);

    /// <summary>Baileys <c>BotProfileInfo</c>.</summary>
    public sealed class BotProfileInfo
    {
        public string? Jid { get; init; }
        public string? Name { get; init; }
        public string? Attributes { get; init; }
        public string? Description { get; init; }
        public string? Category { get; init; }
        public bool IsDefault { get; init; }
        public List<string> Prompts { get; init; } = new();
        public string? PersonaId { get; init; }
        public List<BotProfileCommand> Commands { get; init; } = new();
        public string? CommandsDescription { get; init; }
    }

    /// <summary>Baileys <c>USyncBotProfileProtocol</c>.</summary>
    public sealed class USyncBotProfileProtocol : IUSyncQueryProtocol
    {
        public string Name => "bot";

        public BinaryNode GetQueryElement()
        {
            var profile = new BinaryNode("profile");
            profile.attrs["v"] = "1";
            return new BinaryNode("bot", profile);
        }

        public BinaryNode? GetUserElement(USyncUser user)
        {
            var profile = new BinaryNode("profile");
            if (user.PersonaId != null) profile.attrs["persona_id"] = user.PersonaId;
            return new BinaryNode("bot", profile);
        }

        public object? Parse(BinaryNode node)
        {
            // Baileys looks for a nested <bot> here (the node it is handed is already the <bot> child); accept both shapes.
            var botNode = GetBinaryNodeChild(node, "bot") ?? node;
            var profile = GetBinaryNodeChild(botNode, "profile");
            if (profile == null)
            {
                return null;
            }

            var commandsNode = GetBinaryNodeChild(profile, "commands");
            var promptsNode = GetBinaryNodeChild(profile, "prompts");

            var commands = GetBinaryNodeChildren(commandsNode, "command")
                .Select(c => new BotProfileCommand(GetBinaryNodeChildString(c, "name"), GetBinaryNodeChildString(c, "description")))
                .ToList();
            var prompts = GetBinaryNodeChildren(promptsNode, "prompt")
                .Select(p => $"{GetBinaryNodeChildString(p, "emoji")} {GetBinaryNodeChildString(p, "text")}")
                .ToList();

            return new BotProfileInfo
            {
                IsDefault = GetBinaryNodeChild(profile, "default") != null,
                Jid = node.getattr("jid") ?? botNode.getattr("jid"),
                Name = GetBinaryNodeChildString(profile, "name"),
                Attributes = GetBinaryNodeChildString(profile, "attributes"),
                Description = GetBinaryNodeChildString(profile, "description"),
                Category = GetBinaryNodeChildString(profile, "category"),
                PersonaId = profile.getattr("persona_id"),
                CommandsDescription = commandsNode != null ? GetBinaryNodeChildString(commandsNode, "description") : null,
                Commands = commands,
                Prompts = prompts
            };
        }
    }
}
