using static Proto.Message.Types;

namespace BaileysCSharp.Core.Types.Sending.NonMedia
{
    public class LocationMessageContent : AnyMessageContent
    {
        public LocationMessage Location { get; set; }
    }
}
