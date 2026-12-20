using System;
using System.Linq;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>#1227: <see cref="UHttpRequest.AddHeaders"/> adds fields without removing existing ones.</summary>
    [TestFixture]
    public class AddHeadersTests
    {
        private static UHttpRequest NewRequest() =>
            new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.com/items"));

        [Test]
        public void AddHeaders_KeepsExistingFieldsAndAppendsValues()
        {
            using var request = NewRequest()
                .WithHeader("Accept", "application/json")
                .WithHeader("X-Trace", "a");
            var extra = new HttpHeaders();
            extra.Add("X-Trace", "b");
            extra.Add("X-Trace", "c");
            extra.Set("X-Client", "game");

            var returned = request.AddHeaders(extra);

            Assert.AreSame(request, returned);
            Assert.AreEqual("application/json", request.Headers.Get("Accept"));
            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, request.Headers.GetValues("X-Trace").ToArray());
            Assert.AreEqual("game", request.Headers.Get("X-Client"));
            // The source is copied, not shared.
            extra.Set("X-Client", "changed");
            Assert.AreEqual("game", request.Headers.Get("X-Client"));
        }

        [Test]
        public void WithHeaders_StillReplacesEveryField()
        {
            using var request = NewRequest().WithHeader("Accept", "application/json");
            var replacement = new HttpHeaders();
            replacement.Set("X-Only", "1");

            request.WithHeaders(replacement);

            Assert.IsNull(request.Headers.Get("Accept"));
            Assert.AreEqual("1", request.Headers.Get("X-Only"));
        }

        [Test]
        public void AddHeaders_InvalidField_ThrowsAndLeavesHeadersUnchanged()
        {
            using var request = NewRequest().WithHeader("X-Trace", "a");
            var extra = new HttpHeaders();
            extra.Set("X-Valid", "ok");
            extra.AddUnvalidatedForTesting("X-Bad", "line\r\nInjected: 1"); // past the #522 call-site check

            Assert.Throws<ArgumentException>(() => request.AddHeaders(extra));

            Assert.IsNull(request.Headers.Get("X-Valid"), "no field of an invalid set is added");
            CollectionAssert.AreEqual(new[] { "a" }, request.Headers.GetValues("X-Trace").ToArray());
        }

        [Test]
        public void AddHeaders_NullOrOwnHeaders()
        {
            using var request = NewRequest().WithHeader("X-Trace", "a");

            Assert.Throws<ArgumentNullException>(() => request.AddHeaders(null));
            request.AddHeaders(request.Headers);

            CollectionAssert.AreEqual(new[] { "a" }, request.Headers.GetValues("X-Trace").ToArray());
        }

        [Test]
        public void AddHeaders_AfterDispose_Throws()
        {
            var request = NewRequest();
            request.Dispose();

            Assert.Throws<ObjectDisposedException>(() => request.AddHeaders(new HttpHeaders()));
        }
    }
}
