using System;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #573: every request header entry point (WithHeader, WithHeaders, the public constructor,
    /// Headers.Set/Add and the indexer, UHttpClientOptions.DefaultHeaders) rejects a name that is not
    /// an RFC 9110 token and a value that is not an RFC 9110 field value, at the call site.
    /// </summary>
    [TestFixture]
    public class RequestHeaderValidationTests
    {
        // NUL is built at run time: IL2CPP truncates attribute strings at a NUL (#321).
        private static readonly string Nul = ((char)0).ToString();

        private static readonly object[] InvalidValues =
        {
            "a\r\nEvil: 1",
            "a\nb",
            "a\rb",
            "nul" + Nul + "value",
            "ctl\u0001value",
            "ctl\u001Fvalue",
            "del\u007Fvalue",
            "wideĀvalue",
            "euro€value",
            " leading",
            "\tleading",
            "trailing ",
        };

        private static readonly object[] InvalidNames =
        {
            "X Y",
            "Foo:",
            ":path",
            "X\r\nY",
            "X-Test" + Nul,
            "X-Tést",
            " ",
            "",
            new object[] { null },
        };

        private static readonly object[] ValidFields =
        {
            new object[] { "X-Test", "a\tb" },
            new object[] { "X-Test", "café ÿ\u0080" },
            new object[] { "X-Test", "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~" },
            new object[] { "!#$%&'*+-.^_`|~09AZaz", "v" },
            new object[] { "X-Empty", "" },
            new object[] { "X-Null", null },
        };

        private static UHttpClient CreateClient(UHttpClientOptions options = null)
        {
            options ??= new UHttpClientOptions();
            options.Transport = new MockTransport();
            options.DisposeTransport = true;
            return new UHttpClient(options);
        }

        private static UHttpRequest CreateRequest()
        {
            return new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"));
        }

        [TestCaseSource(nameof(InvalidValues))]
        public void WithHeader_InvalidValue_Throws(string value)
        {
            using var client = CreateClient();
            using var request = client.Get("https://example.test/");

            Assert.Throws<ArgumentException>(() => request.WithHeader("X-Test", value));
            Assert.IsFalse(request.Headers.Contains("X-Test"));
        }

        [TestCaseSource(nameof(InvalidNames))]
        public void WithHeader_InvalidName_Throws(string name)
        {
            using var client = CreateClient();
            using var request = client.Get("https://example.test/");

            Assert.Throws<ArgumentException>(() => request.WithHeader(name, "value"));
        }

        [TestCaseSource(nameof(InvalidValues))]
        public void HeadersSetAddAndIndexer_InvalidValue_Throws(string value)
        {
            var request = CreateRequest();

            Assert.Throws<ArgumentException>(() => request.Headers.Set("X-Test", value));
            Assert.Throws<ArgumentException>(() => request.Headers.Add("X-Test", value));
            Assert.Throws<ArgumentException>(() => request.Headers["X-Test"] = value);
            Assert.IsFalse(request.Headers.Contains("X-Test"), "a rejected field is not stored");
        }

        [TestCaseSource(nameof(InvalidNames))]
        public void HeadersSetAndAdd_InvalidName_Throws(string name)
        {
            var request = CreateRequest();

            Assert.Throws<ArgumentException>(() => request.Headers.Set(name, "value"));
            Assert.Throws<ArgumentException>(() => request.Headers.Add(name, "value"));
            Assert.AreEqual(0, request.Headers.Count);
        }

        [Test]
        public void HeadersAdd_InvalidSecondValue_KeepsFirstValueOnly()
        {
            var request = CreateRequest();
            request.Headers.Add("X-Multi", "ok");

            Assert.Throws<ArgumentException>(() => request.Headers.Add("X-Multi", "bad" + Nul));

            CollectionAssert.AreEqual(new[] { "ok" }, request.Headers.GetValues("X-Multi"));
        }

        [TestCaseSource(nameof(InvalidValues))]
        public void Constructor_InvalidHeaderValue_Throws(string value)
        {
            var headers = new HttpHeaders();
            // Bypasses the call-site check (#522) to reach the constructor's request-field check.
            headers.AddUnvalidatedForTesting("X-Test", value);

            Assert.Throws<ArgumentException>(
                () => new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"), headers));
        }

        [TestCaseSource(nameof(InvalidNames))]
        public void Constructor_InvalidHeaderName_Throws(string name)
        {
            var headers = new HttpHeaders();
            if (name == null)
            {
                // A caller-built HttpHeaders already rejects a null name (#522: and every non-token name).
                Assert.Throws<ArgumentException>(() => headers.Set(name, "value"));
                return;
            }

            // Bypasses the call-site check (#522) to reach the constructor's request-field check.
            headers.AddUnvalidatedForTesting(name, "value");

            Assert.Throws<ArgumentException>(
                () => new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"), headers));
        }

        [Test]
        public void WithHeaders_InvalidField_ThrowsAndKeepsExistingHeaders()
        {
            var request = CreateRequest().WithHeader("X-Existing", "kept");
            var replacement = new HttpHeaders();
            replacement.Set("X-Good", "fine");
            replacement.AddUnvalidatedForTesting("X-Bad", "a\r\nInjected: yes"); // past the #522 call-site check

            Assert.Throws<ArgumentException>(() => request.WithHeaders(replacement));

            Assert.AreEqual("kept", request.Headers.Get("X-Existing"));
            Assert.IsFalse(request.Headers.Contains("X-Good"));
            Assert.IsFalse(request.Headers.Contains("X-Bad"));
        }

        [Test]
        public void WithHeaders_InvalidName_Throws()
        {
            var request = CreateRequest();
            var replacement = new HttpHeaders();
            replacement.AddUnvalidatedForTesting(":path", "/admin"); // past the #522 call-site check

            Assert.Throws<ArgumentException>(() => request.WithHeaders(replacement));
            Assert.AreEqual(0, request.Headers.Count);
        }

        [Test]
        public void DefaultHeaders_InvalidField_CreateRequestThrows()
        {
            var badValue = new UHttpClientOptions();
            // Past the #522 call-site check, to reach the check when defaults are copied into a request.
            badValue.DefaultHeaders.AddUnvalidatedForTesting("X-Default", "a" + Nul + "b");
            using (var client = CreateClient(badValue))
                Assert.Throws<ArgumentException>(() => client.Get("https://example.test/"));

            var badName = new UHttpClientOptions();
            badName.DefaultHeaders.AddUnvalidatedForTesting("X Default", "value");
            using (var client = CreateClient(badName))
                Assert.Throws<ArgumentException>(() => client.Get("https://example.test/"));
        }

        [Test]
        public void InvalidValue_ExceptionMessageDoesNotEchoTheValue()
        {
            var request = CreateRequest();

            var valueEx = Assert.Throws<ArgumentException>(
                () => request.Headers.Set("Authorization", "Bearer secret-token\r\nX-Evil: 1"));
            StringAssert.DoesNotContain("secret-token", valueEx.Message);
            StringAssert.Contains("Authorization", valueEx.Message);

            var nameEx = Assert.Throws<ArgumentException>(
                () => request.WithHeader("X-Api-Key: secret-key", "value"));
            StringAssert.DoesNotContain("secret-key", nameEx.Message);
        }

        [TestCaseSource(nameof(ValidFields))]
        public void ValidField_IsAcceptedByEveryEntryPoint(string name, string value)
        {
            string expected = value ?? string.Empty;

            var viaWithHeader = CreateRequest().WithHeader(name, value);
            Assert.AreEqual(expected, viaWithHeader.Headers.Get(name));

            var viaAdd = CreateRequest();
            viaAdd.Headers.Add(name, value);
            Assert.AreEqual(expected, viaAdd.Headers.Get(name));

            var headers = new HttpHeaders();
            headers.Set(name, value);
            var viaConstructor = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"), headers);
            Assert.AreEqual(expected, viaConstructor.Headers.Get(name));

            var viaWithHeaders = CreateRequest().WithHeaders(headers);
            Assert.AreEqual(expected, viaWithHeaders.Headers.Get(name));

            Assert.AreEqual(expected, viaConstructor.Clone().Headers.Get(name));
        }

        [Test]
        public void CallerBuiltHeaders_KeepReceivedValueShapesUntilCopiedIntoARequest()
        {
            // Response headers, trailers and caller-built sets reject only non-token names and
            // CR/LF/NUL (#522, HttpHeadersValidationTests); the rest of the request-field rule
            // applies when what they hold reaches a request.
            var headers = new HttpHeaders();
            Assert.DoesNotThrow(() => headers.Set("X-Y", " padded "));
            Assert.Throws<ArgumentException>(
                () => new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"), headers));
        }
    }
}
