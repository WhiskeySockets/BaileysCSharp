using BaileysCSharp.Core.WABinary;
using Proto;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Port of the stanza side of Baileys <c>Utils/interactive-messages.ts</c>: the <c>&lt;biz&gt;</c> child WhatsApp requires on an
    /// outgoing buttons, list or interactive message. The message builders are a later part.
    /// </summary>
    public static partial class InteractiveMessageUtil
    {
        /// <summary>The <c>&lt;biz&gt;</c> flow name that accepts any button set on the receiving side.</summary>
        public const string MixedNativeFlow = "mixed";

        /// <summary>Native flow name for a button name, as WA Web maps it (<c>getNativeFlowNameByButtonName</c>).</summary>
        public static readonly IReadOnlyDictionary<string, string> ButtonNameToNativeFlow = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["offer_payment_account"] = "offer_payment_account",
            ["review_and_pay"] = "order_details",
            ["payment_info"] = "payment_info",
            ["br_payment_state"] = "br_payment_state",
            ["review_order"] = "order_status",
            ["order_status"] = "order_status",
            ["payment_status"] = "payment_status",
            ["payment_method"] = "payment_method",
            ["open_webview"] = "message_with_link",
            ["message_with_link_status"] = "message_with_link_status",
            ["cta_url"] = "cta_url",
            ["cta_call"] = "cta_call",
            ["quick_reply"] = "quick_reply",
            ["catalog_message"] = "catalog_message",
            ["cta_catalog"] = "cta_catalog",
            ["cta_copy"] = "cta_copy",
            ["galaxy_message"] = "galaxy_message",
            ["payment_reminder"] = "payment_reminder",
            ["booking_confirmation"] = "booking_confirmation",
            ["booking_status"] = "booking_confirmation",
            ["call_permission_request"] = "call_permission_request",
            ["payment_request"] = "payment_request",
            ["api_signup"] = "api_signup",
            ["inapp_signup"] = "inapp_signup",
            ["cta_app"] = "cta_app",
            ["form_message"] = "form_message",
        };

        private static string NativeFlowByButtonName(string? name)
            => !string.IsNullOrEmpty(name) && ButtonNameToNativeFlow.TryGetValue(name, out var flow) ? flow : MixedNativeFlow;

        /// <summary>
        /// Native flow name WA Web derives from a message (<c>getBizNativeFlowName</c>): the flow of the first native flow button, or
        /// <c>mixed</c> for an interactive message without buttons. Buttons WA Web does not know map to <c>mixed</c>.
        /// </summary>
        public static string? GetNativeFlowName(Message? content)
        {
            var interactive = content?.InteractiveMessage;
            var buttons = interactive?.NativeFlowMessage?.Buttons;
            if (buttons is { Count: > 0 })
            {
                return NativeFlowByButtonName(buttons[0].Name);
            }

            var legacyButtons = content?.ButtonsMessage?.Buttons;
            if (legacyButtons is { Count: 1 } && !string.IsNullOrEmpty(legacyButtons[0].NativeFlowInfo?.Name))
            {
                return NativeFlowByButtonName(legacyButtons[0].NativeFlowInfo.Name);
            }

            if (interactive != null && interactive.ShopStorefrontMessage == null)
            {
                return MixedNativeFlow;
            }

            return null;
        }

        /// <summary>The wrappers the upstream <c>unwrap</c> looks through (up to 5 levels).</summary>
        internal static Message? Unwrap(Message? content)
        {
            for (var i = 0; i < 5 && content != null; i++)
            {
                var inner = content.EphemeralMessage?.Message
                    ?? content.ViewOnceMessage?.Message
                    ?? content.ViewOnceMessageV2?.Message
                    ?? content.ViewOnceMessageV2Extension?.Message
                    ?? content.DocumentWithCaptionMessage?.Message
                    ?? content.DeviceSentMessage?.Message;
                if (inner == null)
                {
                    break;
                }

                content = inner;
            }

            return content;
        }

        /// <summary>
        /// The <c>&lt;biz&gt;</c> child WhatsApp requires on an outgoing buttons, list or interactive message (Baileys
        /// <c>getBizNodeForMessage</c>). Receivers drop a list or buttons message without it, and ignore native flow buttons whose flow name
        /// does not match it. Returns null for every other message.
        /// </summary>
        public static BinaryNode? GetBizNodeForMessage(Message? message)
        {
            var content = Unwrap(message);
            if (content == null)
            {
                return null;
            }

            if (content.ListMessage != null)
            {
                var type = content.ListMessage.ListType == Message.Types.ListMessage.Types.ListType.ProductList ? "product_list" : "single_select";
                var list = new BinaryNode("list");
                list.attrs["type"] = type;
                list.attrs["v"] = "2";
                return new BinaryNode("biz", new[] { list });
            }

            var nativeFlowName = GetNativeFlowName(content);
            if (nativeFlowName != null)
            {
                var nativeFlow = new BinaryNode("native_flow");
                nativeFlow.attrs["name"] = nativeFlowName;
                var interactive = new BinaryNode("interactive", new[] { nativeFlow });
                interactive.attrs["type"] = "native_flow";
                interactive.attrs["v"] = "1";
                return new BinaryNode("biz", new[] { interactive });
            }

            if (content.ButtonsMessage != null)
            {
                return new BinaryNode("biz", new[] { new BinaryNode("buttons") });
            }

            return null;
        }
    }
}
