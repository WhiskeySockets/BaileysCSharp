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
    public interface INewsletterInputParams
    {

    }
    public interface INewsletterVariable
    {

    }
    public class WMexQuery
    {
        [JsonPropertyName("variables")]
        public INewsletterVariable Variables { get; set; }
    }

    public class NewsletterQueryInput : INewsletterInputParams
    {

        [JsonPropertyName("key")]
        public string Key { get; set; }

        [JsonPropertyName("type")]
        public string Type { get; set; }

        [JsonPropertyName("view_role")]
        public string ViewRole { get; set; }
    }

    public class CreateNewsletterInput : INewsletterInputParams
    {
        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("description")]
        public string Description { get; set; }
    }

    public class NewsletterRecommendedInput : INewsletterInputParams
    {
        //For Query
        [JsonPropertyName("limit")]
        public int Limit { get; set; }

        [JsonPropertyName("country_codes")]
        public List<string> CountryCodes { get; set; }
    }



    public class NewsletterUpdateParamType
    {
        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("description")]
        public string Description { get; set; }


        [JsonPropertyName("settings")]
        public NewsletterSettings Settings { get; set; }
    }

    public class NewsletterSettings
    {
        [JsonPropertyName("reaction_codes")]
        public NewsletterReactionMode ReactionMode { get; set; }
    }


    public class NewsletterVariable : INewsletterVariable
    {
        [JsonPropertyName("input")]
        public INewsletterInputParams Input { get; set; }

        [JsonPropertyName("updates")]
        public NewsletterUpdateParamType Updates { get; set; }

        [JsonPropertyName("newsletter_id")]
        public string NewsletterID { get; set; }
    }

    public class NewsletterMetadataVariable: INewsletterVariable
    {
        [JsonPropertyName("input")]
        public INewsletterInputParams Input { get; set; }

        [JsonPropertyName("fetch_viewer_metadata")]
        public bool FetchViewerMetadata { get; set; }

        [JsonPropertyName("fetch_full_image")]
        public bool FetchFullImage { get; set; }

        [JsonPropertyName("fetch_creation_time")]
        public bool FetchCreationTime { get; set; }
    }

    public class QueryChannelsParams
    {
        [JsonPropertyName("limit")]
        public int Limit { get; set; }

        [JsonPropertyName("country_codes")]
        public List<string> CountryCodes { get; set; }
    }
}
