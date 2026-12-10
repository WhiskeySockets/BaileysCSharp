using Proto;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static Proto.ClientPayload.Types;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Signal;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Signal.LibSignal;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using Google.Protobuf;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.CryptoUtils;
using static Org.BouncyCastle.Math.EC.ECCurve;

namespace BaileysCSharp.Core.Utils
{

    public class ValidateConnectionUtil
    {
        public static ClientPayload GenerateRegistrationNode(AuthenticationCreds creds, SocketConfig config)
        {
            var appVersion = CryptoUtils.Md5(string.Join(".", config.Version));
            var companion = new DeviceProps()
            {
                Os = config.Browser[0],
                PlatformType = GetPlatformType(config.Browser[1]),
                RequireFullSync = config.SyncFullHistory,
                HistorySyncConfig = new DeviceProps.Types.HistorySyncConfig()
                {
                    StorageQuotaMb = 10240,
                    InlineInitialPayloadInE2EeMsg = true,
                    SupportCallLogHistory = false,
                    SupportBotUserAgentChatHistory = true,
                    SupportCagReactionsAndPolls = true,
                    SupportBizHostedMsg = true,
                    SupportRecentSyncChunkMessageCountTuning = true,
                    SupportHostedGroupMsg = true,
                    SupportFbidBotChatHistory = true,
                    SupportMessageAssociation = true,
                    // the companion can receive the recent messages of a group it joins (WAWebGroupHistory)
                    SupportGroupHistory = true,
                },
                Version = new DeviceProps.Types.AppVersion() { Primary = 10, Secondary = 15, Tertiary = 7 },
            };

            var payload = GetClientPayload(config);
            payload.Passive = false;
            payload.Pull = false;
            payload.DevicePairingData = new DevicePairingRegistrationData()
            {
                BuildHash = appVersion.ToByteString(),
                DeviceProps = companion.ToByteString(),
                ERegid = creds.RegistrationId.EncodeBigEndian().ToByteString(),
                EKeytype = Constants.KEY_BUNDLE_TYPE.ToByteString(),
                EIdent = creds.SignedIdentityKey.Public.ToByteString(),
                ESkeyId = creds.SignedPreKey.KeyId.EncodeBigEndian(3).ToByteString(),
                ESkeyVal = creds.SignedPreKey.Public.ToByteString(),
                ESkeySig = creds.SignedPreKey.Signature.ToByteString(),
            };

            //var payload = new ClientPayload
            //{
            //    Passive = false,
            //    ConnectReason = ConnectReason.UserActivated,
            //    ConnectType = ConnectType.WifiUnknown,
            //    UserAgent = new UserAgent()
            //    {
            //        AppVersion = new UserAgent.Types.AppVersion()
            //        {
            //            Primary = config.Version[0],
            //            Secondary = config.Version[1],
            //            Tertiary = config.Version[2],
            //        },
            //        Platform = UserAgent.Types.Platform.Macos,
            //        ReleaseChannel = UserAgent.Types.ReleaseChannel.Release,
            //        Mcc = "000",
            //        Mnc = "000",
            //        OsVersion = "0.1",
            //        Manufacturer = "",
            //        Device = "Dekstop",
            //        OsBuildNumber = "0.1",
            //        LocaleLanguageIso6391 = "en",
            //        LocaleCountryIso31661Alpha2 = "us",
            //        //PhoneId = creds.PhoneId
            //    },
            //    DevicePairingData = new DevicePairingRegistrationData()
            //    {
            //        BuildHash = appVersion.ToByteString(),
            //        DeviceProps = companion.ToByteString(),
            //        ERegid = creds.RegistrationId.EncodeBigEndian().ToByteString(),
            //        EKeytype = Constants.KEY_BUNDLE_TYPE.ToByteString(),
            //        EIdent = creds.SignedIdentityKey.Public.ToByteString(),
            //        ESkeyId = creds.SignedPreKey.KeyId.EncodeBigEndian(3).ToByteString(),
            //        ESkeyVal = creds.SignedPreKey.Public.ToByteString(),
            //        ESkeySig = creds.SignedPreKey.Signature.ToByteString(),
            //    }
            //};

            return payload;
        }

