using Proto;

namespace BaileysCSharp.Core.Types.Chats
{
    public class SyncPatchesResult
    {
        public bool HasMorePatches { get; set; }
        public List< SyncdPatch> Patches { get; set; }
        public SyncdSnapshot Snapshot { get; set; }

        public SyncPatchesResult()
        {
            Patches = new List<SyncdPatch>();
        }
    }
}
