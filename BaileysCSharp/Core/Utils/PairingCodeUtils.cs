using System.Security.Cryptography;
using System.Text;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Baileys <c>CompanionWebClientType</c> (<c>Utils/companion-reg-client-utils.ts</c>).</summary>
    public enum CompanionWebClientType
    {
        Unknown = 0,
        Chrome = 1,
        Edge = 2,
        Firefox = 3,
        IE = 4,
        Opera = 5,
        Safari = 6,
        Electron = 7,
        UWP = 8,
        OtherWebClient = 9,
    }

    /// <summary>The <c>companion_finish</c> stanza and the <c>advSecretKey</c> (base64) derived while building it.</summary>
    public sealed record CompanionFinish(BinaryNode Stanza, string AdvSecretKey);

    /// <summary>
    /// Pairing-code login primitives: Baileys <c>requestPairingCode</c>/<c>generatePairingKey</c> (<c>socket.ts</c>), the
    /// <c>link_code_companion_reg</c> notification handling (<c>messages-recv.ts</c>), <c>derivePairingCodeKey</c> and AES-CTR
    /// (<c>Utils/crypto.ts</c>), <c>bytesToCrockford</c> (<c>Utils/generics.ts</c>) and <c>Utils/companion-reg-client-utils.ts</c>.
    /// Everything here is pure (random bytes are injectable) so the wire shapes can be tested without a socket.
    /// </summary>
    public static class PairingCodeUtils
    {
        /// <summary>Baileys <c>CROCKFORD_CHARACTERS</c>: Crockford base32 without 0, I, O and U.</summary>
        public const string CrockfordCharacters = "123456789ABCDEFGHJKLMNPQRSTVWXYZ";

        /// <summary>Length of a pairing code.</summary>
        public const int PairingCodeLength = 8;

        /// <summary>PBKDF2 iterations of <c>derivePairingCodeKey</c> (<c>2 &lt;&lt; 16</c>).</summary>
        public const int Pbkdf2Iterations = 2 << 16;

        private static byte[] Random(int count) => RandomNumberGenerator.GetBytes(count);

        /// <summary>Baileys <c>bytesToCrockford</c>: 5 bits per character, the last partial group padded with zero bits.</summary>
        public static string BytesToCrockford(ReadOnlySpan<byte> buffer)
        {
            uint value = 0;
            var bitCount = 0;
            var sb = new StringBuilder();
            foreach (var element in buffer)
            {
                value = (value << 8) | element;
                bitCount += 8;
                while (bitCount >= 5)
                {
                    sb.Append(CrockfordCharacters[(int)((value >> (bitCount - 5)) & 31)]);
                    bitCount -= 5;
                }
            }
            if (bitCount > 0)
            {
                sb.Append(CrockfordCharacters[(int)((value << (5 - bitCount)) & 31)]);
            }
            return sb.ToString();
        }

        /// <summary>A random pairing code: Crockford encoding of 5 random bytes, always 8 characters.</summary>
        public static string GeneratePairingCode(Func<int, byte[]>? random = null) => BytesToCrockford((random ?? Random)(5));

        /// <summary>Baileys only checks the length of a custom code (exactly 8 characters); anything else throws.</summary>
        public static void ValidateCustomPairingCode(string customPairingCode)
        {
            if (customPairingCode.Length != PairingCodeLength)
            {
                throw new ArgumentException("Custom pairing code must be exactly 8 chars", nameof(customPairingCode));
            }
        }

        /// <summary>Baileys <c>derivePairingCodeKey</c>: PBKDF2-HMAC-SHA256 of the UTF-8 code, 131072 iterations, 32 bytes.</summary>
        public static byte[] DerivePairingCodeKey(string pairingCode, byte[] salt)
        {
            return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pairingCode), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        }

        /// <summary>
        /// AES-256-CTR (Baileys <code>aesEncryptCTR</code>/<code>aesDecryptCTR</code>; the operation is its own inverse). The 16-byte IV is the initial
        /// counter block, incremented as a 128-bit big-endian integer per block (as OpenSSL does). .NET has no CTR mode: the keystream is
        /// AES-ECB over the counter blocks.
        /// </summary>
        public static byte[] AesCtr(ReadOnlySpan<byte> data, byte[] key, byte[] iv)
        {
            if (key.Length != 32) throw new ArgumentException("AES-256-CTR needs a 32 byte key", nameof(key));
            if (iv.Length != 16) throw new ArgumentException("AES-CTR needs a 16 byte IV", nameof(iv));

            using var aes = Aes.Create();
            aes.Key = key;
            var counter = (byte[])iv.Clone();
            var keystream = new byte[16];
            var output = new byte[data.Length];
            for (var offset = 0; offset < data.Length; offset += 16)
            {
                aes.EncryptEcb(counter, keystream, PaddingMode.None);
                var n = Math.Min(16, data.Length - offset);
                for (var i = 0; i < n; i++)
                {
                    output[offset + i] = (byte)(data[offset + i] ^ keystream[i]);
                }
                for (var i = 15; i >= 0; i--)
                {
                    if (++counter[i] != 0) break;
                }
            }
            return output;
        }

        // ---------------------------------------------------------------- companion-reg-client-utils.ts

        /// <summary>Baileys <c>getCompanionWebClientType</c> for a browser description <c>[os, browser, version]</c>.</summary>
        public static CompanionWebClientType GetCompanionWebClientType(string[] browser)
        {
            var os = browser.Length > 0 ? browser[0] : "";
            var name = browser.Length > 1 ? browser[1] : "";
            if (name == "Desktop")
            {
                return os == "Windows" ? CompanionWebClientType.UWP : CompanionWebClientType.Electron;
            }
            return name switch
            {
                "Chrome" => CompanionWebClientType.Chrome,
                "Edge" => CompanionWebClientType.Edge,
                "Firefox" => CompanionWebClientType.Firefox,
                "IE" => CompanionWebClientType.IE,
                "Opera" => CompanionWebClientType.Opera,
                "Safari" => CompanionWebClientType.Safari,
                _ => CompanionWebClientType.OtherWebClient,
            };
        }

        /// <summary>Baileys <c>getCompanionPlatformId</c>: the numeric client type as a string.</summary>
        public static string GetCompanionPlatformId(string[] browser) => ((int)GetCompanionWebClientType(browser)).ToString();

        // ---------------------------------------------------------------- companion_hello (socket.ts requestPairingCode)

        /// <summary>Baileys <c>generatePairingKey</c>: <c>salt(32) || iv(16) || AES-CTR(ephemeral public key)</c> keyed from the pairing code.</summary>
        public static byte[] GeneratePairingKey(AuthenticationCreds creds, Func<int, byte[]>? random = null)
        {
            random ??= Random;
            var salt = random(32);
            var iv = random(16);
            var key = DerivePairingCodeKey(creds.PairingCode!, salt);
            var ciphered = AesCtr(creds.PairingEphemeralKeyPair.Public, key, iv);
            return [.. salt, .. iv, .. ciphered];
        }

        /// <summary>The <c>me</c> Baileys sets while requesting a pairing code: the phone number as a PN jid and the placeholder name <c>~</c>.</summary>
        public static ContactModel BuildPairingMe(string phoneNumber) => new()
        {
            ID = JidUtils.JidEncode(phoneNumber, "s.whatsapp.net"),
            Name = "~",
        };

        /// <summary>The <c>companion_hello</c> iq. <see cref="AuthenticationCreds.PairingCode"/> and <see cref="AuthenticationCreds.Me"/> must be set.</summary>
        public static BinaryNode BuildCompanionHello(AuthenticationCreds creds, string[] browser, string messageTag, Func<int, byte[]>? random = null)
        {
            return new BinaryNode("iq")
            {
                attrs = new Dictionary<string, string>
                {
                    ["to"] = Constants.S_WHATSAPP_NET,
                    ["type"] = "set",
                    ["id"] = messageTag,
                    ["xmlns"] = "md",
                },
                content = new[]
                {
                    new BinaryNode("link_code_companion_reg")
                    {
                        attrs = new Dictionary<string, string>
                        {
                            ["jid"] = creds.Me.ID,
                            ["stage"] = "companion_hello",
                            ["should_show_push_notification"] = "true",
                        },
                        content = new[]
                        {
                            new BinaryNode("link_code_pairing_wrapped_companion_ephemeral_pub", GeneratePairingKey(creds, random)),
                            new BinaryNode("companion_server_auth_key_pub", creds.NoiseKey.Public),
                            new BinaryNode("companion_platform_id", GetCompanionPlatformId(browser)),
                            new BinaryNode("companion_platform_display", $"{browser[1]} ({browser[0]})"),
                            new BinaryNode("link_code_pairing_nonce", "0"),
                        },
                    },
                },
            };
        }

        // ---------------------------------------------------------------- companion_finish (messages-recv.ts)

        /// <summary>Baileys <c>decipherLinkPublicKey</c>: unwraps the primary device's ephemeral public key (<c>salt(32) || iv(16) || payload(32)</c>).</summary>
        public static byte[] DecipherLinkPublicKey(string pairingCode, byte[] data)
        {
            if (data.Length < 80)
            {
                throw new Boom("Invalid wrapped primary ephemeral key", new BoomData(400));
            }
            var salt = data[..32];
            var secretKey = DerivePairingCodeKey(pairingCode, salt);
            var iv = data[32..48];
            var payload = data[48..80];
            return AesCtr(payload, secretKey, iv);
        }

        private static byte[] RequiredBuffer(BinaryNode node, string tag)
        {
            return GetBinaryNodeChildBuffer(node, tag) ?? throw new Boom("Invalid buffer", new BoomData(400));
        }

        /// <summary>
        /// Handles a <c>link_code_companion_reg</c> notification (the primary device entered our code): derives the key bundle and the new
        /// <c>advSecretKey</c> and builds the <c>companion_finish</c> iq. Does not change <paramref name="creds"/>; the caller stores
        /// <see cref="CompanionFinish.AdvSecretKey"/> and, once the iq succeeded, marks the creds registered.
        /// </summary>
        public static CompanionFinish BuildCompanionFinish(AuthenticationCreds creds, BinaryNode notification, string messageTag, Func<int, byte[]>? random = null)
        {
            random ??= Random;
            var reg = GetBinaryNodeChild(notification, "link_code_companion_reg")
                ?? throw new Boom("Missing link_code_companion_reg node", new BoomData(400));
            var pairingRef = RequiredBuffer(reg, "link_code_pairing_ref");
            var primaryIdentityPublicKey = RequiredBuffer(reg, "primary_identity_pub");
            var wrapped = RequiredBuffer(reg, "link_code_pairing_wrapped_primary_ephemeral_pub");
            if (string.IsNullOrEmpty(creds.PairingCode))
            {
                throw new Boom("No pairing code requested", new BoomData(400));
            }

            var codePairingPublicKey = DecipherLinkPublicKey(creds.PairingCode, wrapped);
            var companionSharedKey = CryptoUtils.SharedKey(creds.PairingEphemeralKeyPair.Private, codePairingPublicKey);
            var randomBytes = random(32);
            var linkCodeSalt = random(32);
            var expanded = CryptoUtils.HKDF(companionSharedKey, 32, linkCodeSalt, Encoding.UTF8.GetBytes("link_code_pairing_key_bundle_encryption_key"));
            byte[] encryptPayload = [.. creds.SignedIdentityKey.Public, .. primaryIdentityPublicKey, .. randomBytes];
            var encryptIv = random(12);
            var encrypted = CryptoUtils.EncryptAESGCM(encryptPayload, expanded, encryptIv, []);
            byte[] encryptedPayload = [.. linkCodeSalt, .. encryptIv, .. encrypted];
            var identitySharedKey = CryptoUtils.SharedKey(creds.SignedIdentityKey.Private, primaryIdentityPublicKey);
            byte[] identityPayload = [.. companionSharedKey, .. identitySharedKey, .. randomBytes];
            var advSecretKey = Convert.ToBase64String(CryptoUtils.HKDF(identityPayload, 32, [], Encoding.UTF8.GetBytes("adv_secret")));

            var stanza = new BinaryNode("iq")
            {
                attrs = new Dictionary<string, string>
                {
                    ["to"] = Constants.S_WHATSAPP_NET,
                    ["type"] = "set",
                    ["id"] = messageTag,
                    ["xmlns"] = "md",
                },
                content = new[]
                {
                    new BinaryNode("link_code_companion_reg")
                    {
                        attrs = new Dictionary<string, string>
                        {
                            ["jid"] = creds.Me.ID,
                            ["stage"] = "companion_finish",
                        },
                        content = new[]
                        {
                            new BinaryNode("link_code_pairing_wrapped_key_bundle", encryptedPayload),
                            new BinaryNode("companion_identity_public", creds.SignedIdentityKey.Public),
                            new BinaryNode("link_code_pairing_ref", pairingRef),
                        },
                    },
                },
            };
            return new CompanionFinish(stanza, advSecretKey);
        }
    }
}
