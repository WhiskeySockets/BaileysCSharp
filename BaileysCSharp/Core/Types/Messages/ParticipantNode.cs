using Proto;
using System.Diagnostics.CodeAnalysis;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.MessageUtil;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.WABinary.Constants;
using static BaileysCSharp.Core.Utils.ValidateConnectionUtil;
using static BaileysCSharp.Core.Utils.SignalUtils;
using System.Collections.Generic;
using Google.Protobuf;
using BaileysCSharp.Core.Signal.LibSignal;
using Org.BouncyCastle.Asn1.X509;

namespace BaileysCSharp.Core.Types.Messages
{
    public class ParticipantNode
    {
        public BinaryNode[] Nodes { get; set; }
        public bool ShouldIncludeDeviceIdentity { get; set; }

        /// <summary>Recipients that could not be encrypted for and got no node (Baileys <c>failures</c>); empty when every recipient succeeded.</summary>
        public IReadOnlyList<(string Jid, Exception Cause)> Failures { get; set; } = [];
    }
}
