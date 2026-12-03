using System.Text;

namespace BaileysCSharp.Tests
{
    internal static class TestHelpers
    {
        public static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", ""));
        public static string ToHex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();
        public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

        /// <summary>Deterministic pseudo-random bytes (so large-payload tests are reproducible).</summary>
        public static byte[] Pattern(int length, int seed = 1)
        {
            var data = new byte[length];
            new Random(seed).NextBytes(data);
            return data;
        }

    }
}
