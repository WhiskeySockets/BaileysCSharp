namespace BaileysCSharp.Core.Types.Sending.Interfaces
{
    public interface IMessageGenerationOptionsFromContent : IMiscMessageGenerationOptions
    {
        public string UserJid { get; set; }
    }
}
