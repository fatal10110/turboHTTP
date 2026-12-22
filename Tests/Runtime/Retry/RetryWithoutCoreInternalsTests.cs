using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Retry;

namespace TurboHTTP.Tests.Retry
{
    /// <summary>
    /// The Retry module uses only Core's public API (#76): what it copied from Core's internals keeps the
    /// behavior of the original.
    /// </summary>
    [TestFixture]
    public class RetryWithoutCoreInternalsTests
    {
        [Test]
        public void Core_GrantsRetryNoInternals()
        {
            // A stripped player build may hold no such attributes at all, so an empty list is not a failure.
            var friends = typeof(UHttpRequest).Assembly
                .GetCustomAttributes(typeof(InternalsVisibleToAttribute), inherit: false)
                .Cast<InternalsVisibleToAttribute>()
                .Select(grant => grant.AssemblyName)
                .ToArray();

            CollectionAssert.DoesNotContain(friends, "TurboHTTP.Retry");
        }

        [Test]
        public void DefaultStatusSet_IsTheOneIsRetryableUses()
        {
            var policy = new RetryPolicy();
            for (int code = 100; code < 600; code++)
            {
                var error = new UHttpError(UHttpErrorType.HttpError, "status", null, (HttpStatusCode)code);

                Assert.AreEqual(error.IsRetryable(), policy.IsRetryableStatus(code), "status " + code);
            }
        }

        [Test]
        public void RetryJitter_StaysInUnitInterval_AndVaries()
        {
            var seen = new HashSet<double>();
            for (int i = 0; i < 256; i++)
            {
                double value = RetryJitter.NextDouble();
                Assert.That(value, Is.GreaterThanOrEqualTo(0d).And.LessThan(1d));
                seen.Add(value);
            }

            Assert.That(seen.Count, Is.GreaterThan(1));
        }
    }
}
