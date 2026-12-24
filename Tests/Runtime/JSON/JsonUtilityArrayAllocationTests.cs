#if NETCOREAPP
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// What <see cref="JsonUtilitySerializer"/> may allocate around the element parses of a top-level array,
    /// and that a single-segment body is decoded where it is (#942).
    /// </summary>
    [TestFixture]
    public sealed class JsonUtilityArrayAllocationTests
    {
        private const int Count = 100;

        [Test]
        public void ArrayOfObjects_AllocatesTheElementTextsAndOneParseEach()
        {
            string[] elements = Enumerable.Range(0, Count)
                .Select(i => "{\"id\":" + i + ",\"name\":\"item " + i + "\",\"price\":12.5,\"tags\":[\"a\",\"b\",\"c\"],"
                    + "\"owner\":{\"id\":7,\"email\":\"someone@example.test\"},\"active\":true,\"note\":\""
                    + new string('n', 60) + "\"}")
                .ToArray();
            string json = "[" + string.Join(",", elements) + "]";

            long parses = ThreadAllocations.PerRun(() =>
            {
                foreach (string element in elements)
                    LiteJsonSerializer.Instance.Deserialize(element, typeof(Dictionary<string, object>));
            });
            long perCall = ThreadAllocations.PerRun(
                () => JsonUtilitySerializer.Instance.Deserialize<Dictionary<string, object>[]>(json));

            // Element texts (UTF-16), a string header and the split's bookkeeping per element, the result array.
            long allowed = (2L * json.Length) + (Count * 96) + 1024;
            TestContext.WriteLine(
                $"{Count} objects, {json.Length} chars: {perCall} B per call; element parses alone {parses} B; "
                + $"around them {perCall - parses} B (allowed {allowed} B)");
            Assert.Less(perCall - parses, allowed);
        }

        [Test]
        public void SingleSegment_IsNotCopiedThroughThePool()
        {
            byte[] body = Encoding.UTF8.GetBytes("[\"" + new string('a', 5000) + "\"]");
            var input = new ReadOnlySequence<byte>(body);
            Assert.IsTrue(input.IsSingleSegment);

            // The shared pool hands a thread the array it returned last, so a copy would show in this one.
            byte[] pooled = ArrayPool<byte>.Shared.Rent(body.Length);
            Array.Clear(pooled, 0, pooled.Length);
            ArrayPool<byte>.Shared.Return(pooled);

            string[] result = JsonUtilitySerializer.Instance.Deserialize<string[]>(input);

            byte[] after = ArrayPool<byte>.Shared.Rent(body.Length);
            try
            {
                Assert.AreEqual(5000, result[0].Length);
                Assert.AreSame(pooled, after);
                Assert.IsTrue(after.All(b => b == 0), "the body went through a pooled array");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(after);
            }
        }
    }
}
#endif
