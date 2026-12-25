using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>Lower-case request field names (RFC 9113 Section 8.2) without a new string for common ones (#685).</summary>
    [TestFixture]
    public sealed class Http2FieldNamesTests
    {
        [TestCase("Content-Type", "content-type")]
        [TestCase("ACCEPT", "accept")]
        [TestCase("x-Api-Key", "x-api-key")]
        public void ToLower_CommonName_IsOneSharedString(string name, string expected)
        {
            var first = Http2FieldNames.ToLower(name);

            Assert.AreEqual(expected, first);
            Assert.AreSame(first, Http2FieldNames.ToLower(new string(name.ToCharArray())));
        }

        [Test]
        public void ToLower_LowerCaseName_IsTheCallersInstance()
        {
            var name = new string("content-type".ToCharArray());

            Assert.AreSame(name, Http2FieldNames.ToLower(name));
        }

        [TestCase("X-My-Game-Header", "x-my-game-header")]
        [TestCase("Accept-Rangez", "accept-rangez")]
        [TestCase("X-A_B^C|D~E", "x-a_b^c|d~e")]
        [TestCase("X-\u0130\u212a", "x-\u0130\u212a", Description = "only A-Z changes")]
        [TestCase("", "")]
        [TestCase(null, "")]
        public void ToLower_OtherName_LowersAsciiOnly(string name, string expected)
        {
            Assert.AreEqual(expected, Http2FieldNames.ToLower(name));
        }

        [Test]
        public void ToLower_LongName_IsLowered()
        {
            Assert.AreEqual(new string('a', 5000), Http2FieldNames.ToLower(new string('A', 5000)));
        }
    }
}
