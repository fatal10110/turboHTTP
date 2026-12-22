#if NETCOREAPP
using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #523: a single-valued header costs its dictionary entry and nothing else. The budget is a plain
    /// string dictionary filled the same way, measured in the same run, plus the collection object.
    /// </summary>
    [TestFixture]
    public sealed class HttpHeadersAllocationTests
    {
        // The HttpHeaders object is 40 B on 64-bit .NET; one more object per collection already exceeds this.
        private const long CollectionObjectBytes = 48;

        private static readonly string[] Names =
        {
            "Accept", "Accept-Encoding", "Accept-Language", "Authorization", "Cache-Control",
            "Content-Type", "Origin", "Referer", "User-Agent", "X-Request-Id",
        };

        private static object s_sink;

        [Test]
        public void SetTenSingleValuedHeaders_AllocatesNothingPerHeader()
        {
            long dictionary = ThreadAllocations.PerRun(() => s_sink = FillDictionary(0));
            long headers = ThreadAllocations.PerRun(() => s_sink = FillHeaders());

            TestContext.WriteLine("[#523][Allocation] set_10 headers=" + headers + " dictionary=" + dictionary);
            Assert.LessOrEqual(headers, dictionary + CollectionObjectBytes);
        }

        [Test]
        public void CloneTenSingleValuedHeaders_AllocatesOnePresizedTable()
        {
            var source = FillHeaders();
            long dictionary = ThreadAllocations.PerRun(() => s_sink = FillDictionary(Names.Length));
            long clone = ThreadAllocations.PerRun(() => s_sink = source.Clone());

            TestContext.WriteLine("[#523][Allocation] clone_10 headers=" + clone + " dictionary=" + dictionary);
            Assert.LessOrEqual(clone, dictionary + CollectionObjectBytes);
        }

        private static HttpHeaders FillHeaders()
        {
            var headers = new HttpHeaders();
            foreach (var name in Names)
                headers.Set(name, "v");
            return headers;
        }

        private static Dictionary<string, string> FillDictionary(int capacity)
        {
            var dictionary = new Dictionary<string, string>(capacity, StringComparer.OrdinalIgnoreCase);
            foreach (var name in Names)
                dictionary[name] = "v";
            return dictionary;
        }
    }
}
#endif