        //public static ClientPayload GenerateRegistrationNode(AuthenticationCreds creds, SocketConfig config)
        //{
        //    var appVersion = Md5(string.Join(".", config.Version));
        //    var companion = new DeviceProps()
        //    {
        //        Os = config.Browser[0],
        //        PlatformType = DeviceProps.Types.PlatformType.Chrome,
        //        RequireFullSync = false,
        //    };
        //    var payload = GetClientPayload(config);
        //    payload.Passive = false;
        //    payload.DevicePairingData = new DevicePairingRegistrationData()
        //    {
        //        BuildHash = appVersion.ToByteString(),
        //        DeviceProps = companion.ToByteString(),
        //        ERegid = creds.RegistrationId.EncodeBigEndian().ToByteString(),
        //        EKeytype = Constants.KEY_BUNDLE_TYPE.ToByteString(),
        //        EIdent = creds.SignedIdentityKey.Public.ToByteString(),
        //        ESkeyId = creds.SignedPreKey.KeyId.EncodeBigEndian(3).ToByteString(),
        //        ESkeyVal = creds.SignedPreKey.Public.ToByteString(),
        //        ESkeySig = creds.SignedPreKey.Signature.ToByteString(),
        //    };
        //    return payload;
        //}


        public static ClientPayload GenerateLoginNode(string user, SocketConfig config)
        {
            var decoded = JidUtils.JidDecode(user);
            var payload = GetClientPayload(config);
            payload.Passive = true;
            payload.Pull = true;
            payload.Username = Convert.ToUInt64(decoded.User);
            payload.Device = decoded.Device.Value;
            // upstream: hard set as false for now
            payload.LidDbMigrated = false;
            return payload;
        }

        /// <summary>
        /// Baileys <c>getPlatformType</c>: the companion platform of the browser name; <c>android</c> is the phone, an unknown name is Chrome.
        /// The proto enum names are matched without their underscores (<c>ANDROID_PHONE</c> is <c>AndroidPhone</c> in C#).
        /// </summary>
        internal static DeviceProps.Types.PlatformType GetPlatformType(string platform)
        {
            var name = platform.ToUpperInvariant();
            if (name == "ANDROID")
            {
                return DeviceProps.Types.PlatformType.AndroidPhone;
            }

            var key = name.Replace("_", "");
            foreach (var value in Enum.GetValues<DeviceProps.Types.PlatformType>())
            {
                if (value.ToString().Replace("_", "").Equals(key, StringComparison.OrdinalIgnoreCase) && value != DeviceProps.Types.PlatformType.Unknown)
                {
                    return value;
                }
            }

            // proto3 style "UNKNOWN" is a valid enum name upstream (platformType 0); the C# enum maps it the same way
            return key == "UNKNOWN" ? DeviceProps.Types.PlatformType.Unknown : DeviceProps.Types.PlatformType.Chrome;
        }

        private static bool IsAndroidBrowser(SocketConfig config) => config.Browser.Length > 1 && config.Browser[1].ToLowerInvariant().Contains("android");

        public static ClientPayload GetClientPayload(SocketConfig config)
        {
            var payload = new ClientPayload
            {
                ConnectType = ConnectType.WifiUnknown,
                ConnectReason = ConnectReason.UserActivated,
                UserAgent = GetUserAgent(config),
            };
            // an android companion has no web info
            if (!IsAndroidBrowser(config))
            {
                payload.WebInfo = new WebInfo()
                {
                    WebSubPlatform = GetWebSubPlatform(config)
                };
            }

            if (!string.IsNullOrEmpty(config.PushName))
            {
                payload.PushName = config.PushName;
            }

            return payload;
        }

        /// <summary>Baileys <c>getWebInfo</c>: a Mac OS / Windows "Desktop" browser with full history sync announces the desktop sub platform.</summary>
        internal static WebInfo.Types.WebSubPlatform GetWebSubPlatform(SocketConfig config)
        {
            if (config.SyncFullHistory && config.Browser.Length > 1 && config.Browser[1] == "Desktop")
            {
                if (config.Browser[0] == "Mac OS") return WebInfo.Types.WebSubPlatform.Darwin;
                if (config.Browser[0] == "Windows") return WebInfo.Types.WebSubPlatform.WinHybrid;
            }
            return WebInfo.Types.WebSubPlatform.WebBrowser;
        }

