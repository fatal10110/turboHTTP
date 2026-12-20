using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #522: every HttpHeaders collection, not only the headers of a request, rejects a non-token
    /// name and a CR, LF or NUL in a value at Set/Add/the indexer; GetValues and Names return
    /// read-only snapshots that a cast cannot mutate and a later change does not affect.
    /// </summary>
    [TestFixture]
    public class HttpHeadersValidationTests
    {
        // NUL is built at run time: IL2CPP truncates attribute strings at a NUL (#321).
        private static readonly string Nul = ((char)0).ToString();

        private static readonly object[] ForbiddenValues =
        {
            "a\r\nInjected: 1",
            "a\rb",
            "a\nb",
            "nul" + Nul + "value",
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

        // Received field values a plain collection must keep (RFC 9110 Section 5.5 obs-text, and
        // whitespace the parsers already trimmed or a caller chose to keep).
        private static readonly object[] KeptValues =
        {
            "café ÿ\u0080",
            " padded ",
            "a\tb",
            "ctl\u0001value",
            "",
            new object[] { null },
        };

        [TestCaseSource(nameof(ForbiddenValues))]
        public void PlainHeaders_ValueWithCrLfOrNul_ThrowsOnEveryEntryPoint(string value)
        {
            var headers = new HttpHeaders();

            Assert.Throws<ArgumentException>(() => headers.Set("X-Test", value));
            Assert.Throws<ArgumentException>(() => headers.Add("X-Test", value));
            Assert.Throws<ArgumentException>(() => headers["X-Test"] = value);
            Assert.AreEqual(0, headers.Count, "a rejected field is not stored");
        }

        [TestCaseSource(nameof(InvalidNames))]
        public void PlainHeaders_NonTokenName_ThrowsOnEveryEntryPoint(string name)
        {
            var headers = new HttpHeaders();

            Assert.Throws<ArgumentException>(() => headers.Set(name, "value"));
            Assert.Throws<ArgumentException>(() => headers.Add(name, "value"));
            Assert.Throws<ArgumentException>(() => headers[name] = "value");
            Assert.AreEqual(0, headers.Count);
        }

        [TestCaseSource(nameof(KeptValues))]
        public void PlainHeaders_ReceivedValueShapes_AreKept(string value)
        {
            var headers = new HttpHeaders();
            headers.Set("X-Test", value);
            headers.Add("X-Test", value);

            Assert.AreEqual(value ?? string.Empty, headers.Get("X-Test"));
            Assert.AreEqual(2, headers.GetValues("X-Test").Count);
        }

        [Test]
        public void ValueMessage_DoesNotEchoTheValue()
        {
            var ex = Assert.Throws<ArgumentException>(
                () => new HttpHeaders().Set("Authorization", "Bearer secret-token\r\nX-Evil: 1"));

            StringAssert.DoesNotContain("secret-token", ex.Message);
            StringAssert.Contains("Authorization", ex.Message);
        }

        [Test]
        public void DefaultHeaders_InvalidField_ThrowsAtTheCallSite()
        {
            var options = new UHttpClientOptions();

            Assert.Throws<ArgumentException>(() => options.DefaultHeaders.Set("X-Default", "a\r\nb"));
            Assert.Throws<ArgumentException>(() => options.DefaultHeaders.Add("X Default", "value"));
            Assert.Throws<ArgumentException>(() => options.Clone().DefaultHeaders.Set("X-Default", "a" + Nul));
        }

        [Test]
        public void Clone_OfPlainHeaders_ValidatesLikeTheSource()
        {
            var source = new HttpHeaders();
            source.Set("X-Test", " padded ");
            var clone = source.Clone();

            Assert.Throws<ArgumentException>(() => clone.Set("X-Test", "a\r\nb"));
            Assert.Throws<ArgumentException>(() => clone.Add("X Y", "v"));
            Assert.DoesNotThrow(() => clone.Add("X-Test", " also padded "));
        }

        [Test]
        public void Clone_OfRequestHeaders_KeepsTheRequestFieldRule()
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/"));
            request.Headers.Set("X-Test", "v");
            var clone = request.Headers.Clone();

            // Leading/trailing whitespace is legal in a plain collection but not in a request field.
            Assert.Throws<ArgumentException>(() => clone.Set("X-Test", " padded "));
            Assert.Throws<ArgumentException>(() => clone.Add("X-Test", "ctl\u0001value"));
            Assert.AreEqual("v", clone.Get("X-Test"));
        }

        [Test]
        public void Clone_IsIndependentOfTheSourceInBothDirections()
        {
            var source = new HttpHeaders();
            source.Add("X-Multi", "a");
            source.Add("X-Multi", "b");
            var clone = source.Clone();

            clone.Add("X-Multi", "clone");
            source.Add("X-Multi", "source");
            clone.Set("X-Only-Clone", "1");
            source.Remove("X-Multi");

            CollectionAssert.AreEqual(new[] { "a", "b", "clone" }, clone.GetValues("X-Multi").ToArray());
            Assert.IsFalse(source.Contains("X-Multi"));
            Assert.IsFalse(source.Contains("X-Only-Clone"));
        }

        [Test]
        public void GetValues_CannotBeCastToAMutableList()
        {
            var headers = new HttpHeaders();
            headers.Add("X-Multi", "a");
            headers.Add("X-Multi", "b");

            var values = headers.GetValues("X-Multi");

            Assert.IsNull(values as List<string>);
            Assert.IsNull(values as string[]);
            if (values is ICollection<string> collection)
                Assert.IsTrue(collection.IsReadOnly);
            CollectionAssert.AreEqual(new[] { "a", "b" }, headers.GetValues("X-Multi").ToArray());
        }

        [Test]
        public void GetValues_IsASnapshot()
        {
            var headers = new HttpHeaders();
            headers.Add("X-Multi", "a");
            var first = headers.GetValues("X-Multi");

            headers.Add("X-Multi", "b");
            var second = headers.GetValues("X-Multi");
            headers.Add("X-Multi", "c");
            headers.Set("X-Multi", "replaced");
            headers.Remove("X-Multi");

            CollectionAssert.AreEqual(new[] { "a" }, first.ToArray());
            CollectionAssert.AreEqual(new[] { "a", "b" }, second.ToArray());
            Assert.AreEqual(0, headers.GetValues("X-Multi").Count);
        }

        [Test]
        public void GetValues_EnumeratingWhileAddingToTheSameName_DoesNotThrow()
        {
            var headers = new HttpHeaders();
            headers.Add("X-Multi", "a");
            headers.Add("X-Multi", "b");

            var seen = new List<string>();
            foreach (var value in headers.GetValues("X-Multi"))
            {
                seen.Add(value);
                headers.Add("X-Multi", value + "2");
            }

            CollectionAssert.AreEqual(new[] { "a", "b" }, seen);
            CollectionAssert.AreEqual(new[] { "a", "b", "a2", "b2" }, headers.GetValues("X-Multi").ToArray());
        }

        [Test]
        public void GetValues_IndexOutOfRange_Throws()
        {
            var headers = new HttpHeaders();
            headers.Set("X-Test", "v");
            var values = headers.GetValues("X-Test");

            Assert.Throws<ArgumentOutOfRangeException>(() => _ = values[1]);
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = values[-1]);
        }

        [Test]
        public void Names_EnumeratingWhileSettingAndRemoving_DoesNotThrow()
        {
            var headers = new HttpHeaders();
            headers.Set("A", "1");
            headers.Set("B", "2");
            headers.Set("C", "3");

            var seen = new List<string>();
            Assert.DoesNotThrow(() =>
            {
                foreach (var name in headers.Names)
                {
                    seen.Add(name);
                    headers.Remove(name);
                    headers.Set("New-" + name, "x");
                }
            });

            CollectionAssert.AreEqual(new[] { "A", "B", "C" }, seen);
            CollectionAssert.AreEquivalent(new[] { "New-A", "New-B", "New-C" }, headers.Names.ToArray());
        }

        [Test]
        public void Names_CannotBeCastToAMutableCollection()
        {
            var headers = new HttpHeaders();
            headers.Set("A", "1");

            var names = headers.Names;

            Assert.IsNull(names as string[]);
            Assert.IsNull(names as List<string>);
            if (names is ICollection<string> collection)
                Assert.IsTrue(collection.IsReadOnly);
        }

        [Test]
        public void Names_TracksAddsRemovesAndClear()
        {
            var headers = new HttpHeaders();
            Assert.IsEmpty(headers.Names);

            headers.Set("A", "1");
            headers.Add("b", "2");
            var snapshot = headers.Names;
            CollectionAssert.AreEquivalent(new[] { "A", "b" }, snapshot.ToArray());

            headers.Set("a", "replaced");
            CollectionAssert.AreEquivalent(new[] { "A", "b" }, headers.Names.ToArray(), "same name, first casing kept");

            headers.Add("C", "3");
            CollectionAssert.AreEquivalent(new[] { "A", "b", "C" }, headers.Names.ToArray());
            CollectionAssert.AreEquivalent(new[] { "A", "b" }, snapshot.ToArray(), "an earlier snapshot never changes");

            headers.Remove("b");
            CollectionAssert.AreEquivalent(new[] { "A", "C" }, headers.Names.ToArray());

            headers.Clear();
            Assert.IsEmpty(headers.Names);
        }

        [Test]
        public void GetCombined_AfterSnapshotAndAppend_JoinsEveryValue()
        {
            var headers = new HttpHeaders();
            headers.Add("Cache-Control", "no-cache");
            _ = headers.GetValues("Cache-Control");
            headers.Add("Cache-Control", "no-store");
            headers.Add("Cache-Control", "max-age=0");

            Assert.AreEqual("no-cache, no-store, max-age=0", headers.GetCombined("Cache-Control"));
            Assert.AreEqual(3, headers.Count(kvp => kvp.Key == "Cache-Control"));
        }
    }
}
