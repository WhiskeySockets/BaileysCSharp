using Google.Protobuf;
using Google.Protobuf.Collections;
using Google.Protobuf.Compiler;
using Org.BouncyCastle.Cms;
using Proto;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Utils.Extensions;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.MediaMessageUtil;
using static BaileysCSharp.Core.Utils.GenericUtils;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace BaileysCSharp.Core.Utils
{

    public class ChatUtils
    {
        public static async Task<Dictionary<string, SyncPatchesResult>> ExtractSyncedPatches(BinaryNode result, string? host = null, HttpClient? client = null)
        {
            var final = new Dictionary<string, SyncPatchesResult>();
            var syncNode = GetBinaryNodeChild(result, "sync");
            var collectionNodes = GetBinaryNodeChildren(syncNode, "collection");

            foreach (var collectionNode in collectionNodes)
            {
                var patchesNode = GetBinaryNodeChild(collectionNode, "patches");
                var patches = GetBinaryNodeChildren(patchesNode ?? collectionNode, "patch");
                var snapshotNode = GetBinaryNodeChild(collectionNode, "snapshot");
                var syncds = new List<SyncdPatch>();
                var name = collectionNode.getattr("name");
                if (!string.IsNullOrWhiteSpace(name))
                {

                    var hasMorePatches = collectionNode.getattr("has_more_patches") == "true";

                    SyncdSnapshot? snapshot = default(SyncdSnapshot);
                    if (snapshotNode?.content is byte[] snapShotData)
                    {
                        var blobRef = ExternalBlobReference.Parser.ParseFrom(snapShotData);

                        var data = await DownloadExternalBlob(blobRef, host, client).ConfigureAwait(false);
                        snapshot = SyncdSnapshot.Parser.ParseFrom(data);
                    }

                    foreach (var item in patches)
                    {
                        if (item.content is byte[] content)
                        {
                            var syncd = SyncdPatch.Parser.ParseFrom(content);
                            if (syncd.Version == null || syncd.Version.Version == 0)
                            {
                                syncd.Version = new SyncdVersion()
                                {
                                    Version = Convert.ToUInt64(collectionNode.getattr("version")) + 1
                                };
                            }
                            syncds.Add(syncd);
                        }
                    }
                    final[name] = new SyncPatchesResult()
                    {
                        Patches = syncds,
                        HasMorePatches = hasMorePatches,
                        Snapshot = snapshot
                    };
                }

            }



            return final;
        }



        internal static async Task<(LTHashState state, ChatMutationMap mutationMap)> DecodePatches(string name, List<SyncdPatch> syncds, LTHashState appStateSyncVersion, ISignalKeyStore keys, ulong minimumVersionNumber, ILogger logger, bool validateMacs, string? host = null, HttpClient? client = null)
        {
            var newState = new LTHashState();
            newState.Version = appStateSyncVersion.Version;
            newState.Hash = appStateSyncVersion.Hash;
            newState.IndexValueMap = new Dictionary<string, LTHashIndexValue>(appStateSyncVersion.IndexValueMap);

            var mutationMap = new ChatMutationMap();
            for (int i = 0; i < syncds.Count; i++)
            {
                var syncd = syncds[i];
                if (syncd.ExternalMutations != null)
                {

                    logger?.Trace(new { name, syncd.Version }, "downloading external patch");

                    var @ref = await DownloadExternalPatch(syncd.ExternalMutations, host, client).ConfigureAwait(false);

                    logger?.Debug(new { name, syncd.Version, mutations = 1 }, "downloaded external patch");
                    syncd.Mutations.Add(@ref.Mutations);
                }

                var patchVersion = syncd.Version.Version;
                newState.Version = (long)patchVersion;

                var shouldMutate = patchVersion > minimumVersionNumber;

                var onChatMutation = (ChatMutation mutation) =>
                {
                    if (mutation != null)
                    {
                        var indexStr = Encoding.UTF8.GetString(mutation.SyncAction.Index.ToByteArray());
                        var index = JsonSerializer.Deserialize<string[]>(indexStr);
                        if (index != null)
                        {
                            mutationMap[index[0]] = mutation;
                        }
                    }
                };

                var decodeResult = await DecodeSyncdPatch(syncd, name, newState, keys, onChatMutation, true, logger).ConfigureAwait(false);

                newState.Hash = decodeResult.Hash;
                newState.IndexValueMap = decodeResult.IndexValueMap;
                if (validateMacs)
                {
                    var base64Key = syncd.KeyId.Id.ToBase64();
                    var keyEnc = await keys.GetOneAsync(SignalKeyTypes.AppStateSyncKey, base64Key).ConfigureAwait(false);
                    if (keyEnc == null)
                    {
                        throw new Boom($"failed to find key \"{base64Key}\" to decode mutation", Events.DisconnectReason.NoKeyForMutation) { IsMissingKey = true };
                    }

                    var result = MutationKeys(keyEnc.KeyData.ToByteArray());
                    var computedSnapshotMac = GenerateSnapshotMac(newState.Hash, (ulong)newState.Version, name, result.SnapshotMacKey);
                    if (syncd.SnapshotMac.ToByteArray().Compare(computedSnapshotMac) != 0)
                        throw new Boom($"failed to verify LTHash at ${newState.Version} of ${name}");
                }

                // clear memory used up by the mutations
                syncd.Mutations.Clear();
            }


            return (newState, mutationMap);
        }

        internal static byte[] GenerateSnapshotMac(byte[] lthash, ulong version, string name, byte[] key)
        {
            var versionMac = to64BitNetworkOrder(version);
            var total = lthash.Concat(versionMac).Concat(Encoding.UTF8.GetBytes(name)).ToArray();
            return CryptoUtils.HmacSign(total, key);
        }

        private static async Task<LTHashState> DecodeSyncdPatch(SyncdPatch msg, string name, LTHashState initialState, ISignalKeyStore keys, Action<ChatMutation> onChatMutation, bool validateMacs, ILogger? logger = null)
        {
            if (validateMacs)
            {
                var base64Key = msg.KeyId.Id.ToBase64();
                var mainKeyObj = await keys.GetOneAsync(SignalKeyTypes.AppStateSyncKey, base64Key).ConfigureAwait(false);
                if (mainKeyObj == null)
                {
                    throw new Boom($"failed to find key '{base64Key}' to decode patch", Events.DisconnectReason.NoKeyForMutation) { IsMissingKey = true };
                }

                var mainKey = MutationKeys(mainKeyObj.KeyData.ToByteArray());
                var mutationmac = msg.Mutations.Select(x => x.Record.Value.Blob.ToByteArray().Slice(-32));

                var patchMac = GeneratePatchMac(msg.SnapshotMac.ToByteArray(), mutationmac, msg.Version.Version, name, mainKey.PatchMacKey);
                if (patchMac.Compare(msg.PatchMac.ToByteArray()) != 0)
                    throw new Boom("Invalid Patch Mac");
            }

            var result = await DecodeSyncdMutations(msg.Mutations, initialState, keys, onChatMutation, validateMacs, logger).ConfigureAwait(false);
            return result;
        }

        internal static byte[] GeneratePatchMac(byte[] snapshotMac, IEnumerable<byte[]> valueMacs, ulong version, string type, byte[] key)
        {
            var versionMac = to64BitNetworkOrder(version);
            var total = snapshotMac.Concat(valueMacs.Map(x => x)).Concat(versionMac).Concat(Encoding.UTF8.GetBytes(type)).ToArray();
            return CryptoUtils.HmacSign(total, key);
        }

        private static byte[] to64BitNetworkOrder(ulong version)
        {
            BlobWriter writer = new BlobWriter(8);
            writer.WriteUInt64(version);
            return writer.ToArray().Reverse().ToArray();
        }

        private static async Task<SyncdMutations> DownloadExternalPatch(ExternalBlobReference externalMutations, string? host = null, HttpClient? client = null)
        {
            var buffer = await DownloadExternalBlob(externalMutations, host, client).ConfigureAwait(false);
            return SyncdMutations.Parser.ParseFrom(buffer);
        }

        internal static async Task<(LTHashState state, ChatMutationMap mutationMap)> DecodeSyncdSnapshot(string name, SyncdSnapshot snapshot, ISignalKeyStore keys, ulong minimumVersionNumber, ILogger logger, bool validateMacs)
        {
            var newState = new LTHashState();
            newState.Version = (long)snapshot.Version.Version;

            var mutationMap = new ChatMutationMap();
            bool areMutationsRequired = minimumVersionNumber == 0 || (ulong)newState.Version > minimumVersionNumber;

            var onChatMutation = (ChatMutation mutation) =>
            {
                if (areMutationsRequired)
                {
                    var indexStr = Encoding.UTF8.GetString(mutation.SyncAction.Index.ToByteArray());
                    var index = JsonSerializer.Deserialize<string[]>(indexStr);
                    if (index != null)
                    {
                        mutationMap[index[0]] = mutation;
                    }
                }
            };


            var decoded = await DecodeSyncdMutations(snapshot.Records, newState, keys, onChatMutation, validateMacs, logger).ConfigureAwait(false);

            newState.Hash = decoded.Hash;
            newState.IndexValueMap = decoded.IndexValueMap;

            if (validateMacs)
            {
                var base64Key = snapshot.KeyId.Id.ToBase64();
                var keyEnc = await keys.GetOneAsync(SignalKeyTypes.AppStateSyncKey, base64Key).ConfigureAwait(false);
                if (keyEnc == null)
                {
                    throw new Boom($"failed to find key '{base64Key}' to decode patch", Events.DisconnectReason.NoKeyForMutation) { IsMissingKey = true };
                }

                var result = MutationKeys(keyEnc.KeyData.ToByteArray());
                var computedSnapshotMac = GenerateSnapshotMac(newState.Hash, (ulong)newState.Version, name, result.SnapshotMacKey);
                if (snapshot.Mac.ToByteArray().Compare(computedSnapshotMac) != 0)
                    throw new Boom($"failed to verify LTHash at {newState.Version} of ${name} from snapshot");
            }


            return (newState, mutationMap);
        }

        private static async Task<LTHashState> DecodeSyncdMutations(RepeatedField<SyncdRecord> records, LTHashState initialState, ISignalKeyStore keys, Action<ChatMutation> onMutation, bool validateMacs, ILogger? logger = null)
        {
            var ltGenerator = new HashGenerator(initialState);
            foreach (var record in records)
            {
                await DecodeSyncdMutation(ltGenerator, record, SyncdMutation.Types.SyncdOperation.Set, keys, validateMacs, onMutation, logger).ConfigureAwait(false);
            }
            return ltGenerator.Finish();
        }
        private static async Task<LTHashState> DecodeSyncdMutations(RepeatedField<SyncdMutation> msgMutations, LTHashState initialState, ISignalKeyStore keys, Action<ChatMutation> onMutation, bool validateMacs, ILogger? logger = null)
        {
            var ltGenerator = new HashGenerator(initialState);
            foreach (var item in msgMutations)
            {
                await DecodeSyncdMutation(ltGenerator, item.Record, item.Operation, keys, validateMacs, onMutation, logger).ConfigureAwait(false);
            }
            return ltGenerator.Finish();
        }

        private static async Task DecodeSyncdMutation(HashGenerator ltGenerator, SyncdRecord record, SyncdMutation.Types.SyncdOperation operation, ISignalKeyStore keys, bool validateMacs, Action<ChatMutation> onMutation, ILogger? logger = null)
        {
            var key = await GetKey(record.KeyId.Id, keys).ConfigureAwait(false);
            var content = record.Value.Blob.ToByteArray();
            var encContent = content.Slice(0, -32);
            var ogValueMac = content.Slice(-32);
            if (validateMacs)
            {
                var contentMac = GenerateMac(operation, encContent, record.KeyId.Id.ToByteArray(), key.ValueMacKey);
                if (contentMac.Compare(ogValueMac) != 0)
                    throw new Boom("HMAC content verification failed");
            }

            var result = CryptoUtils.DecryptAesCbc(encContent, key.ValueEncryptionKey);
            SyncActionData syncAction;
            try
            {
                syncAction = SyncActionData.Parser.ParseFrom(result);
            }
            catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidOperationException)
            {
                // decrypted but not a SyncActionData: skip this record instead of losing every other record of the collection.
                // Its value MAC checked out, so the server's LTHash includes it: mix it in anyway, or verifying the
                // collection's LTHash would fail and force a resync (Baileys decodeSyncdMutations).
                logger?.Warn(new { ex.Message }, "skipping app-state record that decrypted but failed to decode");
                ltGenerator.Mix(record.Index.Blob, ogValueMac, operation);
                return;
            }


            if (validateMacs)
            {
                var hmac = CryptoUtils.HmacSign(syncAction.Index.ToByteArray(), key.IndexKey);
                if (hmac.Compare(record.Index.Blob.ToByteArray()) != 0)
                    throw new Boom("HMAC index verification failed");
            }

            var indexStr = Encoding.UTF8.GetString(syncAction.Index.ToByteArray());
            onMutation(new ChatMutation() { SyncAction = syncAction, Index = JsonSerializer.Deserialize<string[]>(indexStr) });

            ltGenerator.Mix(record.Index.Blob, ogValueMac, operation);
        }

        /// <summary>
        /// Baileys <c>encodeSyncdPatch</c>: encrypts and MACs one mutation as a patch on top of <paramref name="state"/>. Returns the patch and the state after it
        /// (version + 1, updated LTHash). <paramref name="state"/> is not modified. <paramref name="iv"/> is for tests; null draws a random one.
        /// </summary>
        internal static async Task<(SyncdPatch patch, LTHashState state)> EncodeSyncdPatch(WAPatchCreate create, string myAppStateKeyId, LTHashState state, ISignalKeyStore keys, byte[]? iv = null)
        {
            var key = !string.IsNullOrEmpty(myAppStateKeyId) ? await keys.GetOneAsync(SignalKeyTypes.AppStateSyncKey, myAppStateKeyId).ConfigureAwait(false) : null;
            if (key == null)
            {
                throw new Boom($"myAppStateKey (\"{myAppStateKeyId}\") not present") { IsMissingKey = true };
            }

            var encKeyId = Convert.FromBase64String(myAppStateKeyId);
            var indexBuffer = Encoding.UTF8.GetBytes(SerializeIndex(create.Index));
            var encoded = new SyncActionData
            {
                Index = ByteString.CopyFrom(indexBuffer),
                Value = create.SyncAction,
                Padding = ByteString.Empty,
                Version = (int)create.ApiVersion,
            }.ToByteArray();

            var keyValue = MutationKeys(key.KeyData.ToByteArray());

            iv ??= System.Security.Cryptography.RandomNumberGenerator.GetBytes(16); // aesEncrypt: random IV prefixed to the ciphertext (fixed only by tests)
            var encValue = iv.Concat(CryptoUtils.EncryptAesCbc(encoded, keyValue.ValueEncryptionKey, iv)).ToArray();
            var valueMac = GenerateMac(create.Operation, encValue, encKeyId, keyValue.ValueMacKey);
            var indexMac = CryptoUtils.HmacSign(indexBuffer, keyValue.IndexKey);

            // update LT hash
            var generator = new HashGenerator(state);
            generator.Mix(ByteString.CopyFrom(indexMac), valueMac, create.Operation);
            var finished = generator.Finish();
            var newState = new LTHashState
            {
                Version = state.Version + 1,
                Hash = finished.Hash,
                IndexValueMap = finished.IndexValueMap,
            };

            var snapshotMac = GenerateSnapshotMac(newState.Hash, (ulong)newState.Version, create.Type, keyValue.SnapshotMacKey);
            var patch = new SyncdPatch
            {
                PatchMac = ByteString.CopyFrom(GeneratePatchMac(snapshotMac, [valueMac], (ulong)newState.Version, create.Type, keyValue.PatchMacKey)),
                SnapshotMac = ByteString.CopyFrom(snapshotMac),
                KeyId = new KeyId { Id = ByteString.CopyFrom(encKeyId) },
            };
            patch.Mutations.Add(new SyncdMutation
            {
                Operation = create.Operation,
                Record = new SyncdRecord
                {
                    Index = new SyncdIndex { Blob = ByteString.CopyFrom(indexMac) },
                    Value = new SyncdValue { Blob = ByteString.CopyFrom(encValue.Concat(valueMac).ToArray()) },
                    KeyId = new KeyId { Id = ByteString.CopyFrom(encKeyId) },
                },
            });

            return (patch, newState);
        }

        /// <summary>Like <c>JSON.stringify(index)</c>: no escaping of non-ASCII or HTML-sensitive characters.</summary>
        internal static string SerializeIndex(string[] index)
            => JsonSerializer.Serialize(index, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        internal static byte[] GenerateMac(SyncdMutation.Types.SyncdOperation operation, byte[] data, byte[] keyId, byte[] key)
        {
            byte[] r = [0x01];
            switch (operation)
            {
                case SyncdMutation.Types.SyncdOperation.Set:
                    r = [0x01];
                    break;
                case SyncdMutation.Types.SyncdOperation.Remove:
                    r = [0x02];
                    break;
                default:
                    break;
            }
            var keyData = r.Concat(keyId).ToArray();

            var last = new byte[8];
            last.Set([(byte)keyData.Length], last.Length - 1);

            var total = keyData.Concat(data).Concat(last).ToArray();
            var hmac = CryptoUtils.HmacSign(total, key, "sha512");

            return hmac.Slice(0, 32);
        }

        private static async Task<MutationKey> GetKey(ByteString id, ISignalKeyStore keys)
        {
            var base64Key = id.ToBase64();
            var keyEnc = await keys.GetOneAsync(SignalKeyTypes.AppStateSyncKey, base64Key).ConfigureAwait(false);
            if (keyEnc == null)
                throw new Boom("Failed to find any key", Events.DisconnectReason.NoKeyForMutation) { IsMissingKey = true };

            return MutationKeys(keyEnc.KeyData.ToByteArray());
        }

        internal static MutationKey MutationKeys(byte[] keyData)
        {
            var expanded = CryptoUtils.HKDF(keyData, 160, [], Encoding.UTF8.GetBytes("WhatsApp Mutation Keys"));
            return new MutationKey()
            {
                IndexKey = expanded.Slice(0, 32),
                ValueEncryptionKey = expanded.Slice(32, 64),
                ValueMacKey = expanded.Slice(64, 96),
                SnapshotMacKey = expanded.Slice(96, 128),
                PatchMacKey = expanded.Slice(128, 160)
            };
        }


        private static async Task<byte[]> DownloadExternalBlob(ExternalBlobReference blob, string? host = null, HttpClient? client = null)
        {
            var stream = await DownloadContentFromMessage(blob, "md-app-state", new MediaDownloadOptions { Host = host }, client).ConfigureAwait(false);
            return stream;
        }

        internal static void ProcessSyncAction(ChatMutation syncAction, EventEmitter eV, AuthenticationCreds creds, AccountSettings? accountSettings, ISocketStateReader store, ILogger logger, bool isInitialSync = false)
        {
            // Baileys: isInitialSync = !!initialSyncOpts. An explicit flag, not inferred from the settings, which can be absent on an initial sync

            logger?.Trace(new { syncAction, initialSync = isInitialSync }, "processing sync action");

            var action = syncAction.SyncAction.Value;

            if (syncAction.Index.Length < 4)
            {
                var index = syncAction.Index;
                Array.Resize(ref index, 4);
                syncAction.Index = index;
            }

            var type = syncAction.Index[0];
            var id = syncAction.Index[1];
            var msgId = syncAction.Index[2];
            var fromMe = syncAction.Index[3];

            if (action?.MuteAction != null)
            {
                var chat = store.GetChat(id);
                if (chat != null)
                {
                    chat.MuteEndTime = action.MuteAction.Muted == true ? action.MuteAction.MuteEndTimestamp : 0;
                    eV.Emit(EmitType.Update, chat);
                }
            }
            else if (action?.ArchiveChatAction != null || type == "archive" || type == "unarchive")
            {
                // okay so we've to do some annoying computation here
                // when we're initially syncing the app state
                // there are a few cases we need to handle
                // 1. if the account unarchiveChats setting is true
                //   a. if the chat is archived, and no further messages have been received -- simple, keep archived
                //   b. if the chat was archived, and the user received messages from the other person afterwards
                //		then the chat should be marked unarchived --
                //		we compare the timestamp of latest message from the other person to determine this
                // 2. if the account unarchiveChats setting is false -- then it doesn't matter,
                //	it'll always take an app state action to mark in unarchived -- which we'll get anyway
                var archiveAction = action?.ArchiveChatAction;
                var isArchived = archiveAction != null
                    ? archiveAction.Archived
                    : type == "archive";

                var chat = store.GetChat(id);
                if (chat != null)
                {
                    chat.Archived = isArchived;
                    eV.Emit(EmitType.Update, chat);
                }
            }
            else if (action?.MarkChatAsReadAction != null)
            {
                var markReadAction = action.MarkChatAsReadAction;
                // basically we don't need to fire an "read" update if the chat is being marked as read
                // because the chat is read by default
                // this only applies for the initial sync
                var isNullUpdate = isInitialSync && markReadAction.Read;

                var chat = store.GetChat(id);
                if (chat != null)
                {
                    chat.UnreadCount = isNullUpdate ? 0L : (markReadAction.Read ? 0L : -1L);
                    eV.Emit(EmitType.Update, chat);
                }

            }
            else if (action?.DeleteMessageForMeAction != null || type == "deleteMessageForMe")
            {
                var message = store.GetMessage(id);
                if (message != null)
                {
                    var msg = message.ToMessageInfo();
                    eV.Emit(EmitType.Delete, new MessageEventModel(MessageEventType.Delete, msg));
                }
            }
            else if (action?.ContactAction != null)
            {
                SyncActionUtils.EmitSyncActionResults(eV, SyncActionUtils.ProcessContactAction(action.ContactAction, id));
            }
            else if (action?.PushNameSetting != null)
            {
                var name = action.PushNameSetting.Name;
                if (creds.Me.Name != name)
                {
                    creds.Me.Name = name;
                    eV.Emit(EmitType.Update, creds);
                }
            }
            else if (action?.PinAction != null)
            {
                var chat = store.GetChat(id);
                if (chat != null)
                {
                    chat.Pinned = action.PinAction.Pinned ? action.Timestamp : 0;
                    eV.Emit(EmitType.Update, chat);
                }
            }
            else if (action?.UnarchiveChatsSetting != null)
            {
                var unarchiveChats = action.UnarchiveChatsSetting.UnarchiveChats;
                creds.AccountSettings.UnarchiveChats = unarchiveChats;
                eV.Emit(EmitType.Update, creds);
            }
            else if (action?.StarAction != null)
            {
                var starred = action.StarAction.Starred;
                var message = store.GetMessage(id);
                if (message != null)
                {
                    var msg = message.ToMessageInfo();
                    msg.Starred = starred;
                    eV.Emit(EmitType.Update, new MessageEventModel(MessageEventType.Update, msg));
                }

            }
            else if (action?.DeleteChatAction != null)
            {
                // upstream: chats.delete is only emitted outside the initial sync (the typed contact emit it replaces had no event)
                if (!isInitialSync && !string.IsNullOrEmpty(id))
                {
                    eV.Emit(BaileysEvents.ChatsDelete, (IReadOnlyList<string>)new[] { id });
                }
            }
            else if (type == GroupHistoryToggleIndex.Action)
            {
                // WAWebGroupHistoryToggleSync: only set mutations with an ON/OFF mode on a group are applied
                var mode = action?.GroupHistoryToggleAction?.HasGroupHistoryToggleMode == true ? action.GroupHistoryToggleAction.GroupHistoryToggleMode : (SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode?)null;
                if (!string.IsNullOrEmpty(id) && JidUtils.IsJidGroup(id)
                    && (mode == SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On || mode == SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.Off))
                {
                    var chatId = id;
                    var update = new ChatUpdate
                    {
                        ID = chatId,
                        GroupHistoryToggle = mode == SyncActionValue.Types.GroupHistoryToggleAction.Types.GroupHistoryToggleMode.On,
                        // during the initial sync (the caller passes the account settings then) the update waits for the chat, like every chat update (getChatUpdateConditional)
                        Conditional = isInitialSync ? view => view.HasHistoryChat(chatId) || view.HasChatUpsert(chatId) ? true : null : null,
                    };
                    eV.Emit(BaileysEvents.ChatsUpdate, (IReadOnlyList<ChatModel>)new ChatModel[] { update });
                }
                else
                {
                    logger?.Debug(new { id, mode }, "ignoring malformed group history toggle");
                }
            }
            else
            {
                if (!SyncActionUtils.TryEmitSettingsAction(action, syncAction.Index, id, eV))
                {
                    logger?.Debug(new { id }, "unprocessable update");
                }
            }
        }
    }
}
