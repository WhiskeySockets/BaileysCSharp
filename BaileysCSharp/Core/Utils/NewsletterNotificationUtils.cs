using System.Globalization;
using System.Text;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.WABinary;
using Proto;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Baileys <c>handleNewsletterNotification</c> (messages-recv.ts): the legacy <c>newsletter</c> notification children.</summary>
    public static class NewsletterNotificationUtils
    {
        public static async Task HandleAsync(BinaryNode node, EventEmitter ev, Func<WebMessageInfo, MessageEventType, Task> upsertMessage, DefaultLogger? logger)
        {
            var from = node.getattr("from") ?? "";
            var author = node.getattr("participant") ?? "";

            foreach (var child in GetAllBinaryNodeChildren(node))
            {
                logger?.Debug(new { from, child = child.tag }, "got newsletter notification");

                switch (child.tag)
                {
                    case "reaction":
                        ev.Emit(BaileysEvents.NewsletterReaction, new NewsletterReaction(from, child.getattr("message_id") ?? "", GetBinaryNodeChildString(child, "reaction"), 1, null));
                        break;

                    case "view":
                        ev.Emit(BaileysEvents.NewsletterView, new NewsletterView(from, child.getattr("message_id") ?? "", ParseCount(child.content)));
                        break;

                    case "participant":
                        ev.Emit(BaileysEvents.NewsletterParticipantsUpdate, new NewsletterParticipantsUpdate(from, author, child.getattr("jid") ?? "", child.getattr("role") ?? "", child.getattr("action") ?? ""));
                        break;

                    case "update":
                        {
                            var settingsNode = GetBinaryNodeChild(child, "settings");
                            if (settingsNode != null)
                            {
                                var update = new Dictionary<string, string>();
                                var nameNode = GetBinaryNodeChild(settingsNode, "name");
                                if (nameNode?.content != null) update["name"] = ContentToString(nameNode.content);
                                var descriptionNode = GetBinaryNodeChild(settingsNode, "description");
                                if (descriptionNode?.content != null) update["description"] = ContentToString(descriptionNode.content);

                                ev.Emit(BaileysEvents.NewsletterSettingsUpdate, new NewsletterSettingsUpdate(from, update));
                            }
                        }
                        break;

                    case "message":
                        {
                            var plaintextNode = GetBinaryNodeChild(child, "plaintext");
                            if (plaintextNode?.content != null)
                            {
                                try
                                {
                                    var bytes = plaintextNode.content as byte[] ?? Encoding.Latin1.GetBytes(plaintextNode.content.ToString() ?? "");
                                    var message = Message.Parser.ParseFrom(bytes);
                                    var full = new WebMessageInfo
                                    {
                                        Key = new MessageKey
                                        {
                                            RemoteJid = from,
                                            Id = child.getattr("message_id") ?? child.getattr("server_id") ?? "",
                                            FromMe = false, // TODO: is this really true though (upstream)
                                        },
                                        Message = message,
                                    };
                                    if (ulong.TryParse(child.getattr("t"), NumberStyles.None, CultureInfo.InvariantCulture, out var t)) full.MessageTimestamp = t;
                                    await upsertMessage(full, MessageEventType.Append).ConfigureAwait(false);
                                    logger?.Debug("Processed plaintext newsletter message");
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    logger?.Error(new { ex.Message }, "Failed to decode plaintext newsletter message");
                                }
                            }
                        }
                        break;

                    default:
                        logger?.Warn(new { child = child.tag }, "Unknown newsletter notification child");
                        break;
                }
            }
        }

        /// <summary>Baileys <c>parseInt(child.content?.toString() || '0', 10)</c>.</summary>
        private static int ParseCount(object? content)
        {
            var text = content == null ? "" : ContentToString(content);
            var end = 0;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            return end > 0 && int.TryParse(text.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        }

        private static string ContentToString(object content) => content switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => content.ToString() ?? "",
        };
    }
}
