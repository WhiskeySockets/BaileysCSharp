using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Types.Newsletters
{
    /// <summary>A reaction tally of a fetched newsletter message (<c>&lt;reaction code count/&gt;</c>).</summary>
    public record NewsletterFetchedReaction(string Code, int Count);

    /// <summary>One <c>&lt;message&gt;</c> of a newsletter <c>&lt;messages&gt;</c> response.</summary>
    public class FetchedNewsletterMessage
    {
        public string? Id { get; set; }
        public string? ServerId { get; set; }
        public string? Type { get; set; }
        /// <summary>Unix timestamp in seconds (<c>t</c>).</summary>
        public long? Timestamp { get; set; }
        public bool IsSender { get; set; }
        public List<NewsletterFetchedReaction> Reactions { get; set; } = [];
        /// <summary>The <c>&lt;plaintext&gt;</c> child decoded as a <see cref="Proto.Message"/>; null when absent or not decodable.</summary>
        public Proto.Message? Message { get; set; }
    }

    public static class NewsletterFetchParser
    {
        /// <summary>
        /// Parses the response of <c>NewsletterFetchMessages</c> (<c>&lt;iq&gt;&lt;messages&gt;&lt;message .../&gt;...</c>) the way Baileys'
        /// <c>parseFetchedNewsletterMessage</c> does: attributes id / server_id / type / t / is_sender, <c>reactions</c> and the protobuf <c>plaintext</c>.
        /// </summary>
        public static List<FetchedNewsletterMessage> ParseFetchedMessages(BinaryNode? result)
        {
            var list = new List<FetchedNewsletterMessage>();
            var messages = result == null ? null : (result.tag == "messages" ? result : GetBinaryNodeChild(result, "messages"));
            if (messages == null) return list;
            foreach (var node in GetBinaryNodeChildren(messages, "message"))
                list.Add(ParseMessage(node));
            return list;
        }

        public static FetchedNewsletterMessage ParseMessage(BinaryNode node)
        {
            var msg = new FetchedNewsletterMessage
            {
                Id = node.getattr("id"),
                ServerId = node.getattr("server_id"),
                Type = node.getattr("type"),
                IsSender = node.getattr("is_sender") == "true",
            };
            if (long.TryParse(node.getattr("t"), out var t)) msg.Timestamp = t;

            var reactions = GetBinaryNodeChild(node, "reactions");
            if (reactions != null)
            {
                foreach (var r in GetBinaryNodeChildren(reactions, "reaction"))
                {
                    int.TryParse(r.getattr("count"), out var count);
                    msg.Reactions.Add(new NewsletterFetchedReaction(r.getattr("code") ?? "", count));
                }
            }

            var plaintext = GetBinaryNodeChild(node, "plaintext")?.content;
            byte[]? bytes = plaintext switch
            {
                byte[] b => b,
                string s => System.Text.Encoding.Latin1.GetBytes(s),
                _ => null,
            };
            if (bytes is { Length: > 0 })
            {
                try { msg.Message = Proto.Message.Parser.ParseFrom(bytes); }
                catch (InvalidProtocolBufferException) { msg.Message = null; }
            }
            return msg;
        }
    }
}
