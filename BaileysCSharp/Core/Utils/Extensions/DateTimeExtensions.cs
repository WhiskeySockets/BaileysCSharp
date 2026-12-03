using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BaileysCSharp.Core.Utils.Extensions
{
    public static class DateTimeExtensions
    {

        public static int AsEpoch(this DateTime date)
        {
            TimeSpan t = date - new DateTime(1970, 1, 1);
            int secondsSinceEpoch = (int)t.TotalSeconds;
            return secondsSinceEpoch;
        }

        public static long UnixTimestampSeconds(this DateTime now)
        {
            if (now.Kind == DateTimeKind.Local)
            {
                now = now.ToUniversalTime();
            }
            DateTime unixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long unixTimestamp = (long)(now - unixEpoch).TotalSeconds;
            return unixTimestamp;
        }
}
}
