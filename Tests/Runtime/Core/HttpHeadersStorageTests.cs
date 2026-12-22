using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// The inline single value of <see cref="HttpHeaders"/> and its struct walks (#523, #819) behave exactly
    /// like the per-name lists and the public enumerators.
    /// </summary>
    [TestFixture]
    public sealed class HttpHeadersStorageTests
    {
        [Test]
        public void GetValues_SingleValue_IsAReadOnlySnapshot()
        {
            var headers = new HttpHeaders();
            headers.Add("X-One", "a");

            var values = headers.GetValues("x-one");
            headers.Add("X-One", "b");
            headers.Set("X-One", "c");

            Assert.AreEqual(1, values.Count);
            Assert.AreEqual("a", values[0]);
            CollectionAssert.AreEqual(new[] { "a" }, values.ToArray());
            Assert.IsNotInstanceOf<IList<string>>(values);
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = values[1]);
            Assert.Throws<ArgumentOutOfRangeException>(() => _ = values[-1]);
        }

        [Test]
        public void Add_GrowsFromOneValueToMany_KeepingOrderAndEarlierSnapshots()
        {
            var headers = new HttpHeaders();
            var snapshots = new List<IReadOnlyList<string>>();
            var expected = new List<string>();
            for (int i = 0; i < 6; i++)
            {
                expected.Add("v" + i);
                headers.Add("X-Many", "v" + i);
                snapshots.Add(headers.GetValues("X-Many"));
            }

            for (int i = 0; i < snapshots.Count; i++)
                CollectionAssert.AreEqual(expected.Take(i + 1).ToArray(), snapshots[i].ToArray());
            Assert.AreEqual("v0", headers.Get("X-Many"));
            Assert.AreEqual("v0, v1, v2, v3, v4, v5", headers.GetCombined("X-Many"));
        }

        [Test]
        public void Clone_OneAndManyValues_IsIndependentBothWays()
        {
            var source = new HttpHeaders();
            source.Add("X-One", "1");
            source.Add("X-Two", "1");
            source.Add("X-Two", "2");

            var clone = source.Clone();
            clone.Add("X-One", "clone");
            clone.Add("X-Two", "clone");
            source.Add("X-One", "source");
            source.Add("X-Two", "source");

            CollectionAssert.AreEqual(new[] { "1", "clone" }, clone.GetValues("X-One").ToArray());
            CollectionAssert.AreEqual(new[] { "1", "2", "clone" }, clone.GetValues("X-Two").ToArray());
            CollectionAssert.AreEqual(new[] { "1", "source" }, source.GetValues("X-One").ToArray());
            CollectionAssert.AreEqual(new[] { "1", "2", "source" }, source.GetValues("X-Two").ToArray());
        }

        [TestCase(1, 1)]
        [TestCase(1, 3)]
        [TestCase(3, 1)]
        [TestCase(3, 3)]
        public void AddRequestFields_AppendsAndLeavesTheSourceAlone(int existing, int added)
        {
            var target = HttpHeaders.CreateRequestFields();
            var source = new HttpHeaders();
            for (int i = 0; i < existing; i++)
                target.Add("X-Test", "t" + i);
            for (int i = 0; i < added; i++)
                source.Add("X-Test", "s" + i);
            source.Add("X-New", "n");

            target.AddRequestFields(source);
            target.Add("X-New", "later");

            var sourceValues = Enumerable.Range(0, added).Select(i => "s" + i).ToArray();
            var expected = Enumerable.Range(0, existing).Select(i => "t" + i).Concat(sourceValues).ToArray();
            CollectionAssert.AreEqual(expected, target.GetValues("X-Test").ToArray());
            CollectionAssert.AreEqual(new[] { "n", "later" }, target.GetValues("X-New").ToArray());
            CollectionAssert.AreEqual(sourceValues, source.GetValues("X-Test").ToArray());
            CollectionAssert.AreEqual(new[] { "n" }, source.GetValues("X-New").ToArray());
        }

        [Test]
        public void FieldsAndPairs_MatchThePublicEnumerators_AlsoAfterRemovals()
        {
            var headers = new HttpHeaders(3);
            AssertWalksMatch(headers);

            headers.Add("X-A", "1");
            headers.Add("x-b", "1");
            headers.Add("X-B", "2");
            headers.Add("X-C", string.Empty);
            headers.Add("X-a", "2");
            headers.Add("X-D", "1");
            CollectionAssert.AreEqual(new[] { "X-A", "x-b", "X-C", "X-D" }, headers.Names.ToArray());
            CollectionAssert.AreEqual(
                new[] { "X-A=1", "X-A=2", "x-b=1", "x-b=2", "X-C=", "X-D=1" },
                headers.Select(pair => pair.Key + "=" + pair.Value).ToArray());
            AssertWalksMatch(headers);
            AssertWalksMatch(headers.Clone());

            headers.Remove("X-B");
            headers.Add("X-E", "1");
            AssertWalksMatch(headers);
            CollectionAssert.AreEqual(headers.Names.ToArray(), headers.Clone().Names.ToArray());

            headers.Clear();
            AssertWalksMatch(headers);
            AssertWalksMatch(HttpHeaders.Empty);
        }

        // The field lines of one header, separated by "|"; null is an absent header.
        [TestCase(null)]
        [TestCase("")]
        [TestCase("a")]
        [TestCase(" a ,, \"x,y\"\t")]
        [TestCase("close|keep-alive")]
        [TestCase("a, b||CLOSE")]
        [TestCase("7")]
        [TestCase("7, 7")]
        [TestCase("7,")]
        [TestCase("7|7")]
        [TestCase("7|8")]
        [TestCase("7|")]
        public void GetFieldValues_ReadsLikeGetValues(string joinedLines)
        {
            var lines = joinedLines?.Split('|') ?? Array.Empty<string>();
            var headers = new HttpHeaders();
            headers.Add("X-Other", "other");
            foreach (var line in lines)
                headers.Add("X-Test", line);

            var expected = headers.GetValues("X-Test");
            var actual = headers.GetFieldValues("x-test");

            var values = new List<string>();
            for (int i = 0; i < actual.Count; i++)
                values.Add(actual[i]);
            CollectionAssert.AreEqual(lines, values);

            var expectedMembers = new HttpFieldListTokenizer(expected);
            var actualMembers = new HttpFieldListTokenizer(actual);
            while (expectedMembers.MoveNext())
            {
                Assert.IsTrue(actualMembers.MoveNext());
                Assert.AreEqual(expectedMembers.Current.ToString(), actualMembers.Current.ToString());
            }

            Assert.IsFalse(actualMembers.MoveNext());
            Assert.AreEqual(expectedMembers.SkippedEmptyMember, actualMembers.SkippedEmptyMember);
            Assert.AreEqual(
                HttpFieldList.ContainsToken(expected, "close"), HttpFieldList.ContainsToken(actual, "close"));
            Assert.AreEqual(
                HttpFieldList.ParseContentLength(expected, out var expectedLength),
                HttpFieldList.ParseContentLength(actual, out var actualLength));
            Assert.AreEqual(expectedLength, actualLength);
        }

        [Test]
        public void Empty_StaysFrozen()
        {
            Assert.Throws<InvalidOperationException>(() => HttpHeaders.Empty.Set("X-Test", "v"));
            Assert.Throws<InvalidOperationException>(() => HttpHeaders.Empty.Add("X-Test", "v"));
            Assert.AreEqual(0, HttpHeaders.Empty.Count);
        }

