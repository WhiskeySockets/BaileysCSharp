using BaileysCSharp.Core.WABinary;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>The <c>unified_session</c> telemetry stanza (Baileys <c>sendUnifiedSession</c>).</summary>
    internal static class UnifiedSession
    {
        private const long DayMs = 24L * 60 * 60 * 1000;
        private const long WeekMs = 7 * DayMs;

        /// <summary><c>(serverNowMs + 3 days) % 1 week</c> as a decimal string.</summary>
        public static string GetId(long serverNowMs) => ((serverNowMs + 3 * DayMs) % WeekMs).ToString(System.Globalization.CultureInfo.InvariantCulture);

        public static BinaryNode BuildNode(string id) => new("ib")
        {
            content = new BinaryNode[]
            {
                new BinaryNode("unified_session") { attrs = new Dictionary<string, string> { { "id", id } } }
            }
        };
    }
}
