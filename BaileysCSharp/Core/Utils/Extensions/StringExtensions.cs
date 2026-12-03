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
    public static class StringExtensions
    {

        public static uint ToUInt32(this string? info)
        {
            if (info == null)
                return 0;
            info = info.Trim(' ', '\n', '\r');
            if (string.IsNullOrEmpty(info))
            {
                return 0;
            }
            return Convert.ToUInt32(info);
        }

        public static ulong ToUInt64(this string? info)
        {
            if (info == null)
                return 0;
            info = info.Trim(' ', '\n', '\r');
            if (string.IsNullOrEmpty(info))
            {
                return 0;
            }
            return Convert.ToUInt64(info);
        }
}
}
