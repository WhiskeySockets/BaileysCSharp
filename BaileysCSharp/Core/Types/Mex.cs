using System.Text.Json;
using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Types
{
    /// <summary>Baileys <c>XWAPaths</c>: the key of the response <c>data</c> object that holds the result of a MEX query.</summary>
    public static class XWAPaths
    {
        public const string xwa2_newsletter_create = "xwa2_newsletter_create";
        public const string xwa2_newsletter_subscribers = "xwa2_newsletter_subscribers";
        public const string xwa2_newsletter_view = "xwa2_newsletter_view";
        public const string xwa2_newsletter_metadata = "xwa2_newsletter";
        public const string xwa2_newsletter_admin_count = "xwa2_newsletter_admin";
        public const string xwa2_newsletter_mute_v2 = "xwa2_newsletter_mute_v2";
        public const string xwa2_newsletter_unmute_v2 = "xwa2_newsletter_unmute_v2";
        public const string xwa2_newsletter_follow = "xwa2_newsletter_follow";
        public const string xwa2_newsletter_unfollow = "xwa2_newsletter_unfollow";
        public const string xwa2_newsletter_join_v2 = "xwa2_newsletter_join_v2";
        public const string xwa2_newsletter_leave_v2 = "xwa2_newsletter_leave_v2";
        public const string xwa2_newsletter_change_owner = "xwa2_newsletter_change_owner";
        public const string xwa2_newsletter_demote = "xwa2_newsletter_demote";
        public const string xwa2_newsletter_delete_v2 = "xwa2_newsletter_delete_v2";
        public const string xwa2_fetch_account_reachout_timelock = "xwa2_fetch_account_reachout_timelock";
        public const string xwa2_message_capping_info = "xwa2_message_capping_info";
        public const string xwa2_group_update_property = "xwa2_group_update_property";
        public const string xwa_product_catalog_get_product_catalog = "xwa_product_catalog_get_product_catalog";
        public const string xwa_product_catalog_get_collections = "xwa_product_catalog_get_collections";
    }

    /// <summary>
    /// Baileys <c>QueryIds</c> (v7). The newsletter methods of <c>NewsletterSocket</c> use these ids; the reachout timelock
    /// and message capping ids are used by the generic MEX code.
    /// </summary>
    public static class QueryIds
    {
        public const string CREATE = "8823471724422422";
        public const string UPDATE_METADATA = "24250201037901610";
        public const string METADATA = "6563316087068696";
        public const string SUBSCRIBERS = "9783111038412085";
        public const string FOLLOW = "24404358912487870";
        public const string UNFOLLOW = "9767147403369991";
        public const string MUTE = "29766401636284406";
        public const string UNMUTE = "9864994326891137";
        public const string ADMIN_COUNT = "7130823597031706";
        public const string CHANGE_OWNER = "7341777602580933";
        public const string DEMOTE = "6551828931592903";
        public const string DELETE = "30062808666639665";
        public const string REACHOUT_TIMELOCK = "23983697327930364";
        public const string MESSAGE_CAPPING_INFO = "24503548349331633";
        /// <summary>WAWebMexUpdateGroupPropertyJobMutation.</summary>
        public const string GROUP_UPDATE_PROPERTY = "9418211574894172";
        /// <summary>WAWebQueryCatalogQuery.</summary>
        public const string CATALOG = "29516483177936279";
        /// <summary>WAWebQueryProductCollectionsQuery.</summary>
        public const string CATALOG_COLLECTIONS = "29398139243143451";
    }

    /// <summary>Baileys <c>ReachoutTimelockEnforcementType</c> (a string enum on the wire).</summary>
    public static class ReachoutTimelockEnforcementType
    {
        public const string BIZ_COMMERCE_VIOLATION_ALCOHOL = "BIZ_COMMERCE_VIOLATION_ALCOHOL";
        public const string BIZ_COMMERCE_VIOLATION_ADULT = "BIZ_COMMERCE_VIOLATION_ADULT";
        public const string BIZ_COMMERCE_VIOLATION_ANIMALS = "BIZ_COMMERCE_VIOLATION_ANIMALS";
        public const string BIZ_COMMERCE_VIOLATION_BODY_PARTS_FLUIDS = "BIZ_COMMERCE_VIOLATION_BODY_PARTS_FLUIDS";
        public const string BIZ_COMMERCE_VIOLATION_DATING = "BIZ_COMMERCE_VIOLATION_DATING";
        public const string BIZ_COMMERCE_VIOLATION_DIGITAL_SERVICES_PRODUCTS = "BIZ_COMMERCE_VIOLATION_DIGITAL_SERVICES_PRODUCTS";
        public const string BIZ_COMMERCE_VIOLATION_DRUGS = "BIZ_COMMERCE_VIOLATION_DRUGS";
        public const string BIZ_COMMERCE_VIOLATION_DRUGS_ONLY_OTC = "BIZ_COMMERCE_VIOLATION_DRUGS_ONLY_OTC";
        public const string BIZ_COMMERCE_VIOLATION_GAMBLING = "BIZ_COMMERCE_VIOLATION_GAMBLING";
        public const string BIZ_COMMERCE_VIOLATION_HEALTHCARE = "BIZ_COMMERCE_VIOLATION_HEALTHCARE";
        public const string BIZ_COMMERCE_VIOLATION_REAL_FAKE_CURRENCY = "BIZ_COMMERCE_VIOLATION_REAL_FAKE_CURRENCY";
        public const string BIZ_COMMERCE_VIOLATION_SUPPLEMENTS = "BIZ_COMMERCE_VIOLATION_SUPPLEMENTS";
        public const string BIZ_COMMERCE_VIOLATION_TOBACCO = "BIZ_COMMERCE_VIOLATION_TOBACCO";
        public const string BIZ_COMMERCE_VIOLATION_VIOLENT_CONTENT = "BIZ_COMMERCE_VIOLATION_VIOLENT_CONTENT";
        public const string BIZ_COMMERCE_VIOLATION_WEAPONS = "BIZ_COMMERCE_VIOLATION_WEAPONS";
        public const string BIZ_QUALITY = "BIZ_QUALITY";
        /// <summary>This means there is no restriction.</summary>
        public const string DEFAULT = "DEFAULT";
        public const string WEB_COMPANION_ONLY = "WEB_COMPANION_ONLY";

        private static readonly HashSet<string> All = new(StringComparer.Ordinal)
        {
            BIZ_COMMERCE_VIOLATION_ALCOHOL, BIZ_COMMERCE_VIOLATION_ADULT, BIZ_COMMERCE_VIOLATION_ANIMALS,
            BIZ_COMMERCE_VIOLATION_BODY_PARTS_FLUIDS, BIZ_COMMERCE_VIOLATION_DATING, BIZ_COMMERCE_VIOLATION_DIGITAL_SERVICES_PRODUCTS,
            BIZ_COMMERCE_VIOLATION_DRUGS, BIZ_COMMERCE_VIOLATION_DRUGS_ONLY_OTC, BIZ_COMMERCE_VIOLATION_GAMBLING,
            BIZ_COMMERCE_VIOLATION_HEALTHCARE, BIZ_COMMERCE_VIOLATION_REAL_FAKE_CURRENCY, BIZ_COMMERCE_VIOLATION_SUPPLEMENTS,
            BIZ_COMMERCE_VIOLATION_TOBACCO, BIZ_COMMERCE_VIOLATION_VIOLENT_CONTENT, BIZ_COMMERCE_VIOLATION_WEAPONS,
            BIZ_QUALITY, DEFAULT, WEB_COMPANION_ONLY,
        };

        /// <summary>Baileys <c>isValidEnforcementType</c>.</summary>
        public static bool IsValid(string? value) => value != null && All.Contains(value);
    }

    /// <summary>Baileys <c>ReachoutTimelockState</c>: while active, WhatsApp prevents outgoing messages and calls.</summary>
    public sealed class ReachoutTimelockState
    {
        public bool? IsActive { get; set; }
        public DateTimeOffset? TimeEnforcementEnds { get; set; }
        /// <summary>One of <see cref="ReachoutTimelockEnforcementType"/>.</summary>
        public string? EnforcementType { get; set; }
    }

    /// <summary>Baileys <c>NewChatMessageCappingStatusType</c>.</summary>
    public static class NewChatMessageCappingStatusType
    {
        public const string NONE = "NONE";
        public const string FIRST_WARNING = "FIRST_WARNING";
        public const string SECOND_WARNING = "SECOND_WARNING";
        public const string CAPPED = "CAPPED";
    }

    /// <summary>Baileys <c>NewChatMessageCappingMVStatusType</c>.</summary>
    public static class NewChatMessageCappingMVStatusType
    {
        public const string NOT_ELIGIBLE = "NOT_ELIGIBLE";
        public const string NOT_ACTIVE = "NOT_ACTIVE";
        public const string ACTIVE = "ACTIVE";
        public const string ACTIVE_UPGRADE_AVAILABLE = "ACTIVE_UPGRADE_AVAILABLE";
    }

    /// <summary>Baileys <c>NewChatMessageCappingOTEStatusType</c>.</summary>
    public static class NewChatMessageCappingOTEStatusType
    {
        public const string NOT_ELIGIBLE = "NOT_ELIGIBLE";
        public const string ELIGIBLE = "ELIGIBLE";
        public const string ACTIVE_IN_CURRENT_CYCLE = "ACTIVE_IN_CURRENT_CYCLE";
        public const string EXHAUSTED = "EXHAUSTED";
    }

    /// <summary>Baileys <c>NewChatMessageCapInfo</c>: the account's new-chat message quota. Status members are the wire strings.</summary>
    public sealed class NewChatMessageCapInfo
    {
        [JsonPropertyName("total_quota")] public long? TotalQuota { get; set; }
        [JsonPropertyName("used_quota")] public long? UsedQuota { get; set; }
        [JsonPropertyName("cycle_start_timestamp")] public string? CycleStartTimestamp { get; set; }
        [JsonPropertyName("cycle_end_timestamp")] public string? CycleEndTimestamp { get; set; }
        [JsonPropertyName("server_sent_timestamp")] public string? ServerSentTimestamp { get; set; }
        /// <summary>See <see cref="NewChatMessageCappingOTEStatusType"/>.</summary>
        [JsonPropertyName("ote_status")] public string? OteStatus { get; set; }
        /// <summary>See <see cref="NewChatMessageCappingMVStatusType"/>.</summary>
        [JsonPropertyName("mv_status")] public string? MvStatus { get; set; }
        /// <summary>See <see cref="NewChatMessageCappingStatusType"/>.</summary>
        [JsonPropertyName("capping_status")] public string? CappingStatus { get; set; }
    }

    /// <summary>Result object of the <c>xwa2_fetch_account_reachout_timelock</c> query.</summary>
    internal sealed class ReachoutTimelockFetchResult
    {
        [JsonPropertyName("is_active")] public bool? IsActive { get; set; }
        [JsonPropertyName("time_enforcement_ends")] public JsonElement? TimeEnforcementEnds { get; set; }
        [JsonPropertyName("enforcement_type")] public string? EnforcementType { get; set; }

        /// <summary>Baileys <c>fetchAccountReachoutTimelock</c> result mapping: an end time of <c>0</c> (or none) means no end.</summary>
        public static ReachoutTimelockState ToState(ReachoutTimelockFetchResult? result)
        {
            var ends = MexValues.TryParseSeconds(result?.TimeEnforcementEnds, out var seconds) && seconds != 0
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : (DateTimeOffset?)null;
            return new ReachoutTimelockState
            {
                IsActive = result?.IsActive == true,
                TimeEnforcementEnds = ends,
                EnforcementType = result?.EnforcementType ?? ReachoutTimelockEnforcementType.DEFAULT,
            };
        }
    }

    internal static class MexValues
    {
        /// <summary>Baileys <c>parseInt(value, 10)</c> of a JSON string or number (the server sends epoch seconds as a string).</summary>
        public static bool TryParseSeconds(JsonElement? value, out long seconds)
        {
            seconds = 0;
            if (value is not { } v) return false;
            return v.ValueKind switch
            {
                JsonValueKind.Number => v.TryGetInt64(out seconds),
                JsonValueKind.String => long.TryParse(v.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out seconds),
                _ => false,
            };
        }
    }
}