        private static UserAgent GetUserAgent(SocketConfig config)
        {
            return new UserAgent()
            {
                AppVersion = new UserAgent.Types.AppVersion()
                {
                    Primary = config.Version[0],
                    Secondary = config.Version[1],
                    Tertiary = config.Version[2],
                },
                Platform = IsAndroidBrowser(config) ? UserAgent.Types.Platform.Android : UserAgent.Types.Platform.Web,
                ReleaseChannel = UserAgent.Types.ReleaseChannel.Release,
                Mcc = "000",
                Mnc = "000",
                OsVersion = "0.1",
                Device = "Desktop",
                OsBuildNumber = "0.1",
                LocaleLanguageIso6391 = "en",
                LocaleCountryIso31661Alpha2 = config.CountryCode,
            };
        }

        public static BinaryNode ConfigureSuccessfulPairing(AuthenticationCreds creds, BinaryNode node)
        {

            var signedIdentityKey = creds.SignedIdentityKey;

            var msgId = node.attrs["id"].ToString();
            var pairSuccessNode = GetBinaryNodeChild(node, "pair-success");


            var deviceIdentityNode = GetBinaryNodeChild(pairSuccessNode, "device-identity");
            var platformNode = GetBinaryNodeChild(pairSuccessNode, "platform");
            var deviceNode = GetBinaryNodeChild(pairSuccessNode, "device");
            var businessNode = GetBinaryNodeChild(pairSuccessNode, "biz");

            var bizName = businessNode?.attrs["name"];
            var jid = deviceNode.attrs["jid"];

            var detailsHmac = ADVSignedDeviceIdentityHMAC.Parser.ParseFrom(deviceIdentityNode.ToByteArray());


            var advSign = CryptoUtils.HmacSign(detailsHmac.Details.ToByteArray(), Convert.FromBase64String(creds.AdvSecretKey));

            // check HMAC matches
            var hmac = detailsHmac.Hmac.ToBase64();
            if (hmac != advSign.ToBase64())
            {
                End("Invalid Account Signature", DisconnectReason.BadSession);
            }

            var account = ADVSignedDeviceIdentity.Parser.ParseFrom(detailsHmac.Details);

            var accountMsg = new byte[] { 6, 0 }
            .Concat(account.Details.ToByteArray())
            .Concat(signedIdentityKey.Public).ToArray();
            if (!Curve.VerifySignature(account.AccountSignatureKey.ToByteArray(), accountMsg, account.AccountSignature.ToByteArray()))
            {
                End("Failed to verify account Signature", DisconnectReason.BadSession);
            }

            // sign the details with our identity key
            var deviceMsg = new byte[] { 6, 1 }
            .Concat(account.Details.ToByteArray())
            .Concat(signedIdentityKey.Public)
            .Concat(account.AccountSignatureKey).ToArray();
            account.DeviceSignature = Curve.CalculateSignature(signedIdentityKey.Private, deviceMsg).ToByteString();

            //TODO: Finish 
            var identity = CreateSignalIdentity(jid, account.AccountSignatureKey);
            var accountEnc = EncodeSignedDeviceIdentity(account, false);


            var deviceIdentity = ADVDeviceIdentity.Parser.ParseFrom(account.Details);

            var reply = new BinaryNode("iq")
            {
                attrs = new Dictionary<string, string>()
                    {
                        {"to",Constants.S_WHATSAPP_NET },
                        {"type","result" },
                        {"id", msgId }
                    },
                content = new BinaryNode[]
                {
                    new BinaryNode("pair-device-sign")
                    {
                        content = new BinaryNode[]
                        {
                            new BinaryNode()
                            {
                                tag = "device-identity",
                                attrs = new Dictionary<string, string>()
                                {
                                    {"key-index",deviceIdentity.KeyIndex.ToString() }

                                },
                                content = accountEnc
                            }
                        },
                    }
                }
            };

            if (creds.SignalIdentities == null)
            {
                creds.SignalIdentities = [];
            }
            creds.SignalIdentities = creds.SignalIdentities.Concat([identity]).ToArray();
            //creds.Account = account;
            creds.Platform = platformNode.attrs["name"];
            creds.Me = new ContactModel()
            {
                ID = jid,
                Name = bizName
            };
            creds.Account = new BaileysCSharp.Core.Auth.Account()
            {
                AccountSignature = account.AccountSignature.ToByteArray(),
                AccountSignatureKey = account.AccountSignatureKey.ToByteArray(),
                Details = account.Details.ToByteArray(),
                DeviceSignature = account.DeviceSignature.ToByteArray(),
            };


            return reply;
        }
        private static void End(string message, DisconnectReason reason)
        {
            throw new Boom(message, reason);
        }





