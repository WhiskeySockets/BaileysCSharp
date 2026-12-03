namespace BaileysCSharp.Core.Types.Sending
{



    public interface INewsletterMessageContent
    {
    }

    public class NewsletterTextMessage : INewsletterMessageContent 
    {    
        public string Text { get; set; }
    }
}
