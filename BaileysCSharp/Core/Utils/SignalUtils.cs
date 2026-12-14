using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.Utils.CryptoUtils;

namespace BaileysCSharp.Core.Utils
{
    public static class SignalUtils
    {
        private static SignedPreKey? ExtractKey(BinaryNode node)
        {
            if (node == null)
                return null;
            var key = new SignedPreKey();
            key.KeyId = GetBinaryNodeChildUInt(node, "id", 3);
            key.Public = GenerateSignalPubKey(GetBinaryNodeChildBuffer(node, "value"));
            key.Signature = GetBinaryNodeChildBuffer(node, "signature");
            return key;
        }

        /// <summary>
        /// Baileys <c>extractE2ESessionFromRetryReceipt</c>: the pre-key bundle (<c>keys</c> child) a peer attaches to a retry receipt,
        /// or null when it is absent or malformed.
        /// </summary>
        public static E2ESession? ExtractE2ESessionFromRetryReceipt(BinaryNode receipt)
        {
            var keysNode = GetBinaryNodeChild(receipt, "keys");
            if (keysNode == null) return null;

            var typeBuf = GetBinaryNodeChildBuffer(keysNode, "type");
            if (typeBuf == null || typeBuf.Length != 1 || typeBuf[0] != Constants.KEY_BUNDLE_TYPE[0]) return null;

            var identity = GetBinaryNodeChildBuffer(keysNode, "identity");
            var skey = GetBinaryNodeChild(keysNode, "skey");
            if (identity == null || identity.Length != 32 || skey == null) return null;

            if (GetBinaryNodeChildBuffer(receipt, "registration") == null) return null;
            var registrationId = GetBinaryNodeChildUInt(receipt, "registration", 4);

            var signedPubKey = GetBinaryNodeChildBuffer(skey, "value");
            var signedSig = GetBinaryNodeChildBuffer(skey, "signature");
            if (signedPubKey == null || signedPubKey.Length != 32 || signedSig == null || GetBinaryNodeChildBuffer(skey, "id") == null) return null;
            var signedKeyId = GetBinaryNodeChildUInt(skey, "id", 3);

            PreKeyPair? preKey = null;
            var preKeyNode = GetBinaryNodeChild(keysNode, "key");
            if (preKeyNode != null)
            {
                var preKeyPub = GetBinaryNodeChildBuffer(preKeyNode, "value");
                if (preKeyPub == null || preKeyPub.Length != 32 || GetBinaryNodeChildBuffer(preKeyNode, "id") == null) return null;
                preKey = new PreKeyPair { KeyId = GetBinaryNodeChildUInt(preKeyNode, "id", 3), Public = GenerateSignalPubKey(preKeyPub) };
            }

            return new E2ESession
            {
                RegistrationId = registrationId,
                IdentityKey = GenerateSignalPubKey(identity),
                SignedPreKey = new SignedPreKey { KeyId = signedKeyId, Public = GenerateSignalPubKey(signedPubKey), Signature = signedSig },
                PreKey = preKey!,
            };
        }

        public static async Task ParseAndInjectE2ESessions(BinaryNode node, SignalRepository repository)
        {
            // a <user> can carry its own <error> (e.g. a removed companion device). As WAWebFetchPrekeysJob and WAWebManageE2ESessionsJob do,
            // the other users' bundles are still injected before the first error is thrown (#3089)
            var nodes = new List<BinaryNode>();
            Exception? firstError = null;
            foreach (var user in GetBinaryNodeChildren(GetBinaryNodeChild(node, "list"), "user"))
            {
                try
                {
                    AssertNodeErrorFree(user);
                    nodes.Add(user);
                }
                catch (Exception ex)
                {
                    firstError ??= ex;
                }
            }

            foreach (var item in nodes)
            {
                var signedKey = GetBinaryNodeChild(item, "skey");
                var key = GetBinaryNodeChild(item, "key");
                var identity = GetBinaryNodeChildBuffer(item, "identity");
                var jid = item.attrs["jid"];
                var registrationId = GetBinaryNodeChildUInt(item, "registration", 4);

                await repository.InjectE2ESessionAsync(jid, new E2ESession()
                {
                    RegistrationId = registrationId,
                    IdentityKey = GenerateSignalPubKey(identity),
                    SignedPreKey = ExtractKey(signedKey),
                    PreKey = ExtractKey(key)
                }).ConfigureAwait(false);
            }

            if (firstError != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
            }
        }

        /// <summary>
        /// Baileys <c>extractDeviceJids</c> over a parsed usync result (device protocol): every device of every user except our own current
        /// device, optionally without the primary device (0), and only non-primary devices that carry a key index. Hosted (Cloud API)
        /// devices are skipped (not supported yet). Each entry carries the server of the queried id (<c>lid</c> or <c>s.whatsapp.net</c>).
        /// </summary>
        public static FullJid[] ExtractDeviceJids(IEnumerable<WAUSync.USyncQueryResultItem> result, string myJid, string? myLid, bool excludeZeroDevices)
        {
            var me = JidDecode(myJid)!;
            var myUser = me.User;
            var myDevice = me.Device ?? 0;
            var myLidUser = JidDecode(myLid)?.User;

            var extracted = new List<FullJid>();
            foreach (var userResult in result)
            {
                var decoded = JidDecode(userResult.Id);
                var user = decoded?.User;
                var deviceList = userResult.Devices?.DeviceList;
                if (user == null || deviceList == null) continue;

                foreach (var device in deviceList)
                {
                    if (device.IsHosted) continue;

                    if ((!excludeZeroDevices || device.Id != 0) && // zero devices are included unless excluded
                        ((myUser != user && myLidUser != user) || myDevice != device.Id) && // another user, or another device of us
                        (device.Id == 0 || device.KeyIndex != 0)) // non-zero devices need a key index, produces a bad request otherwise
                    {
                        extracted.Add(new FullJid() { User = user, Device = device.Id, Server = decoded!.Server, DomainType = decoded.DomainType });
                    }
                }
            }

            return extracted.ToArray();
        }
    }
}
