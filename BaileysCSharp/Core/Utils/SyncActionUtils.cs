using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Types.Chats;
using Proto;

namespace BaileysCSharp.Core.Utils
{

    /// <summary>One <c>emitSyncActionResults</c> entry: a contact upsert or a LID/PN mapping.</summary>
    public sealed record SyncActionResult(ContactModel? Contact, LidMapping? Mapping);

    /// <summary>Baileys <c>sync-action-utils.ts</c> and the event producing branches of <c>processSyncAction</c> (chat-utils.ts).</summary>
    public static class SyncActionUtils
    {
        /// <summary>
        /// Baileys <c>processContactAction</c>: a <c>contacts.upsert</c> entry (PN or LID id, LID and phone number when known) and, when the
        /// index is a phone number and the action names a LID, the <c>lid-mapping.update</c> pair. Pure: no events are emitted.
        /// </summary>
        public static List<SyncActionResult> ProcessContactAction(SyncActionValue.Types.ContactAction action, string? id)
        {
            var results = new List<SyncActionResult>();
            if (string.IsNullOrEmpty(id)) return results;

            var lidJid = action.HasLidJid && action.LidJid.Length > 0 ? action.LidJid : null;
            var idIsPn = JidUtils.IsPnUser(id);
            // PN is in index[1], not in contactAction.pnJid which is usually null
            var phoneNumber = idIsPn ? id : (action.HasPnJid && action.PnJid.Length > 0 ? action.PnJid : null);

            var name = FirstNonEmpty(action.FullName, action.FirstName, action.Username);
            results.Add(new SyncActionResult(new ContactModel
            {
                ID = id,
                Name = name!,
                LID = lidJid!,
                Username = FirstNonEmpty(action.Username),
                PhoneNumberJid = phoneNumber,
            }, null));

            if (lidJid != null && JidUtils.IsLidUser(lidJid) && idIsPn)
            {
                results.Add(new SyncActionResult(null, new LidMapping(id, lidJid)));
            }

            return results;
        }

        /// <summary>Baileys <c>emitSyncActionResults</c>.</summary>
        public static void EmitSyncActionResults(EventEmitter ev, IEnumerable<SyncActionResult> results)
        {
            foreach (var result in results)
            {
                if (result.Contact != null) ev.Emit(BaileysEvents.ContactsUpsert, new List<ContactModel> { result.Contact });
                else if (result.Mapping != null) ev.Emit(BaileysEvents.LidMappingUpdate, result.Mapping);
            }
        }

        private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v));

        /// <summary>
        /// The <c>processSyncAction</c> branches that only emit an event (labels, settings, chat lock, LID mapping). Returns true when the
        /// action was one of them (so the caller's branch chain stops), false otherwise.
        /// </summary>
        internal static bool TryEmitSettingsAction(SyncActionValue? action, string?[] index, string? id, EventEmitter ev)
        {
            if (action == null) return false;

            if (action.LabelEditAction != null)
            {
                var label = action.LabelEditAction;
                ev.Emit(BaileysEvents.LabelsEdit, new LabelEdit(id ?? "", label.Name, label.Color, label.Deleted, label.PredefinedId != 0 ? label.PredefinedId.ToString() : null));
            }
            else if (action.LabelAssociationAction != null)
            {
                var type = index.ElementAtOrDefault(0);
                var association = type == LabelAssociationType.Chat
                    ? new LabelAssociation(LabelAssociationType.Chat, index.ElementAtOrDefault(2) ?? "", index.ElementAtOrDefault(1) ?? "", null)
                    : new LabelAssociation(LabelAssociationType.Message, index.ElementAtOrDefault(2) ?? "", index.ElementAtOrDefault(1) ?? "", index.ElementAtOrDefault(3));
                ev.Emit(BaileysEvents.LabelsAssociation, new LabelAssociationUpdate(association, action.LabelAssociationAction.Labeled ? "add" : "remove"));
            }
            else if (action.LocaleSetting != null && !string.IsNullOrEmpty(action.LocaleSetting.Locale))
            {
                ev.Emit(BaileysEvents.SettingsUpdate, new SettingsUpdate("locale", action.LocaleSetting.Locale));
            }
            else if (action.TimeFormatAction != null)
            {
                ev.Emit(BaileysEvents.SettingsUpdate, new SettingsUpdate("timeFormat", action.TimeFormatAction));
            }
            else if (action.PnForLidChatAction != null)
            {
                if (!string.IsNullOrEmpty(action.PnForLidChatAction.PnJid) && id != null)
                {
                    ev.Emit(BaileysEvents.LidMappingUpdate, new LidMapping(action.PnForLidChatAction.PnJid, id));
                }
            }
            else if (action.PrivacySettingRelayAllCalls != null)
            {
                ev.Emit(BaileysEvents.SettingsUpdate, new SettingsUpdate("privacySettingRelayAllCalls", action.PrivacySettingRelayAllCalls));
            }
            else if (action.StatusPrivacy != null)
            {
                ev.Emit(BaileysEvents.SettingsUpdate, new SettingsUpdate("statusPrivacy", action.StatusPrivacy));
            }
            else if (action.LockChatAction != null)
            {
                ev.Emit(BaileysEvents.ChatsLock, new ChatLock(id ?? "", action.LockChatAction.Locked));
            }
            else if (action.PrivacySettingDisableLinkPreviewsAction != null)
            {
                ev.Emit(BaileysEvents.SettingsUpdate, new SettingsUpdate("disableLinkPreviews", action.PrivacySettingDisableLinkPreviewsAction));
            }
            else if (action.NotificationActivitySettingAction?.HasNotificationActivitySetting == true)
            {
                ev.Emit(BaileysEvents.SettingsUpdate, new SettingsUpdate("notificationActivitySetting", action.NotificationActivitySettingAction.NotificationActivitySetting));
            }
            else if (action.LidContactAction != null)
            {
                var lidContact = action.LidContactAction;
                ev.Emit(BaileysEvents.ContactsUpsert, new List<ContactModel>
                {
                    new ContactModel
                    {
                        ID = id ?? "",
                        Name = FirstNonEmpty(lidContact.FullName, lidContact.FirstName, lidContact.Username)!,
                        Username = FirstNonEmpty(lidContact.Username),
                        LID = id!,
                    },
                });
            }
            else if (action.PrivacySettingChannelsPersonalisedRecommendationAction != null)
            {
                ev.Emit(BaileysEvents.SettingsUpdate, new SettingsUpdate("channelsPersonalisedRecommendation", action.PrivacySettingChannelsPersonalisedRecommendationAction));
            }
            else
            {
                return false;
            }

            return true;
        }
    }
}
