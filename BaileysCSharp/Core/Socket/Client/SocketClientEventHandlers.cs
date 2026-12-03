using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BaileysCSharp.Core.Events;

namespace BaileysCSharp.Core.Socket.Client
{

    public delegate void ConnectEventHandler(AbstractSocketClient sender);
    public delegate void DisconnectEventHandler(AbstractSocketClient sender, DisconnectReason reason);
    public delegate void MessageEventHandler(AbstractSocketClient sender, DataFrame frame);
}
