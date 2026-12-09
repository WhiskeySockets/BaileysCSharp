using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BaileysCSharp.Core.Types.Media
{

    public class MediaDownloadOptions
    {
        public int StartByte { get; set; }
        public int EndByte { get; set; }

        /// <summary>Media CDN host (Baileys <c>options.host</c>, from the socket's media_conn); null uses <see cref="Utils.MediaMessageUtil.DefaultMediaHost"/>.</summary>
        public string? Host { get; set; }
    }
}
