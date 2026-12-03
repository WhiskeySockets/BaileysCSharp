

using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Auth
{
    public class AccountSettings
    {
        [JsonPropertyName("unarchiveChats")]
        public bool UnarchiveChats { get; set; }


        [JsonPropertyName("defaultDisappearingMode")]
        public DisappearingMode DefaultDisappearingMode { get; set; }
    }


    public class MessagingHistory
    {

    }
}
