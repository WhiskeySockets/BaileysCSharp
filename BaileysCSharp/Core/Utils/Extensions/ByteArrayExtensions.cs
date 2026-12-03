using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BaileysCSharp.Core.Utils.Extensions
{
    public static class ByteArrayExtensions
    {

        public static ushort GetUint16(this byte[] bytes, int offset)
        {
            return BitConverter.ToUInt16(bytes, offset);
        }

        public static void SetUint16(this byte[] bytes, int offset, ushort value)
        {
            var bit = BitConverter.GetBytes(value);
            bit.CopyTo(bytes, offset);
        }
}
}
