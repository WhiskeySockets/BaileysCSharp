using System.Text;
using System.Text.Json;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>
    /// Baileys <c>handleMexNotification</c> and friends (messages-recv.ts): notifications of type <c>mex</c> carry a GraphQL payload.
    /// Reachout timelock and message capping updates become <c>connection.update</c> / <c>message-capping.update</c>; the newsletter operations
    /// (still sent in the older <c>mex</c> child structure) become the <c>newsletter-*</c> and <c>lid-mapping.update</c> events.
    /// </summary>
    internal sealed class MexNotificationHandler
    {
        /// <summary>WA Web defaults the end of a timelock to now + 60 s when the server omits it.</summary>
        public static readonly TimeSpan DefaultTimelockDuration = TimeSpan.FromSeconds(60);

        private static readonly JsonSerializerOptions JsonOptions = new() { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString };

        private readonly IEventEmitter _ev;
        private readonly ILogger _logger;
        private readonly TimeProvider _time;
        private readonly Func<IReadOnlyList<LidMapping>, Task> _storeLidMappings;

        public MexNotificationHandler(IEventEmitter ev, ILogger logger, TimeProvider time, Func<IReadOnlyList<LidMapping>, Task> storeLidMappings)
        {
            _ev = ev;
            _logger = logger;
            _time = time;
            _storeLidMappings = storeLidMappings;
        }

        public async Task HandleAsync(BinaryNode node)
        {
            var updateNode = GetBinaryNodeChild(node, "update");

            if (updateNode != null)
            {
                var opName = updateNode.getattr("op_name");
                if (string.IsNullOrEmpty(opName))
                {
                    _logger.Warn(new { node = node.ToString() }, "mex notification missing op_name, fallback to legacy");
                    await HandleLegacyMexNewsletterNotificationAsync(node).ConfigureAwait(false);
                    return;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(ContentToBytes(updateNode.content) ?? throw new InvalidOperationException("mex notification has no content"));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    _logger.Error(new { ex.Message, opName }, "failed to parse mex notification JSON");
                    return;
                }

                using (document)
                {
                    var response = document.RootElement;
                    if (response.ValueKind == JsonValueKind.Object
                        && response.TryGetProperty("errors", out var errors)
                        && errors.ValueKind == JsonValueKind.Array
                        && errors.GetArrayLength() > 0)
                    {
                        _logger.Warn(new { errors = errors.ToString(), opName }, "mex notification has GQL errors");
                        return;
                    }

                    if (response.ValueKind != JsonValueKind.Object
                        || !response.TryGetProperty("data", out var data)
                        || data.ValueKind != JsonValueKind.Object)
                    {
                        _logger.Warn(new { opName }, "mex notification has null data");
                        return;
                    }

                    _logger.Debug(new { opName }, "processing mex notification");

                    switch (opName)
                    {
                        case "NotificationUserReachoutTimelockUpdate":
                            HandleReachoutTimelockNotification(data);
                            break;

                        case "MessageCappingInfoNotification":
                            HandleMessageCappingNotification(data);
                            break;

                        // newsletter ops still use the legacy <mex> child structure
                        case "NotificationNewsletterUpdate":
                        case "NotificationLinkedProfilesUpdates":
                        case "NotificationNewsletterAdminPromote":
                        case "NotificationNewsletterAdminDemote":
                        case "NotificationNewsletterUserSettingChange":
                        case "NotificationNewsletterJoin":
                        case "NotificationNewsletterLeave":
                        case "NotificationNewsletterStateChange":
                        case "NotificationNewsletterAdminMetadataUpdate":
                        case "NotificationNewsletterOwnerUpdate":
                        case "NotificationNewsletterAdminInviteRevoke":
                        case "NotificationNewsletterWamoSubStatusChange":
                        case "NotificationNewsletterBlockUser":
                        case "NotificationNewsletterPaidPartnership":
                        case "NotificationNewsletterMilestone":
                        case "NewsletterResponseStateUpdate":
                            await HandleLegacyMexNewsletterNotificationAsync(node).ConfigureAwait(false);
                            break;

                        default:
                            _logger.Debug(new { opName }, "unhandled mex notification");
                            break;
                    }
                }

                return;
            }

            await HandleLegacyMexNewsletterNotificationAsync(node).ConfigureAwait(false);
        }

        private void HandleReachoutTimelockNotification(JsonElement data)
        {
            if (!data.TryGetProperty("xwa2_notify_account_reachout_timelock", out var payload) || !IsTruthy(payload))
            {
                _logger.Warn("reachout timelock notification missing payload");
                return;
            }

            var isActive = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("is_active", out var active) && IsTruthy(active);
            if (!isActive)
            {
                _logger.Info("reachout timelock restriction lifted");
                _ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate
                {
                    ReachoutTimeLock = new ReachoutTimelockState { IsActive = false, EnforcementType = ReachoutTimelockEnforcementType.DEFAULT },
                });
                return;
            }

            var endsElement = payload.TryGetProperty("time_enforcement_ends", out var ends) && IsTruthy(ends) ? ends : (JsonElement?)null;
            var timeEnforcementEnds = endsElement != null && MexValues.TryParseSeconds(endsElement, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : _time.GetUtcNow() + DefaultTimelockDuration;

            var type = payload.TryGetProperty("enforcement_type", out var enforcement) && enforcement.ValueKind == JsonValueKind.String ? enforcement.GetString() : null;
            var enforcementType = ReachoutTimelockEnforcementType.IsValid(type) ? type! : ReachoutTimelockEnforcementType.DEFAULT;

            _logger.Info(new { enforcementType, timeEnforcementEnds }, "reachout timelock restriction set");

            _ev.Emit(BaileysEvents.ConnectionUpdate, new ConnectionUpdate
            {
                ReachoutTimeLock = new ReachoutTimelockState { IsActive = true, TimeEnforcementEnds = timeEnforcementEnds, EnforcementType = enforcementType },
            });
        }

        private void HandleMessageCappingNotification(JsonElement data)
        {
            if (!data.TryGetProperty("xwa2_notify_new_chat_messages_capping_info_update", out var payload) || !IsTruthy(payload))
            {
                _logger.Warn("message capping notification missing payload");
                return;
            }

            var info = payload.Deserialize<NewChatMessageCapInfo>(JsonOptions) ?? new NewChatMessageCapInfo();
            _logger.Info(new { payload = payload.ToString() }, "received message capping update");
            _ev.Emit(BaileysEvents.MessageCappingUpdate, new MessageCappingUpdate(info));
        }

        private async Task HandleLegacyMexNewsletterNotificationAsync(BinaryNode node)
        {
            var mexNode = GetBinaryNodeChild(node, "mex");
            var updateNode = mexNode?.content != null
                ? null
                : GetBinaryNodeChild(node, "update") ?? GetAllBinaryNodeChildren(node).FirstOrDefault();
            var payloadNode = mexNode?.content != null ? mexNode : updateNode;
            if (payloadNode?.content == null)
            {
                _logger.Warn(new { node = node.ToString() }, "invalid mex newsletter notification");
                return;
            }

            if (payloadNode.content is BinaryNode[])
            {
                _logger.Warn(new { payloadNode = payloadNode.ToString() }, "invalid mex newsletter notification payload format");
                return;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(ContentToBytes(payloadNode.content)!);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                _logger.Error(new { ex.Message, node = node.ToString() }, "failed to parse mex newsletter notification");
                return;
            }

            using (document)
            {
                var data = document.RootElement;

                var operation = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("operation", out var op) && op.ValueKind == JsonValueKind.String && op.GetString() is { Length: > 0 } o
                    ? o
                    : payloadNode.getattr("op_name");

                List<JsonElement>? updates = null;
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("updates", out var updatesElement) && IsTruthy(updatesElement))
                {
                    if (updatesElement.ValueKind == JsonValueKind.Array)
                    {
                        updates = updatesElement.EnumerateArray().ToList();
                    }
                }
                else if (data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object
                    && inner.TryGetProperty("xwa2_notify_linked_profiles", out var linkedProfiles) && IsTruthy(linkedProfiles))
                {
                    updates = [linkedProfiles];
                }

                if (updates == null || string.IsNullOrEmpty(operation))
                {
                    _logger.Warn(new { data = data.ToString() }, "invalid mex newsletter notification content");
                    return;
                }

                _logger.Info(new { operation }, "got mex newsletter notification");

                switch (operation)
                {
                    case "NotificationNewsletterUpdate":
                        foreach (var update in updates)
                        {
                            if (StringProperty(update, "jid") is { Length: > 0 } jid
                                && update.ValueKind == JsonValueKind.Object
                                && update.TryGetProperty("settings", out var settings)
                                && settings.ValueKind == JsonValueKind.Object
                                && settings.EnumerateObject().Any())
                            {
                                _ev.Emit(BaileysEvents.NewsletterSettingsUpdate, new NewsletterSettingsUpdate(jid, settings.Clone()));
                            }
                        }

                        break;

                    case "NotificationNewsletterAdminPromote":
                        foreach (var update in updates)
                        {
                            if (StringProperty(update, "jid") is { Length: > 0 } jid && StringProperty(update, "user") is { Length: > 0 } user)
                            {
                                _ev.Emit(BaileysEvents.NewsletterParticipantsUpdate, new NewsletterParticipantsUpdate(jid, node.getattr("from") ?? "", user, "ADMIN", "promote"));
                            }
                        }

                        break;

                    case "NotificationLinkedProfilesUpdates":
                        foreach (var update in updates)
                        {
                            var lid = StringProperty(update, "jid");
                            var mappings = new List<LidMapping>();
                            if (update.ValueKind == JsonValueKind.Object
                                && update.TryGetProperty("added_profiles", out var added)
                                && added.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var profile in added.EnumerateArray())
                                {
                                    var pn = profile.ValueKind == JsonValueKind.String
                                        ? profile.GetString()
                                        : StringProperty(profile, "pn") ?? StringProperty(profile, "jid");
                                    if (!string.IsNullOrEmpty(lid) && !string.IsNullOrEmpty(pn))
                                    {
                                        var mapping = new LidMapping(pn, lid);
                                        _ev.Emit(BaileysEvents.LidMappingUpdate, mapping);
                                        mappings.Add(mapping);
                                    }
                                }
                            }

                            await _storeLidMappings(mappings).ConfigureAwait(false);
                        }

                        break;

                    default:
                        _logger.Info(new { operation, data = data.ToString() }, "unhandled mex newsletter notification");
                        break;
                }
            }
        }

        private static byte[]? ContentToBytes(object? content) => content switch
        {
            byte[] bytes => bytes,
            // Baileys Buffer.from(content, 'binary'): one byte per char
            string s => Encoding.Latin1.GetBytes(s),
            _ => null,
        };

        private static string? StringProperty(JsonElement element, string name)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        /// <summary>JavaScript truthiness of a JSON value.</summary>
        private static bool IsTruthy(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
            JsonValueKind.String => value.GetString()!.Length > 0,
            JsonValueKind.Number => value.TryGetDouble(out var d) && d != 0,
            _ => true,
        };
    }
}
