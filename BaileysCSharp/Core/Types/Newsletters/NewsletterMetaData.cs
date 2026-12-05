using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Xml.Linq;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace BaileysCSharp.Core.Types.Newsletters
{

    public class NewsletterMetaData
    {
        [JsonPropertyName("id")]
        public string Id { get; set; }

        [JsonPropertyName("state")]
        public StateMetaData State { get; set; }

        [JsonPropertyName("thread_metadata")]
        public ThreadMetadata Thread { get; set; }

        [JsonPropertyName("viewer_metadata")]
        public ViewerMetadata Viewer { get; set; }


        /// <summary>Viewer role (OWNER, ADMIN, SUBSCRIBER, GUEST); only present when the metadata was fetched with viewer metadata.</summary>
        [JsonIgnore]
        public string? Role => Viewer?.Role;

        /// <summary>Viewer mute state (ON/OFF).</summary>
        [JsonIgnore]
        public string? Mute => Viewer?.Mute;

        /// <summary>Creation time in unix seconds.</summary>
        [JsonIgnore]
        public long? CreationTime => long.TryParse(Thread?.CreationTime, out var v) ? v : null;

        /// <summary>Subscriber count (<c>thread_metadata.subscribers_count</c>).</summary>
        [JsonIgnore]
        public long? Subscribers => long.TryParse(Thread?.SubscribersCount, out var v) ? v : null;

        /// <summary>Reaction mode (<c>thread_metadata.settings.reaction_codes.value</c>).</summary>
        [JsonIgnore]
        public string? ReactionCodes => Thread?.Settings?.ReactionCodes?.Value;

        public class Description
        {
            [JsonPropertyName("id")]
            public string Id { get; set; }

            [JsonPropertyName("text")]
            public string Text { get; set; }

            [JsonPropertyName("update_time")]
            public string UpdateTime { get; set; }
        }

        public class Name
        {
            [JsonPropertyName("id")]
            public string Id { get; set; }

            [JsonPropertyName("text")]
            public string Text { get; set; }

            [JsonPropertyName("update_time")]
            public string UpdateTime { get; set; }
        }

        public class Picture
        {
            [JsonPropertyName("direct_path")]
            public string DirectPath { get; set; }

            [JsonPropertyName("id")]
            public string Id { get; set; }

            [JsonPropertyName("type")]
            public string Type { get; set; }
        }

        public class Preview
        {
            [JsonPropertyName("direct_path")]
            public string DirectPath { get; set; }

            [JsonPropertyName("id")]
            public string Id { get; set; }

            [JsonPropertyName("type")]
            public string Type { get; set; }
        }

        public class StateMetaData
        {
            [JsonPropertyName("type")]
            public string Type { get; set; }
        }

        public class ThreadMetadata
        {
            [JsonPropertyName("creation_time")]
            public string CreationTime { get; set; }

            [JsonPropertyName("description")]
            public Description Description { get; set; }

            [JsonPropertyName("handle")]
            public string? Handle { get; set; }

            [JsonPropertyName("settings")]
            public ThreadSettings? Settings { get; set; }

            [JsonPropertyName("invite")]
            public string Invite { get; set; }

            [JsonPropertyName("name")]
            public Name Name { get; set; }

            [JsonPropertyName("picture")]
            public Picture Picture { get; set; }

            [JsonPropertyName("preview")]
            public Preview Preview { get; set; }

            [JsonPropertyName("subscribers_count")]
            public string SubscribersCount { get; set; }

            [JsonPropertyName("verification")]
            public string Verification { get; set; }
        }

        public class ThreadSettings
        {
            [JsonPropertyName("reaction_codes")]
            public ReactionCodesSetting? ReactionCodes { get; set; }
        }

        public class ReactionCodesSetting
        {
            /// <summary>ALL, BASIC, NONE or BLOCKLIST.</summary>
            [JsonPropertyName("value")]
            public string? Value { get; set; }
        }

        public class ViewerMetadata
        {
            [JsonPropertyName("mute")]
            public string Mute { get; set; }

            [JsonPropertyName("role")]
            public string Role { get; set; }
        }

        public class QueryNewsletterRecommendedResult
        {
            [JsonPropertyName("data")]
            public QueryNewsletterRecommendedResultData Data { get; set; }
        }

        public class QueryNewsletterRecommendedResultData
        {
            [JsonPropertyName("xwa2_newsletters_recommended")]
            public Xwa2NewslettersRecommended Xwa2NewslettersRecommended { get; set; }
        }


        public class Xwa2NewslettersRecommended
        {
            [JsonPropertyName("page_info")]
            public PageInfo PageInfo { get; set; }

            [JsonPropertyName("result")]
            public List<NewsletterMetaData> Result { get; set; }
        }

        public class PageInfo
        {
            [JsonPropertyName("endCursor")]
            public string EndCursor { get; set; }

            [JsonPropertyName("hasNextPage")]
            public bool HasNextPage { get; set; }

            [JsonPropertyName("hasPreviousPage")]
            public bool HasPreviousPage { get; set; }

            [JsonPropertyName("startCursor")]
            public object StartCursor { get; set; }
        }
    }

    public enum NewsletterMetaDataType
    {
        INVITE,
        JID
    }
}
