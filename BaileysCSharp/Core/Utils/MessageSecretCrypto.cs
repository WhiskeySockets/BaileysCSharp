using System.Security.Cryptography;
using System.Text;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>The literal WA Web feeds into the HKDF info for each addon kind (Baileys <c>AddonUseCase</c>).</summary>
    public static class AddonUseCases
    {
        public const string PollVote = "Poll Vote";
        public const string EncReaction = "Enc Reaction";
        public const string EncComment = "Enc Comment";
        public const string EventResponse = "Event Response";
        public const string EventEdit = "Event Edit";
        public const string PollEdit = "Poll Edit";
        public const string PollAddOption = "Poll Add Option";
        public const string MessageEdit = "Message Edit";
    }

    /// <summary>The parent author and addon author as they enter the key derivation.</summary>
    public readonly record struct AddonJidPair(string OriginalSender, string AddonSender);

    /// <summary>One candidate for a Meta AI bot reply: the id of the message, its target's sender and the bot.</summary>
    public readonly record struct BotMessageCandidate(string MsgId, string TargetSender, string BotJid);

    /// <summary>A decrypted payload and the index of the candidate that authenticated.</summary>
    public readonly record struct CandidateDecryptResult(byte[] Plaintext, int Index);

    /// <summary>
    /// Baileys <c>message-secret-crypto.ts</c> (the <c>node:crypto</c> path): byte-level HKDF-SHA256 (32 zero bytes as salt) and AES-256-GCM
    /// for every <c>WAUseCaseSecret</c> addon and for Meta AI bot replies. Output is checked against Baileys' known-answer vectors.
    /// </summary>
    public static class MessageSecretCrypto
    {
        public const int GcmIvLength = 12;
        public const int GcmTagLength = 16;
        public const int MessageSecretLength = 32;
        private const string BotMessageInfo = "Bot Message";

        // Only these two bind `stanzaId \0 addonSender` as AAD (WAWebAddonEncryption)
        private static string AddonAad(string useCase, string stanzaId, string addonSender)
            => useCase is AddonUseCases.PollVote or AddonUseCases.EventResponse ? $"{stanzaId}\u0000{addonSender}" : "";

        private static void AssertSecret(byte[] secret)
        {
            if (secret.Length != MessageSecretLength)
                throw new ArgumentException($"invalid messageSecret size: expected {MessageSecretLength}, got {secret.Length}");
        }

        private static void AssertEnvelope(byte[] iv, byte[] payload)
        {
            if (iv.Length != GcmIvLength) throw new ArgumentException($"invalid IV size: expected {GcmIvLength}, got {iv.Length}");
            if (payload.Length < GcmTagLength) throw new ArgumentException($"encrypted payload too short: need at least {GcmTagLength} bytes, got {payload.Length}");
        }

        private static byte[] Hkdf32(byte[] ikm, string info) => CryptoUtils.HKDF(ikm, 32, new byte[32], Encoding.UTF8.GetBytes(info));

        public static byte[] DeriveAddonKey(byte[] messageSecret, string stanzaId, string originalSender, string addonSender, string useCase)
        {
            AssertSecret(messageSecret);
            return Hkdf32(messageSecret, stanzaId + originalSender + addonSender + useCase);
        }

        /// <summary>Encrypts an addon payload; the result is ciphertext followed by the 16-byte tag.</summary>
        public static byte[] EncryptAddon(byte[] plaintext, byte[] messageSecret, byte[] iv, string stanzaId, AddonJidPair pair, string useCase)
        {
            if (iv.Length != GcmIvLength) throw new ArgumentException($"invalid IV size: expected {GcmIvLength}, got {iv.Length}");
            var key = DeriveAddonKey(messageSecret, stanzaId, pair.OriginalSender, pair.AddonSender, useCase);
            return CryptoUtils.EncryptAESGCM(plaintext, key, iv, Encoding.UTF8.GetBytes(AddonAad(useCase, stanzaId, pair.AddonSender)));
        }

        /// <summary>Tries each pair in order and returns the first that authenticates; throws when none does.</summary>
        public static CandidateDecryptResult DecryptAddon(byte[] encPayload, byte[] iv, byte[] messageSecret, string stanzaId, IReadOnlyList<AddonJidPair> candidates, string useCase)
        {
            AssertEnvelope(iv, encPayload);
            AssertSecret(messageSecret);
            if (candidates.Count == 0) throw new ArgumentException("no JID candidates supplied");
            for (var index = 0; index < candidates.Count; index++)
            {
                var (originalSender, addonSender) = candidates[index];
                var key = DeriveAddonKey(messageSecret, stanzaId, originalSender, addonSender, useCase);
                try
                {
                    return new CandidateDecryptResult(CryptoUtils.DecryptAESGCM(encPayload, key, iv, Encoding.UTF8.GetBytes(AddonAad(useCase, stanzaId, addonSender))), index);
                }
                catch (CryptographicException)
                {
                    // wrong JID pair for this payload, try the next one
                }
            }

            throw new CryptographicException("GCM tag verification failed");
        }

        public static byte[] DeriveBotMessageKey(byte[] messageSecret, BotMessageCandidate candidate)
        {
            AssertSecret(messageSecret);
            return Hkdf32(Hkdf32(messageSecret, BotMessageInfo), candidate.MsgId + candidate.TargetSender + candidate.BotJid);
        }

        public static byte[] EncryptBotMessage(byte[] plaintext, byte[] messageSecret, byte[] iv, BotMessageCandidate candidate)
        {
            if (iv.Length != GcmIvLength) throw new ArgumentException($"invalid IV size: expected {GcmIvLength}, got {iv.Length}");
            var key = DeriveBotMessageKey(messageSecret, candidate);
            return CryptoUtils.EncryptAESGCM(plaintext, key, iv, Encoding.UTF8.GetBytes($"{candidate.MsgId}\u0000{candidate.BotJid}"));
        }

        /// <summary>Tries each candidate in order and returns the first that authenticates; throws when none does.</summary>
        public static CandidateDecryptResult DecryptBotMessage(byte[] encPayload, byte[] iv, byte[] messageSecret, IReadOnlyList<BotMessageCandidate> candidates)
        {
            AssertEnvelope(iv, encPayload);
            AssertSecret(messageSecret);
            if (candidates.Count == 0) throw new ArgumentException("no JID candidates supplied");
            for (var index = 0; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                var key = DeriveBotMessageKey(messageSecret, candidate);
                try
                {
                    return new CandidateDecryptResult(CryptoUtils.DecryptAESGCM(encPayload, key, iv, Encoding.UTF8.GetBytes($"{candidate.MsgId}\u0000{candidate.BotJid}")), index);
                }
                catch (CryptographicException)
                {
                    // wrong id or JID for this payload, try the next one
                }
            }

            throw new CryptographicException("GCM tag verification failed");
        }
    }
}
