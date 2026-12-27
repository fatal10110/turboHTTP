using System;
using NUnit.Framework;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Enum and integer targets reject values outside the target's range, fractions and non-numbers on
    /// every scripting backend (#1515: <c>LiteJsonTypeSupportTests.Enum_OutOfUnderlyingRange_Fraction_OrName_Throws</c>
    /// passed on Mono and failed on IL2CPP players). One case per input, so a player run names the input it
    /// accepts; the <c>Probe_</c> tests pin the runtime behaviour the old conversion path relied on,
    /// including where IL2CPP players differ from Mono.
    /// </summary>
    public class LiteJsonEnumRangeTests
    {
        private static LiteJsonSerializer Lite => LiteJsonSerializer.Instance;

        private enum Color
        {
            Red,
            Green,
            Blue
        }

        private enum Small : byte
        {
            Zero,
            One
        }

        private enum Tiny : sbyte
        {
            Min = sbyte.MinValue
        }

        private enum Wide : ushort
        {
            Max = ushort.MaxValue
        }

        private enum Huge : ulong
        {
            Max = ulong.MaxValue
        }

        [TestCase("256")]
        [TestCase("-1")]
        [TestCase("256.0")]
        [TestCase("-1.0")]
        [TestCase("1e3")]
        [TestCase("255.5")]
        [TestCase("4294967296")]
        [TestCase("18446744073709551615")]
        [TestCase("-9223372036854775808")]
        [TestCase("1e300")]
        public void ByteEnum_OutOfRangeOrFraction_Throws(string json)
        {
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Small>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Small?>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize(json, typeof(Small)));
        }

        [TestCase("1.5")]
        [TestCase("\"Blue\"")]
        [TestCase("true")]
        [TestCase("null")]
        [TestCase("2147483648")]
        [TestCase("-2147483649")]
        [TestCase("{}")]
        [TestCase("[]")]
        public void IntEnum_NonIntegerOrOutOfRange_Throws(string json)
        {
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Color>(json));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize(json, typeof(Color)));
        }

        [Test]
        public void SmallEnums_OutsideUnderlyingRange_Throw()
        {
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Tiny>("-129"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Tiny>("128"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Wide>("65536"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Wide>("-1"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Huge>("-1"));
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize<Huge>("18446744073709551616"));
        }

        [Test]
        public void Enums_AtUnderlyingBounds_AreKept()
        {
            Assert.AreEqual((Small)255, Lite.Deserialize<Small>("255"));
            Assert.AreEqual((Small)255, Lite.Deserialize<Small>("255.0"));
            Assert.AreEqual(Small.Zero, Lite.Deserialize<Small>("0"));
            Assert.AreEqual(Tiny.Min, Lite.Deserialize<Tiny>("-128"));
            Assert.AreEqual((Tiny)127, Lite.Deserialize<Tiny>("127"));
            Assert.AreEqual(Wide.Max, Lite.Deserialize<Wide>("65535"));
            Assert.AreEqual(Huge.Max, Lite.Deserialize<Huge>("18446744073709551615"));
            Assert.AreEqual((Color)int.MinValue, Lite.Deserialize<Color>("-2147483648"));
        }

        [TestCase("256", typeof(byte))]
        [TestCase("-1", typeof(byte))]
        [TestCase("256.0", typeof(byte))]
        [TestCase("128", typeof(sbyte))]
        [TestCase("-129", typeof(sbyte))]
        [TestCase("32768", typeof(short))]
        [TestCase("-1", typeof(ushort))]
        [TestCase("65536", typeof(ushort))]
        [TestCase("2147483648", typeof(int))]
        [TestCase("-2147483649.0", typeof(int))]
        [TestCase("-1", typeof(uint))]
        [TestCase("4294967296", typeof(uint))]
        [TestCase("9223372036854775808", typeof(long))]
        [TestCase("9.3e18", typeof(long))]
        [TestCase("-1", typeof(ulong))]
        [TestCase("-1.0", typeof(ulong))]
        [TestCase("18446744073709551616", typeof(ulong))]
        [TestCase("1e29", typeof(decimal))]
        public void IntegerTargets_OutOfRange_Throw(string json, Type target)
        {
            Assert.Throws<JsonSerializationException>(() => Lite.Deserialize(json, target));
        }

        [Test]
        public void IntegerTargets_AtTheirBounds_AreExact()
        {
            Assert.AreEqual(byte.MaxValue, Lite.Deserialize<byte>("255"));
            Assert.AreEqual(sbyte.MinValue, Lite.Deserialize<sbyte>("-128"));
            Assert.AreEqual(short.MinValue, Lite.Deserialize<short>("-32768"));
            Assert.AreEqual(ushort.MaxValue, Lite.Deserialize<ushort>("65535"));
            Assert.AreEqual(int.MinValue, Lite.Deserialize<int>("-2147483648"));
            Assert.AreEqual(uint.MaxValue, Lite.Deserialize<uint>("4294967295"));
            Assert.AreEqual(long.MinValue, Lite.Deserialize<long>("-9223372036854775808"));
            Assert.AreEqual(long.MinValue, Lite.Deserialize<long>("-9.223372036854775808e18"));
            Assert.AreEqual(long.MaxValue, Lite.Deserialize<long>("9223372036854775807"));
            Assert.AreEqual(ulong.MaxValue, Lite.Deserialize<ulong>("18446744073709551615"));
            Assert.AreEqual(int.MaxValue, Lite.Deserialize<int>("2147483647.0"));
            Assert.AreEqual(0UL, Lite.Deserialize<ulong>("-0.0"));
            Assert.AreEqual(int.MaxValue, Lite.Deserialize<int>("2147483647"));
            Assert.AreEqual(ulong.MaxValue, Lite.Deserialize<ulong?>("18446744073709551615"));
        }

        // Platform probes (#1515): the runtime behaviour the pre-fix enum path depended on. A failure on a
        // player run names an IL2CPP difference that is not recorded here yet.
        //
        // Recorded difference: IL2CPP players (Unity 2022.3.62f3, Win64 and Android x86_64 emulators) miss
        // the negative-to-unsigned overflow check, so checked((byte)-1L) throws nothing. 256L still throws. IL2CPP of
        // Unity 6.7 throws for both, as Mono does (#1996); the versions between them are not measured.
        // Range-check before converting a signed value to an unsigned type; do not rely on checked().

        [TestCase(256L)]
        [TestCase(-1L)]
        public void Probe_CheckedByteConversion_ThrowsOverflow(long value)
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR && !UNITY_6000_7_OR_NEWER
            if (value < 0)
            {
                Assert.DoesNotThrow(() => GC.KeepAlive(checked((byte)value)),
                    "IL2CPP now checks negative-to-unsigned conversions: update this probe (#1515)");
                return;
            }

#endif
            Assert.Throws<OverflowException>(() => GC.KeepAlive(checked((byte)value)));
        }

        [Test]
        public void Probe_EnumMetadata_MatchesTheDeclaration()
        {
            Assert.AreSame(typeof(byte), Enum.GetUnderlyingType(typeof(Small)));
            Assert.AreSame(typeof(int), Enum.GetUnderlyingType(typeof(Color)));
            Assert.IsTrue(typeof(Color).IsValueType);
            Assert.IsFalse(typeof(Small).IsAssignableFrom(typeof(long)));
            Assert.IsFalse(typeof(Small).IsAssignableFrom(typeof(byte)));
            Assert.IsFalse(typeof(Color).IsAssignableFrom(typeof(bool)));
            Assert.AreEqual((Small)1, Enum.ToObject(typeof(Small), (object)(byte)1));
        }
    }
}
