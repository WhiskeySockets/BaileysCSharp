using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.WABinary.Constants;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Blocklist stanzas and notifications (Baileys chats.ts <c>fetchBlocklist</c>/<c>updateBlockStatus</c>, messages-recv.ts <c>account_sync</c> blocklist).</summary>
    public static class BlocklistUtils
    {
        /// <summary>Baileys <c>fetchBlocklist</c> request.</summary>
        public static BinaryNode BuildFetchBlocklistNode() => new("iq")
        {
            attrs = { ["xmlns"] = "blocklist", ["to"] = S_WHATSAPP_NET, ["type"] = "get" },
        };

        /// <summary>Baileys <c>fetchBlocklist</c> result mapping: the <c>jid</c> of every <c>list/item</c>.</summary>
        public static List<string> ParseBlocklist(BinaryNode result)
        {
            var listNode = GetBinaryNodeChild(result, "list");
            return GetBinaryNodeChildren(listNode, "item").Select(n => n.getattr("jid")!).ToList();
        }

        /// <summary>
        /// Baileys <c>updateBlockStatus</c> request. The block list is keyed by LID: a PN is mapped to its LID (required), and blocking also
        /// sends the PN as <c>pn_jid</c> (a LID is mapped to its PN for that, required too). Throws <see cref="Boom"/> (400) when a mapping is missing.
        /// </summary>
        public static async Task<BinaryNode> BuildUpdateBlockStatusNodeAsync(string jid, string action, Func<string, Task<string?>> getLidForPn, Func<string, Task<string?>> getPnForLid)
        {
            if (action != "block" && action != "unblock") throw new ArgumentException("action must be block or unblock", nameof(action));

            var normalizedJid = JidUtils.JidNormalizedUser(jid);
            string lid;
            string? pnJid = null;

            if (JidUtils.IsLidUser(normalizedJid) || JidUtils.IsHostedLidUser(normalizedJid))
            {
                lid = normalizedJid;
                if (action == "block")
                {
                    var pn = await getPnForLid(normalizedJid).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(pn)) throw new Boom($"Unable to resolve PN JID for LID: {jid}", new BoomData(400));
                    pnJid = JidUtils.JidNormalizedUser(pn);
                }
            }
            else if (JidUtils.IsPnUser(normalizedJid) || JidUtils.IsHostedPnUser(normalizedJid))
            {
                var mapped = await getLidForPn(normalizedJid).ConfigureAwait(false);
                if (string.IsNullOrEmpty(mapped)) throw new Boom($"Unable to resolve LID for PN JID: {jid}", new BoomData(400));
                lid = mapped;
                if (action == "block") pnJid = JidUtils.JidNormalizedUser(normalizedJid);
            }
            else
            {
                throw new Boom($"Invalid jid: {jid}", new BoomData(400));
            }

            var item = new BinaryNode("item") { attrs = { ["action"] = action, ["jid"] = lid } };
            if (action == "block")
            {
                if (string.IsNullOrEmpty(pnJid)) throw new Boom($"pn_jid required for block: {jid}", new BoomData(400));
                item.attrs["pn_jid"] = pnJid;
            }

            return new BinaryNode("iq")
            {
                attrs = { ["xmlns"] = "blocklist", ["to"] = S_WHATSAPP_NET, ["type"] = "set" },
                content = new[] { item },
            };
        }

        /// <summary>
        /// Baileys <c>account_sync</c> blocklist notification: one <c>blocklist.update</c> per item (<c>add</c> for action=block, else <c>remove</c>).
        /// </summary>
        public static void EmitBlocklistNotification(BinaryNode blocklistNode, EventEmitter ev)
        {
            foreach (var item in GetBinaryNodeChildren(blocklistNode, "item"))
            {
                var type = item.getattr("action") == "block" ? "add" : "remove";
                ev.Emit(BaileysEvents.BlocklistUpdate, new BlocklistUpdate([item.getattr("jid")!], type));
            }
        }
    }
}
