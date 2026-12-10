﻿using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Signal.LibSignal;

namespace BaileysCSharp.Core.Utils
{
    public static class JidUtils
    {
        /// <summary>Baileys <c>WAJIDDomains</c>.</summary>
        public static class Domains
        {
            public const int Whatsapp = 0;
            public const int Lid = 1;
            public const int Hosted = 128;
            public const int HostedLid = 129;
        }

        /// <summary>Baileys <c>getServerFromDomainType</c>.</summary>
        public static string GetServerFromDomainType(string initialServer, int? domainType)
        {
            return domainType switch
            {
                Domains.Lid => "lid",
                Domains.Hosted => "hosted",
                Domains.HostedLid => "hosted.lid",
                _ => initialServer
            };
        }

        /// <summary>
        /// Baileys <c>jidDecode</c>: <c>user[_agent][:device]@server</c>. The domain type comes from the server (lid, hosted, hosted.lid) and
        /// otherwise from the legacy <c>_agent</c> suffix (0 when absent).
        /// </summary>
        public static FullJid? JidDecode(string? jid)
        {
            if (string.IsNullOrEmpty(jid))
                return null;

            var sepIndex = jid.IndexOf('@');
            if (sepIndex < 0)
                return null;

            var server = jid.Substring(sepIndex + 1);
            var userCombined = jid.Substring(0, sepIndex);

            var userAgentDevice = userCombined.Split(':');
            var userAgent = userAgentDevice[0].Split('_');
            var agent = userAgent.Length > 1 ? userAgent[1] : "";

            var domainType = server switch
            {
                "lid" => Domains.Lid,
                "hosted" => Domains.Hosted,
                "hosted.lid" => Domains.HostedLid,
                _ => agent.Length > 0 && int.TryParse(agent, out var parsedAgent) ? parsedAgent : Domains.Whatsapp
            };

            var result = new FullJid
            {
                Server = server,
                User = userAgent[0],
                DomainType = domainType
            };

            if (userAgentDevice.Length > 1 && uint.TryParse(userAgentDevice[1], out var device))
            {
                result.Device = device;
            }

            return result;
        }


        /// <summary>Baileys <c>jidNormalizedUser</c>: drops agent and device; the legacy <c>c.us</c> server becomes <c>s.whatsapp.net</c>.</summary>
        public static string JidNormalizedUser(string? jid)
        {
            var result = JidDecode(jid);
            if (result == null)
                return "";
            return JidEncode(result.User, result.Server == "c.us" ? "s.whatsapp.net" : result.Server);
        }

        public static string JidEncode(string user, string server, uint? device = null, int? agent = null)
        {
            if (device == 0)
                device = null;
            return $"{user ?? ""}{(agent is > 0 ? $"_{agent}" : "")}{(device != null ? $":{device}" : "")}@{server}";
        }

        /// <summary>Baileys <c>transferDevice</c>: <paramref name="toJid"/>'s user and server with the device of <paramref name="fromJid"/>.</summary>
        public static string TransferDevice(string fromJid, string toJid)
        {
            var device = JidDecode(fromJid)?.Device ?? 0;
            var to = JidDecode(toJid) ?? throw new ArgumentException($"Invalid jid: {toJid}", nameof(toJid));
            return JidEncode(to.User, to.Server, device);
        }


        public static string JidToSignalSenderKeyName(string group, string user)
        {
            var addr = new ProtocolAddress(user);
            return $"{group}::{addr.Name}::{addr.DeviceID}"; // Baileys SenderKeyName: {groupId}::{senderId}::{deviceId}
        }


        public static bool AreJidsSameUser(string? id1, string? id2)
        {
            return JidDecode(id1)?.User == JidDecode(id2)?.User;
        }

        public static bool IsJidUser(string id)
        {
            return id.EndsWith("@s.whatsapp.net");
        }

        /// <summary>Baileys <c>isPnUser</c> (same as <see cref="IsJidUser"/>).</summary>
        public static bool IsPnUser(string? id)
        {
            return id != null && id.EndsWith("@s.whatsapp.net");
        }

        public static bool IsLidUser(string id)
        {
            return id.EndsWith("@lid");
        }

        /// <summary>Baileys <c>isHostedPnUser</c>.</summary>
        public static bool IsHostedPnUser(string? id)
        {
            return id != null && id.EndsWith("@hosted");
        }

        /// <summary>Baileys <c>isHostedLidUser</c>.</summary>
        public static bool IsHostedLidUser(string? id)
        {
            return id != null && id.EndsWith("@hosted.lid");
        }

        public static bool IsBroadcast(string id)
        {
            return id.EndsWith("@broadcast");
        }

        /// <summary>Baileys <c>isJidMetaAI</c>: a Meta AI bot jid (<c>@bot</c>).</summary>
        public static bool IsJidMetaAI(string? id)
        {
            return id != null && id.EndsWith("@bot");
        }

        public static bool IsJidStatusBroadcast(string? id)
        {
            return id == "status@broadcast";
        }

        public static bool IsJidNewsletter(string? id)
        {
            return id != null && id.EndsWith("@newsletter");
        }

        public static bool IsJidGroup(string? id)
        {
            return id != null && id.EndsWith("@g.us");
        }

    }

}
