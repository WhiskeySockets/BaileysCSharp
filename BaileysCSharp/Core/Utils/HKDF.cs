using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Crypto.Agreement;
using Google.Protobuf;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using System.Security.Cryptography;
using System.Text;
using BaileysCSharp.Core.Signal.LibSignal;
//using Sodium;

namespace BaileysCSharp.Core.Utils
{


    public class HKDF
    {
        public static byte[] Extract(byte[] salt, byte[] inputKeyMaterial)
        {
            using (var hmac = new HMACSHA256(salt))
            {
                return hmac.ComputeHash(inputKeyMaterial);
            }
        }

        public static byte[] Expand(byte[] prk, byte[] info, int outputLength)
        {
            int iterations = (int)Math.Ceiling(outputLength / (double)prk.Length);
            byte[] t = new byte[0];
            byte[] okm = new byte[0];

            using (var hmac = new HMACSHA256(prk))
            {
                for (int i = 0; i < iterations; i++)
                {
                    byte[] input = new byte[t.Length + info.Length + 1];
                    Buffer.BlockCopy(t, 0, input, 0, t.Length);
                    Buffer.BlockCopy(info, 0, input, t.Length, info.Length);
                    input[input.Length - 1] = (byte)(i + 1);

                    t = hmac.ComputeHash(input);
                    okm = Concatenate(okm, t);
                }
            }

            return okm;
        }

        private static byte[] Concatenate(byte[] arr1, byte[] arr2)
        {
            byte[] newArr = new byte[arr1.Length + arr2.Length];
            Buffer.BlockCopy(arr1, 0, newArr, 0, arr1.Length);
            Buffer.BlockCopy(arr2, 0, newArr, arr1.Length, arr2.Length);
            return newArr;
        }
    }
}
