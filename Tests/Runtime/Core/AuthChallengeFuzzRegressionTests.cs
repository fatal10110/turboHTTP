using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// Fixed-seed mutation tests for AuthChallengeParser over WWW-Authenticate / Proxy-Authenticate field
    /// values (RFC 9110 Sections 11.6.1, 11.7.1), the Unity mirror of the <c>auth-challenge</c> target in
    /// Tools~/fuzz/Targets.cs (#901). The parser is total: an exception, an answer that depends on the
    /// scheme's case (Section 11.1) or a match on values that do not contain the scheme is a defect.
    /// </summary>
    [TestFixture]
    public class AuthChallengeFuzzRegressionTests
    {
        private const int Iterations = 2000;
        private const int MaxLength = 1024;

        // [scheme][field values], separated by LF, as in Tools~/fuzz/Seeds.cs.
        private static readonly byte[][] Seeds =
        {
            SeededMutator.Ascii("Basic\nBasic realm=\"simple\""),
            SeededMutator.Ascii("Basic\nNewauth realm=\"apps\", type=1, title=\"Login to \\\"apps\\\"\", Basic realm=\"simple\""),
            SeededMutator.Ascii("Basic\nDigest realm=\"a\", qop=\"auth\", Basic realm=\"b\""),
            SeededMutator.Ascii("Basic\nDigest realm=\"x, Basic\", qop=auth"),
            SeededMutator.Ascii("Negotiate\nNegotiate YIIBhgYGKwYBBQUCoIIBejCCAXagGDAWBgkqhkiG9xIBAgIGCSqGSIb3EgECAg=="),
            SeededMutator.Ascii("basic\nBASIC realm=x"),
            SeededMutator.Ascii("Basic\nBasicX realm=\"a\"\nrealm=Basic, basic=\"x\""),
        };

        [Test]
        public void OffersScheme_MutatedChallenges_IsTotalAndCaseInsensitive()
        {
            AssertAsync.Run(() => SeededMutator.RunAsync("auth-challenge", 901, Iterations, MaxLength, Seeds, data =>
            {
                var lines = SeededMutator.Lines(data, 0);
                if (lines.Count == 0)
                    return Task.CompletedTask;

                string scheme = lines[0];
                var values = lines.GetRange(1, lines.Count - 1);
                bool offered = AuthChallengeParser.OffersScheme(values, scheme);
                if (offered)
                    Assert.IsTrue(values.Exists(v => v.IndexOf(scheme, StringComparison.OrdinalIgnoreCase) >= 0), "matched a scheme no value contains");
                if (IsAscii(scheme))
                {
                    Assert.AreEqual(offered, AuthChallengeParser.OffersScheme(values, scheme.ToUpperInvariant()), "upper-case scheme");
                    Assert.AreEqual(offered, AuthChallengeParser.OffersScheme(values, scheme.ToLowerInvariant()), "lower-case scheme");
                }

                return Task.CompletedTask;
            }));
        }

        private static bool IsAscii(string text)
        {
            foreach (char c in text)
            {
                if (c > 0x7F)
                    return false;
            }

            return true;
        }
    }
}
