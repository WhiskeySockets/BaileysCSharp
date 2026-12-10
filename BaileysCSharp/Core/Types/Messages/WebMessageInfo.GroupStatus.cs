namespace Proto
{
    public sealed partial class WebMessageInfo
    {
        /// <summary>
        /// Baileys <c>WAMessage.isGroupStatus</c>: set on the result of a group status send. Not part of the protobuf, so it is neither
        /// serialised nor cloned; <see cref="BaileysCSharp.Core.Utils.GroupStatusUtil.IsGroupStatusMessage"/> also checks the <c>groupStatusMessageV2</c> wrapper.
        /// </summary>
        public bool IsGroupStatus { get; set; }
    }
}
