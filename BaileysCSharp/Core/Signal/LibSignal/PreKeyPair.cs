using LiteDB;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    [FolderPrefix("pre-key")]
    public class PreKeyPair : KeyPair
    {
        public PreKeyPair(uint id, KeyPair? key)
        {
            KeyId = id;
            Public = key.Public;
            Private = key.Private;
        }

        public PreKeyPair()
        {
            
        }

        [BsonId]
        public uint KeyId { get; set; }
    }
}