        public static byte[] EncodeSignedDeviceIdentity(BaileysCSharp.Core.Auth.Account account, bool includeSignatureKey)
        {
            return EncodeSignedDeviceIdentity(new ADVSignedDeviceIdentity()
            {
                DeviceSignature = account.DeviceSignature.ToByteString(),
                AccountSignature = account.AccountSignature.ToByteString(),
                AccountSignatureKey = account.AccountSignatureKey.ToByteString(),
                Details = account.Details.ToByteString()
            }, includeSignatureKey);
        }

        public static byte[] EncodeSignedDeviceIdentity(ADVSignedDeviceIdentity account, bool includeSignatureKey)
        {
            var clone = ADVSignedDeviceIdentity.Parser.ParseFrom(account.ToByteArray());

            if (!includeSignatureKey)
            {
                clone.ClearAccountSignatureKey();
            }
            return clone.ToByteArray();
        }

        private static SignalIdentity CreateSignalIdentity(string wid, ByteString accountSignatureKey)
        {
            return new SignalIdentity()
            {
                Identifier = new ProtocolAddress { Name = wid },
                IdentifierKey = GenerateSignalPubKey(accountSignatureKey.ToByteArray())
            };
        }



        /// <summary>
        /// A pre-key upload iq with the creds update split in two halves (Baileys <c>getNextPreKeysNode</c>): <c>NextPreKeyId</c> is
        /// applied to the creds at once (so a parallel generation never reuses the id range), <see cref="FirstUnuploadedPreKeyId"/> must
        /// only be applied with <see cref="Commit"/> after the server confirmed the upload.
        /// </summary>
        internal sealed class PreKeysNode
        {
            public required BinaryNode Node { get; init; }
            public required int FirstUnuploadedPreKeyId { get; init; }
            public required AuthenticationCreds Creds { get; init; }

            /// <summary>Advances <c>FirstUnuploadedPreKeyId</c> now that the server has the keys.</summary>
            public void Commit() => Creds.FirstUnuploadedPreKeyId = Math.Max(Creds.FirstUnuploadedPreKeyId, FirstUnuploadedPreKeyId);
        }

        public static async Task<BinaryNode> GetNextPreKeysNode(AuthenticationCreds creds, ISignalKeyStore keys, uint count)
        {
            var split = await GetNextPreKeysNodeSplit(creds, keys, count).ConfigureAwait(false);
            split.Commit();
            return split.Node;
        }

        internal static async Task<PreKeysNode> GetNextPreKeysNodeSplit(AuthenticationCreds creds, ISignalKeyStore keys, uint count)
        {
            var (preKeys, nextPreKeyId, firstUnuploaded) = await AllocatePreKeys(creds, keys, count).ConfigureAwait(false);
            creds.NextPreKeyId = nextPreKeyId;

            var registration = new BinaryNode("registration", creds.RegistrationId.EncodeBigEndian());
            var type = new BinaryNode("type", Constants.KEY_BUNDLE_TYPE);
            var identity = new BinaryNode("identity", creds.SignedIdentityKey.Public);

            var list = new BinaryNode("list", preKeys.Select(x => XmppPreKey(x.Value, x.Key)).ToArray());
            var signed = XmppSignedPreKey(creds.SignedPreKey);

            var iq = new BinaryNode("iq", registration, type, identity, list, signed)
            {
                attrs = new Dictionary<string, string>()
                {
                    {"xmlns" ,"encrypt" },
                    {"type","set" },
                    {"to",Constants.S_WHATSAPP_NET }
                },
            };

            return new PreKeysNode { Node = iq, FirstUnuploadedPreKeyId = firstUnuploaded, Creds = creds };
        }

