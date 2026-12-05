using Proto;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using static BaileysCSharp.Core.Utils.GenericUtils;
using static BaileysCSharp.Core.Utils.JidUtils;
using static BaileysCSharp.Core.Utils.MediaMessageUtil;
using static Proto.Message.Types;

namespace BaileysCSharp.Core.Types.Media
{

    public class MediaEncryptResult : IAsyncDisposable, IDisposable
    {
        public Stream EncWriteStream { get; set; }
        public byte[] MediaKey { get; set; }
        public byte[] Mac { get; set; }
        public byte[] FileEncSha256 { get; set; }
        public byte[] FileSha256 { get; set; }
        public ulong FileLength { get; set; }

        /// <summary>Disposes (and so deletes) the temp file behind <see cref="EncWriteStream"/>.</summary>
        public void Dispose() => EncWriteStream?.Dispose();

        public ValueTask DisposeAsync() => EncWriteStream?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
