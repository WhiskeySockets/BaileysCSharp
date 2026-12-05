using System.Diagnostics.CodeAnalysis;
using BaileysCSharp.Core.Types;

namespace BaileysCSharp.Core.Socket
{

    public class WASocket : BusinessSocket
    {
        public WASocket([NotNull] SocketConfig config) : base(config)
        {
        }

    }
}