        public static BinaryNode XmppSignedPreKey(SignedPreKey signedPreKey)
        {
            return new BinaryNode("skey")
            {
                content = new BinaryNode[]
                {
                    new BinaryNode("id", signedPreKey.KeyId.EncodeBigEndian(3)),
                    new BinaryNode("value", signedPreKey.Public),
                    new BinaryNode("signature", signedPreKey.Signature),
                }
            };
        }

        public static BinaryNode XmppPreKey(KeyPair value, string key)
        {
            return new BinaryNode("key")
            {
                content = new BinaryNode[]
                {
                    new BinaryNode("id", Convert.ToInt32(key).EncodeBigEndian(3)),
                    new BinaryNode("value", value.Public),
                }
            };
        }

        public static async Task<Dictionary<string, KeyPair>> GetNextPreKeys(AuthenticationCreds creds, ISignalKeyStore keys, uint count)
        {
            var (preKeys, nextPreKeyId, firstUnuploaded) = await AllocatePreKeys(creds, keys, count).ConfigureAwait(false);
            creds.NextPreKeyId = nextPreKeyId;
            creds.FirstUnuploadedPreKeyId = firstUnuploaded;
            return preKeys;
        }

        /// <summary>Generates (or reuses the generated but not yet uploaded) pre-keys and stores them. Does not touch the creds; returns the new id counters.</summary>
        private static async Task<(Dictionary<string, KeyPair> preKeys, int nextPreKeyId, int firstUnuploadedPreKeyId)> AllocatePreKeys(AuthenticationCreds creds, ISignalKeyStore keys, uint count)
        {
            var keySet = GenerateOrGetPreKeys(creds, checked((int)count));

            var nextPreKeyId = Math.Max(keySet.LastPreKeyId + 1, creds.NextPreKeyId);
            var firstUnuploaded = Math.Max(creds.FirstUnuploadedPreKeyId, keySet.LastPreKeyId + 1);

            var newKeys = new SignalDataSet();
            foreach (var item in keySet.NewPreKeys)
            {
                newKeys.Set(SignalKeyTypes.PreKey, item.Key.ToString(), item.Value);
            }
            await keys.SetAsync(newKeys).ConfigureAwait(false);

            var preKeys = await GetPreKeys(keys, keySet.PreKeyRange[0], keySet.PreKeyRange[0] + keySet.PreKeyRange[1]).ConfigureAwait(false);


            return (preKeys, nextPreKeyId, firstUnuploaded);
        }

        private static async Task<Dictionary<string, KeyPair>> GetPreKeys(ISignalKeyStore keys, int min, int max)
        {
            List<string> ids = new List<string>();
            for (int i = min; i < max; i++)
            {
                ids.Add(i.ToString());
            }
            return new Dictionary<string, KeyPair>(await keys.GetAsync(SignalKeyTypes.PreKey, ids).ConfigureAwait(false));
        }

        private static PreKeySet GenerateOrGetPreKeys(AuthenticationCreds creds, int range)
        {

            var available = creds.NextPreKeyId - creds.FirstUnuploadedPreKeyId;
            var remaining = range - available;
            var lastPreKeyId = creds.NextPreKeyId + remaining - 1;
            Dictionary<int, KeyPair> newPreKeys = new Dictionary<int, KeyPair>();
            if (remaining > 0)
            {
                for (int i = creds.NextPreKeyId; i <= lastPreKeyId; i++)
                {
                    newPreKeys[i] = CryptoUtils.GenerateKeyPair();
                }
            }

            return new PreKeySet()
            {
                NewPreKeys = newPreKeys,
                LastPreKeyId = lastPreKeyId,
                PreKeyRange = new int[] { creds.FirstUnuploadedPreKeyId, range }
            };
        }

    }
}
