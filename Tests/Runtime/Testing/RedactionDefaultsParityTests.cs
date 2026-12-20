using NUnit.Framework;
using TurboHTTP.Core.Internal;
using TurboHTTP.Observability;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1082: Observability (logs, HTTP Monitor), JSON (error-body copies) and Testing (recordings) redact the
    /// same default headers, body fields and query parameters with the same placeholder, all taken from the
    /// Core tables (<see cref="SensitiveHeaders"/>, <see cref="RedactionDefaults"/>).
    /// </summary>
    [TestFixture]
    public class RedactionDefaultsParityTests
    {
        private const string Placeholder = "[REDACTED]";

        // Covered only by the shared name pattern (SensitiveHeaders.MatchesPattern), not by the exact list.
        private static readonly string[] PatternHeaders =
        {
            "X-Authorization",
            "X-Access-Token",
            "PRIVATE-TOKEN",
            "Ocp-Apim-Subscription-Key",
            "X-Session-Id"
        };

        [Test]
        public void DefaultHeaderSet_IsRedactedByBothPolicies()
        {
            var recordReplay = RecordReplayRedactionPolicy.CreateDefault();

            CollectionAssert.AreEquivalent(SensitiveHeaders.DefaultNames, RedactionPolicy.DefaultSensitiveHeaderNames);
            CollectionAssert.AreEquivalent(SensitiveHeaders.DefaultNames, recordReplay.HeaderNames);

            foreach (var name in SensitiveHeaders.DefaultNames)
            {
                foreach (var candidate in new[] { name, name.ToLowerInvariant(), name.ToUpperInvariant() })
                {
                    Assert.IsTrue(RedactionPolicy.Default.IsSensitiveHeader(candidate), "Observability: " + candidate);
                    Assert.IsTrue(recordReplay.ShouldRedactHeader(candidate), "RecordReplay: " + candidate);
                }
            }

            foreach (var name in PatternHeaders)
            {
                Assert.IsTrue(RedactionPolicy.Default.IsSensitiveHeader(name), "Observability: " + name);
                Assert.IsTrue(recordReplay.ShouldRedactHeader(name), "RecordReplay: " + name);
            }

            foreach (var name in new[] { "Accept", "Content-Type", "User-Agent" })
            {
                Assert.IsFalse(RedactionPolicy.Default.IsSensitiveHeader(name), "Observability: " + name);
                Assert.IsFalse(recordReplay.ShouldRedactHeader(name), "RecordReplay: " + name);
            }
        }

        [Test]
        public void DefaultBodyAndQueryNames_AreTheSharedCoreTables()
        {
            var recordReplay = RecordReplayRedactionPolicy.CreateDefault();

            // No list may shrink (redaction stays on by default).
            Assert.AreEqual(12, RedactionDefaults.JsonFieldNames.Length);
            Assert.AreEqual(19, RedactionDefaults.QueryParameterNames.Length);
            CollectionAssert.AreEquivalent(RedactionDefaults.JsonFieldNames, recordReplay.JsonBodyFieldNames);
            CollectionAssert.AreEquivalent(RedactionDefaults.QueryParameterNames, recordReplay.QueryParameterNames);
            Assert.AreSame(RedactionDefaults.JsonFieldNames, MonitorBodyRedaction.DefaultJsonFieldNames);
            Assert.AreSame(RedactionDefaults.QueryParameterNames, MonitorBodyRedaction.DefaultQueryParameterNames);

            foreach (var name in RedactionDefaults.JsonFieldNames)
            {
                Assert.IsTrue(MonitorBodyRedaction.IsSensitiveJsonField(name), "Monitor JSON: " + name);
                Assert.IsTrue(MonitorBodyRedaction.IsSensitiveFormField(name), "Monitor form: " + name);
                Assert.IsTrue(recordReplay.ShouldRedactJsonField(name), "RecordReplay JSON: " + name);
                Assert.IsTrue(recordReplay.ShouldRedactFormField(name), "RecordReplay form: " + name);
            }

            foreach (var name in RedactionDefaults.QueryParameterNames)
            {
                Assert.IsTrue(MonitorBodyRedaction.IsSensitiveFormField(name), "Monitor form: " + name);
                Assert.IsTrue(recordReplay.ShouldRedactQueryParameter(name), "RecordReplay query: " + name);
                Assert.IsTrue(recordReplay.ShouldRedactFormField(name), "RecordReplay form: " + name);
            }
        }

        [TestCase("access_token", "accesstoken")]
        [TestCase("Access-Token", "accesstoken")]
        [TestCase("X-Amz.Signature ", "xamzsignature")]
        [TestCase("", "")]
        [TestCase(null, "")]
        public void NormalizeFieldName_DropsSeparatorsAndCase(string name, string expected)
        {
            Assert.AreEqual(expected, RedactionDefaults.NormalizeFieldName(name));
        }

        [Test]
        public void Placeholder_IsOneValueEverywhere()
        {
            Assert.AreEqual(Placeholder, RedactionDefaults.Placeholder);
            Assert.AreEqual(Placeholder, RedactionPolicy.RedactedValue);
            Assert.AreEqual(Placeholder, RecordReplayRedactionPolicy.DefaultRedactedValue);
            Assert.AreEqual(Placeholder, RecordReplayRedactionPolicy.CreateDefault().RedactedValue);
            Assert.AreEqual(Placeholder, UrlRedaction.Placeholder);
        }
    }
}