#if NETCOREAPP
        [Test]
        public void FieldsAndPairs_AllocateNothing()
        {
            var headers = new HttpHeaders();
            for (int i = 0; i < 10; i++)
                headers.Add("X-" + i, "v");
            headers.Add("X-9", "second");

            int length = 0;
            Assert.AreEqual(0, ThreadAllocations.PerRun(() =>
            {
                foreach (var field in headers.Fields)
                {
                    var values = field.Values;
                    for (int i = 0; i < values.Count; i++)
                        length += field.Name.Length + values[i].Length;
                }
            }), "Fields");
            Assert.AreEqual(0, ThreadAllocations.PerRun(() =>
            {
                foreach (var pair in headers.Pairs)
                    length += pair.Key.Length + pair.Value.Length;
            }), "Pairs");
            Assert.Greater(length, 0);
        }

        [Test]
        public void GetFieldValues_LookupAndTokenizer_AllocateNothing()
        {
            var headers = new HttpHeaders();
            headers.Add("X-One", "a, b");
            headers.Add("X-Many", "a");
            headers.Add("X-Many", "b, c");

            int members = 0;
            Assert.AreEqual(0, ThreadAllocations.PerRun(() =>
            {
                members = CountMembers(headers, "X-Absent") + (10 * CountMembers(headers, "X-One")) +
                    (100 * CountMembers(headers, "X-Many"));
            }));
            Assert.AreEqual(320, members);
        }

        private static int CountMembers(HttpHeaders headers, string name)
        {
            int count = 0;
            var tokenizer = new HttpFieldListTokenizer(headers.GetFieldValues(name));
            while (tokenizer.MoveNext())
                count++;
            return count;
        }
#endif

        private static void AssertWalksMatch(HttpHeaders headers)
        {
            var names = new List<string>();
            var fieldPairs = new List<KeyValuePair<string, string>>();
            foreach (var field in headers.Fields)
            {
                names.Add(field.Name);
                for (int i = 0; i < field.Values.Count; i++)
                    fieldPairs.Add(new KeyValuePair<string, string>(field.Name, field.Values[i]));
            }

            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var pair in headers.Pairs)
                pairs.Add(pair);

            var expected = headers.ToArray();
            CollectionAssert.AreEqual(headers.Names.ToArray(), names);
            CollectionAssert.AreEqual(expected, fieldPairs);
            CollectionAssert.AreEqual(expected, pairs);
        }
    }
}
