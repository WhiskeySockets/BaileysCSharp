using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;
using BaileysCSharp.Core.Types;

namespace BaileysCSharp.Core.Socket
{
    public abstract class BusinessSocket : MessagesReceiveSocket
    {
        public BusinessSocket([NotNull] SocketConfig config) : base(config)
        {
        }

        //getOrderDetails
        //getCatalog
        //getCollections
        //productUpdate
        //productCreate
        //productDelete
    }
}
