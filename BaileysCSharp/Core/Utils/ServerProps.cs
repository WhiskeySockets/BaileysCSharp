using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.WABinary.Constants;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Protocol-relevant AB props sent by the server (Baileys serverProps).</summary>
    internal class ServerProps
    {
        public bool PrivacyTokenOn1to1 { get; set; }
        public bool ProfilePicPrivacyToken { get; set; }
        public bool LidTrustedTokenIssueToLid { get; set; }

        /// <summary>Builds the abt props IQ; hash is included only when non-empty.</summary>
        public static BinaryNode BuildPropsQuery(string? lastPropHash)
        {
            var props = new BinaryNode("props");
            props.attrs["protocol"] = "1";
            if (!string.IsNullOrEmpty(lastPropHash))
                props.attrs["hash"] = lastPropHash;

            var iq = new BinaryNode("iq");
            iq.attrs["to"] = S_WHATSAPP_NET;
            iq.attrs["xmlns"] = "abt";
            iq.attrs["type"] = "get";
            iq.content = new BinaryNode[] { props };
            return iq;
        }

        /// <summary>Applies the three flags present in <paramref name="props"/>; absent ones are left unchanged.</summary>
        public void Apply(IReadOnlyDictionary<string, string> props)
        {
            if (TryGetFlag(props, "10518", "privacy_token_sending_on_all_1_on_1_messages", out var a))
                PrivacyTokenOn1to1 = a;
            if (TryGetFlag(props, "9666", "profile_scraping_privacy_token_in_photo_iq", out var b))
                ProfilePicPrivacyToken = b;
            if (TryGetFlag(props, "14303", "lid_trusted_token_issue_to_lid", out var c))
                LidTrustedTokenIssueToLid = c;
        }

        private static bool TryGetFlag(IReadOnlyDictionary<string, string> props, string id, string name, out bool value)
        {
            if (!props.TryGetValue(id, out var raw) || raw == null)
                props.TryGetValue(name, out raw);
            value = raw == "true" || raw == "1";
            return raw != null;
        }
    }
}
