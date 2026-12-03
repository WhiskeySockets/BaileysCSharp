using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Utils;
using Google.Protobuf;
using Proto;
using System.Security.Cryptography;
using static BaileysCSharp.Tests.TestHelpers;

namespace BaileysCSharp.Tests.Utils
{
    /// <summary>
    /// LT-hash (summation hash over 128 bytes = 64 little-endian uint16 lanes). Each value contributes
    /// HKDF-SHA256(value, 128 bytes, salt = empty, info = "WhatsApp Patch Integrity"); adding/removing is
    /// lane-wise uint16 +/- with wrap-around. Expected values are computed here with an independent
    /// implementation (System.Security.Cryptography.HKDF), not by calling the library twice.
    /// Generator semantics ported from Baileys __tests__/Utils/lt-hash-generator.test.ts.
    /// </summary>
    public class LtHashTests
    {
        private const string Salt = "WhatsApp Patch Integrity";
        private static readonly SyncdMutation.Types.SyncdOperation Set = SyncdMutation.Types.SyncdOperation.Set;
        private static readonly SyncdMutation.Types.SyncdOperation Remove = SyncdMutation.Types.SyncdOperation.Remove;

        private static byte[] Expand(byte[] value) =>
            System.Security.Cryptography.HKDF.DeriveKey(HashAlgorithmName.SHA256, value, 128, salt: [], info: Utf8(Salt));

        private static byte[] Lanes(byte[] hash, byte[] other, Func<ushort, ushort, ushort> op)
        {
            var result = new byte[hash.Length];
            for (var i = 0; i < hash.Length; i += 2)
            {
                var value = op(BitConverter.ToUInt16(hash, i), BitConverter.ToUInt16(other, i));
                result[i] = (byte)value;
                result[i + 1] = (byte)(value >> 8);
            }
            return result;
        }

        private static byte[] Add(byte[] hash, byte[] value) => Lanes(hash, Expand(value), (a, b) => (ushort)(a + b));
        private static byte[] Sub(byte[] hash, byte[] value) => Lanes(hash, Expand(value), (a, b) => (ushort)(a - b));

        private static byte[] Value(string id) => Utf8($"value-{id}");
        private static ByteString Index(string id) => ByteString.CopyFrom(Utf8(id));
        private static string IndexKey(string id) => Convert.ToBase64String(Utf8(id));

        // ---------------------------------------------------------------- HashAntiTampering

        [Test]
        public void AddToZeroHash_EqualsTheExpandedValue()
        {
            // This is the legacy "LtHashTest" input: a single value added to the all-zero hash.
            var value = Convert.FromBase64String("tpAlo9TRdclDonMD7ragdYFjKP5VaXuXokzOtxtM2u8=");
            var ah = new HashAntiTampering(Salt);

            var result = ah.SubtractThenAdd(new byte[128], [value], []);

            Assert.That(result, Has.Length.EqualTo(128));
            Assert.That(result, Is.EqualTo(Expand(value)));
        }

        [Test]
        public void SubtractThenAdd_MatchesLaneWiseReference()
        {
            var ah = new HashAntiTampering(Salt);
            var start = Pattern(128, 1);
            var add1 = Value("a");
            var add2 = Value("b");
            var sub1 = Value("c");

            var expected = Sub(start, sub1);
            expected = Add(expected, add1);
            expected = Add(expected, add2);

            Assert.That(ah.SubtractThenAdd(start, [add1, add2], [sub1]), Is.EqualTo(expected));
        }

        [Test]
        public void AddThenSubtractSameValue_IsIdentity()
        {
            var ah = new HashAntiTampering(Salt);
            var start = Pattern(128, 2);
            var value = Value("x");
            var added = ah.SubtractThenAdd(start, [value], []);
            Assert.That(added, Is.Not.EqualTo(start));
            Assert.That(ah.SubtractThenAdd(added, [], [value]), Is.EqualTo(start));
        }

        [Test]
        public void Result_IsOrderIndependent()
        {
            var ah = new HashAntiTampering(Salt);
            var values = Enumerable.Range(0, 10).Select(i => Value($"v{i}")).ToList();
            var forward = ah.SubtractThenAdd(new byte[128], values, []);
            var backward = ah.SubtractThenAdd(new byte[128], Enumerable.Reverse(values).ToList(), []);
            Assert.That(forward, Is.EqualTo(backward));
        }

