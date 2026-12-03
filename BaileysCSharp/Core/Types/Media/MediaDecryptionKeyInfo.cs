using BaileysCSharp.Core.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BaileysCSharp.Core.Types.Media
{
    public class MediaDecryptionKeyInfo
    {
        public byte[] IV { get; set; }
        public byte[] CipherKey { get; set; }
        public byte[] MacKey { get; set; }


        public override string ToString()
        {
            return $"IV: {IV.ToBase64()}\nCipherKey: {CipherKey.ToBase64()}\nMacKey: {MacKey.ToBase64()}";
        }
    }
}
