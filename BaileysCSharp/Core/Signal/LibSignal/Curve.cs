using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    /// <summary>
    /// The single curve25519 API for the signal layer, mirroring libsignal-node's curve.js.
    /// Public keys produced here are 33 bytes (0x05 type prefix + 32 byte key). Inputs accept
    /// either the 33-byte prefixed form or the bare 32-byte form, like libsignal's scrubPubKeyFormat.
    /// </summary>
    public static class Curve
    {
        public const byte KeyBundleType = 5;

        public static KeyPair GenerateKeyPair()
        {
            var generator = new X25519KeyPairGenerator();
            generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
            var pair = generator.GenerateKeyPair();
            var pub = ((X25519PublicKeyParameters)pair.Public).GetEncoded();
            var priv = ((X25519PrivateKeyParameters)pair.Private).GetEncoded();
            return new KeyPair { Public = PrefixKey(pub), Private = priv };
        }

        public static byte[] CalculateAgreement(byte[] publicKey, byte[] privateKey)
        {
            var pub = ScrubPublicKey(publicKey);
            ValidatePrivateKey(privateKey);
            // X25519 scalar decoding (RFC 7748 section 5). The raw routine expects an already clamped scalar, but
            // private keys generated elsewhere (e.g. by OpenSSL in Baileys' JS) are stored unclamped.
            var scalar = (byte[])privateKey.Clone();
            scalar[0] &= 248;
            scalar[31] &= 127;
            scalar[31] |= 64;
            // RFC 7748: the most significant bit of the u-coordinate is ignored.
            var u = (byte[])pub.Clone();
            u[31] &= 127;
            return Curve25519.GetSharedSecret(scalar, u);
        }

        public static byte[] CalculateSignature(byte[] privateKey, byte[] message)
        {
            ValidatePrivateKey(privateKey);
            ArgumentNullException.ThrowIfNull(message);
            return Curve25519.Sign(privateKey, message);
        }

        /// <summary>Returns false (never throws) for a malformed signature; throws for a malformed public key.</summary>
        public static bool VerifySignature(byte[] publicKey, byte[] message, byte[] signature)
        {
            var pub = ScrubPublicKey(publicKey);
            ArgumentNullException.ThrowIfNull(message);
            if (signature == null || signature.Length != 64)
            {
                return false;
            }
            return Curve25519.Verify(pub, message, signature);
        }

        /// <summary>Adds the 0x05 type prefix when the key is a bare 32-byte key.</summary>
        public static byte[] PrefixKey(byte[] publicKey)
        {
            if (publicKey.Length == 33)
                return publicKey;
            var result = new byte[publicKey.Length + 1];
            result[0] = KeyBundleType;
            publicKey.CopyTo(result, 1);
            return result;
        }

        private static byte[] ScrubPublicKey(byte[] publicKey)
        {
            if (publicKey == null)
                throw new ArgumentException("Invalid public key");
            if (publicKey.Length == 33 && publicKey[0] == KeyBundleType)
                return publicKey.AsSpan(1).ToArray();
            if (publicKey.Length == 32)
                return publicKey;
            throw new ArgumentException("Invalid public key");
        }

        private static void ValidatePrivateKey(byte[] privateKey)
        {
            if (privateKey == null)
                throw new ArgumentException("Undefined private key");
            if (privateKey.Length != 32)
                throw new ArgumentException($"Incorrect private key length: {privateKey.Length}");
        }
    }
}
