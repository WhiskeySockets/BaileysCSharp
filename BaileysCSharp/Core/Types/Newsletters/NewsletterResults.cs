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


    public class NewsletterActionResult
    {
        [JsonPropertyName("data")]
        public CreateNewsletterData Data { get; set; }
    }

    public class CreateNewsletterData
    {
        [JsonPropertyName("xwa2_newsletter_create")]
        public NewsletterMetaData Xwa2NewsletterCreate { get; set; }
    }

    public class QueryNewsletterData
    {
        [JsonPropertyName("xwa2_newsletter")]
        public NewsletterMetaData Xwa2Newsletter { get; set; }
    }


    public class QueryNewsletterResult
    {
        [JsonPropertyName("data")]
        public QueryNewsletterData Data { get; set; }
    }



    public class NewsletterAdminCountData
    {
        [JsonPropertyName("xwa2_newsletter_admin")]
        public Xwa2NewsletterAdmin Xwa2NewsletterAdmin { get; set; }
    }

    public class NewsletterAdminCountResult
    {
        [JsonPropertyName("data")]
        public NewsletterAdminCountData Data { get; set; }
    }

    public class Xwa2NewsletterAdmin
    {
        [JsonPropertyName("admin_count")]
        public int AdminCount { get; set; }

        [JsonPropertyName("id")]
        public string Id { get; set; }
    }
}

namespace BaileysCSharp.Core.Types.Newsletters
{
    /// <summary>Baileys <c>{ subscribers: number }</c> result of <c>newsletterSubscribers</c>.</summary>
    public record NewsletterSubscribersResult(int Subscribers);
}
