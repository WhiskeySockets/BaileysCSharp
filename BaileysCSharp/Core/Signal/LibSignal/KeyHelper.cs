using System.Security.Cryptography;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    public static class KeyHelper
    {
        public static byte[] RandomBytes(int size)
        {
            return RandomNumberGenerator.GetBytes(size);
        }

        /// <summary>14-bit registration id (0x3fff mask over a 16-bit random value), never zero.</summary>
        public static int GenerateRegistrationId()
        {
            while (true)
            {
                var buffer = RandomBytes(2);
                var id = (buffer[0] | (buffer[1] << 8)) & 0x3fff;
                if (id != 0)
                    return id;
            }
        }

        public static byte[] GenerateSenderKey()
        {
            return RandomBytes(32);
        }

        /// <summary>Random sender key id in [1, 2^31 - 1), like keyhelper.generateSenderKeyId (but never 0).</summary>
        public static uint GenerateSenderKeyId()
        {
            return (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        }

        public static KeyPair GenerateSenderSigningKey()
        {
            return Curve.GenerateKeyPair();
        }
    }
}