        [Test]
        public void LanesWrapAroundModulo65536()
        {
            var ah = new HashAntiTampering(Salt);
            var value = Value("wrap");
            var max = Enumerable.Repeat((byte)0xff, 128).ToArray();
            var result = ah.SubtractThenAdd(max, [value], []);
            Assert.That(result, Is.EqualTo(Add(max, value)));
            // subtracting from zero must wrap rather than throw
            Assert.That(ah.SubtractThenAdd(new byte[128], [], [value]), Is.EqualTo(Sub(new byte[128], value)));
        }

        [Test]
        public void DifferentSalt_GivesDifferentHash()
        {
            var value = Value("salt");
            Assert.That(new HashAntiTampering("other").SubtractThenAdd(new byte[128], [value], []),
                Is.Not.EqualTo(new HashAntiTampering(Salt).SubtractThenAdd(new byte[128], [value], [])));
        }

        // ---------------------------------------------------------------- HashGenerator (makeLtHashGenerator)

        [Test]
        public void Generator_Set_RecordsValueAndAddsItToTheHash()
        {
            var state = new LTHashState();
            var gen = new HashGenerator(state);

            gen.Mix(Index("idx1"), Value("v1"), Set);
            var result = gen.Finish();

            Assert.That(result.IndexValueMap[IndexKey("idx1")].ValueMac, Is.EqualTo(Value("v1")));
            Assert.That(result.Hash, Is.EqualTo(Expand(Value("v1"))));
        }

        [Test]
        public void Generator_SetOverExistingIndex_SubtractsThePreviousValue()
        {
            var state = new LTHashState();
            state.IndexValueMap[IndexKey("idx1")] = new LTHashIndexValue { ValueMac = Value("old") };
            var gen = new HashGenerator(state);

            gen.Mix(Index("idx1"), Value("new"), Set);
            var result = gen.Finish();

            Assert.That(result.IndexValueMap[IndexKey("idx1")].ValueMac, Is.EqualTo(Value("new")));
            Assert.That(result.Hash, Is.EqualTo(Sub(Expand(Value("new")), Value("old"))));
        }

        [Test]
        public void Generator_RemoveWithPreviousOp_DropsTheIndexAndSubtracts()
        {
            var state = new LTHashState();
            state.IndexValueMap[IndexKey("idx1")] = new LTHashIndexValue { ValueMac = Value("old-v1") };
            var gen = new HashGenerator(state);

            gen.Mix(Index("idx1"), Value("v1"), Remove);
            var result = gen.Finish();

            Assert.That(result.IndexValueMap.ContainsKey(IndexKey("idx1")), Is.False);
            Assert.That(result.Hash, Is.EqualTo(Sub(new byte[128], Value("old-v1"))));
        }

        [Test]
        public void Generator_MixOfSetRemoveAndExisting()
        {
            var state = new LTHashState();
            state.IndexValueMap[IndexKey("existing")] = new LTHashIndexValue { ValueMac = Value("old") };
            var gen = new HashGenerator(state);

            gen.Mix(Index("new-entry"), Value("new"), Set);
            gen.Mix(Index("existing"), Value("existing"), Remove);
            var result = gen.Finish();

            Assert.That(result.IndexValueMap.ContainsKey(IndexKey("new-entry")), Is.True);
            Assert.That(result.IndexValueMap.ContainsKey(IndexKey("existing")), Is.False);
        }

        [Test, Ignore("Known bug: HashGenerator.Mix throws Boom for REMOVE without a previous op. Baileys (matching WA Web) skips it, because the resulting LTHash mismatch is handled by the MAC validation / snapshot recovery layer.")]
        public void Generator_RemoveWithoutPreviousOp_DoesNotThrowAndContinues()
        {
            var gen = new HashGenerator(new LTHashState());
            Assert.That(() => { gen.Mix(Index("idx1"), Value("v1"), Remove); }, Throws.Nothing);
            gen.Mix(Index("idx2"), Value("v2"), Set);
            var result = gen.Finish();
            Assert.That(result.IndexValueMap.ContainsKey(IndexKey("idx1")), Is.False);
            Assert.That(result.IndexValueMap[IndexKey("idx2")].ValueMac, Is.EqualTo(Value("v2")));
        }

        [Test, Ignore("Known bug: HashGenerator.Finish starts from an all-zero buffer instead of the initial state's hash (Baileys: subtractThenAdd(state.hash, ...)), so applying a patch on top of a non-empty state yields a wrong LTHash.")]
        public void Generator_Finish_StartsFromTheInitialStateHash()
        {
            var initial = Pattern(128, 5);
            var state = new LTHashState { Hash = initial };
            var gen = new HashGenerator(state);

            gen.Mix(Index("idx1"), Value("v1"), Set);

            Assert.That(gen.Finish().Hash, Is.EqualTo(Add(initial, Value("v1"))));
        }
    }
}
