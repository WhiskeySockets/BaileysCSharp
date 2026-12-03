using Google.Protobuf.WellKnownTypes;
using Proto;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ConnectionState = BaileysCSharp.Core.Types.ConnectionState;
using System.Collections.Concurrent;
using static BaileysCSharp.Core.Types.Newsletters.NewsletterSettings;

namespace BaileysCSharp.Core.Events
{

    public delegate void EventEmitterHandler<T>(T args);
}
