using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BaileysCSharp.Core.Events;

namespace BaileysCSharp.Core.Socket.Client
{
    public abstract class AbstractSocketClient : IDisposable
    {
        public virtual void Dispose() {
            Disconnect();
            Disconnected = null!;
            Opened = null!;
            ConnectFailed = null!;
            Error = null!;
        }
        protected AbstractSocketClient(BaseSocket socket)
        {
            Socket = socket;
        }

        public event MessageEventHandler MessageReceived;

        public event ConnectEventHandler Opened;
        public event DisconnectEventHandler Disconnected;
        public event EventHandler ConnectFailed;
        public event EventHandler<string> Error;

        public bool IsConnected { get; protected set; }
        public BaseSocket Socket { get; }

        public abstract void Connect();
        public abstract void Disconnect();
        public abstract Task Send(byte[] data);

        protected void EmitReceivedData(byte[] data)
        {
            MessageReceived?.Invoke(this, new DataFrame() { Buffer = data });
        }

        public void OnOpened()
        {
            Opened?.Invoke(this);
        }

        public void OnDisconnected(DisconnectReason reason)
        {
            Disconnected?.Invoke(this, reason);
        }

        public void OnError(string message)
        {
            Error?.Invoke(this, message);
        }

        public void OnConnectFailed()
        {
            ConnectFailed?.Invoke(this, EventArgs.Empty);
        }


        public abstract void MakeSocket();
    }
}
