using Google.Protobuf;
using Proto;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Text.Json.Nodes;

namespace BaileysCSharp.Core.Utils.Extensions
{
    public static class ProtoExtensions
    {
        public static string ToJson(this IMessage proto)
        {// Convert the message to JSON with indentation
            JsonFormatter formatter = new JsonFormatter(JsonFormatter.Settings.Default.WithIndentation());
            string jsonString = formatter.Format(proto);
            return jsonString;
        }
}
}
