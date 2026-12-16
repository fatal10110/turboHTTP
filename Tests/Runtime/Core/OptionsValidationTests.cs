using System;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Transport.Connection;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #557: the <see cref="UHttpClient"/> constructor validates the options snapshot once.
    /// #570: request timeouts are validated where they are set (WithTimeout, the public request
    /// constructor, <see cref="UHttpClientOptions.DefaultTimeout"/>), not when CancelAfter rejects them
    /// at send time.
    /// #519: <see cref="HappyEyeballsOptions"/> delays below the RFC 8305 section 5 floor of 10 ms are
    /// applied as 10 ms.
    /// </summary>
    [TestFixture]
    public class OptionsValidationTests
    {
        private static readonly Uri Target = new Uri("https://example.test/");

        // ---- #557 ----

        [TestCase("api.example.com")]
        [TestCase("/api")]
        [TestCase("https://")]
        [TestCase("ftp://example.com/")]
        [TestCase("ws://example.com/")]
        public void Constructor_InvalidBaseUrl_Throws(string baseUrl)
        {
            var transport = new MockTransport();
            var ex = Assert.Throws<ArgumentException>(() =>
                new UHttpClient(new UHttpClientOptions { BaseUrl = baseUrl, Transport = transport }));

            Assert.AreEqual("options", ex.ParamName);
            // A BaseUrl may carry user info or tokens: it is never echoed.
            StringAssert.DoesNotContain(baseUrl, ex.Message);
        }

        [TestCase("https://api.example.com")]
        [TestCase("http://api.example.com/v1/")]
        [TestCase("HTTPS://API.EXAMPLE.COM/v1")]
        public void Constructor_HttpBaseUrl_ResolvesRelativeRequests(string baseUrl)
        {
            using var client = new UHttpClient(new UHttpClientOptions { BaseUrl = baseUrl });

            using var request = client.Get("/items");

            Assert.AreEqual("api.example.com", request.Uri.Host);
            StringAssert.EndsWith("/items", request.Uri.AbsolutePath);
        }

        [Test]
        public void Constructor_EmptyBaseUrl_RelativeRequestStillNeedsBaseUrl()
        {
            using var client = new UHttpClient(new UHttpClientOptions { BaseUrl = string.Empty });

            Assert.Throws<InvalidOperationException>(() => client.Get("/items"));
        }

        [Test]
        public void Constructor_PluginShutdownTimeoutNegative_Throws()
        {
            var options = new UHttpClientOptions { PluginShutdownTimeout = TimeSpan.FromSeconds(-5) };

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => new UHttpClient(options));
            StringAssert.Contains("PluginShutdownTimeout", ex.Message);
        }

        [Test]
        public void Constructor_PluginShutdownTimeoutOutOfRange_Throws()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new UHttpClient(new UHttpClientOptions { PluginShutdownTimeout = TimeSpan.Zero }));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new UHttpClient(new UHttpClientOptions { PluginShutdownTimeout = TimeSpan.MaxValue }));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new UHttpClient(new UHttpClientOptions { PluginShutdownTimeout = TimeSpan.FromDays(30) }));
        }

        [Test]
        public void Constructor_PluginShutdownTimeoutInfinite_IsAccepted()
        {
            using var client = new UHttpClient(new UHttpClientOptions
            {
                PluginShutdownTimeout = Timeout.InfiniteTimeSpan
            });

            Assert.AreEqual(Timeout.InfiniteTimeSpan, client.GetOptionsSnapshot().PluginShutdownTimeout);
        }

        [Test]
        public void Constructor_InvalidProxy_Throws()
        {
            Assert.Throws<ArgumentException>(() => new UHttpClient(new UHttpClientOptions
            {
                Proxy = new ProxySettings { Address = new Uri("https://proxy.example:8443") }
            }));
            Assert.Throws<ArgumentException>(() => new UHttpClient(new UHttpClientOptions
            {
                Proxy = new ProxySettings { Credentials = new System.Net.NetworkCredential("user", "pass") }
            }));
        }

        // ---- #570 ----

        private static readonly TimeSpan[] RejectedTimeouts =
        {
            TimeSpan.MaxValue,
            TimeSpan.FromDays(30),
            TimeSpan.FromMilliseconds((double)int.MaxValue + 1),
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(-5),
            TimeSpan.MinValue,
        };

        private static readonly TimeSpan[] AcceptedTimeouts =
        {
            Timeout.InfiniteTimeSpan,
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromMilliseconds(int.MaxValue),
        };

        [TestCaseSource(nameof(RejectedTimeouts))]
        public void WithTimeout_OutOfRange_ThrowsAndKeepsTheTimeout(TimeSpan timeout)
        {
            var request = new UHttpRequest(HttpMethod.GET, Target, timeout: TimeSpan.FromSeconds(7));

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => request.WithTimeout(timeout));

            Assert.AreEqual("timeout", ex.ParamName);
            Assert.AreEqual(TimeSpan.FromSeconds(7), request.Timeout);
        }

        [TestCaseSource(nameof(AcceptedTimeouts))]
        public void WithTimeout_InRange_IsApplied(TimeSpan timeout)
        {
            var request = new UHttpRequest(HttpMethod.GET, Target);

            Assert.AreSame(request, request.WithTimeout(timeout));
            Assert.AreEqual(timeout, request.Timeout);
        }

        [TestCaseSource(nameof(RejectedTimeouts))]
        public void RequestConstructor_OutOfRangeTimeout_Throws(TimeSpan timeout)
        {
            var ex = Assert.Throws<ArgumentOutOfRangeException>(() =>
                new UHttpRequest(HttpMethod.GET, Target, timeout: timeout));

            Assert.AreEqual("timeout", ex.ParamName);
        }

        [TestCaseSource(nameof(AcceptedTimeouts))]
        public void RequestConstructor_InRangeTimeout_IsApplied(TimeSpan timeout)
        {
            var request = new UHttpRequest(HttpMethod.GET, Target, timeout: timeout);

            Assert.AreEqual(timeout, request.Timeout);
        }

        [Test]
        public void RequestConstructor_NoTimeout_KeepsTheDefault()
        {
            var request = new UHttpRequest(HttpMethod.GET, Target);

            Assert.AreEqual(TimeSpan.FromSeconds(30), request.Timeout);
        }

        [TestCaseSource(nameof(RejectedTimeouts))]
        public void DefaultTimeoutSetter_OutOfRange_ThrowsAndKeepsTheValue(TimeSpan timeout)
        {
            var options = new UHttpClientOptions();
            var before = options.DefaultTimeout;

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => options.DefaultTimeout = timeout);

            Assert.AreEqual("value", ex.ParamName);
            Assert.AreEqual(before, options.DefaultTimeout);
        }

        [TestCaseSource(nameof(AcceptedTimeouts))]
        public void DefaultTimeoutSetter_InRange_ReachesClientRequests(TimeSpan timeout)
        {
            using var client = new UHttpClient(new UHttpClientOptions { DefaultTimeout = timeout });

            using var request = client.Get("https://example.test/");

            Assert.AreEqual(timeout, request.Timeout);
        }

        // ---- #519 ----

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(9)]
        public void HappyEyeballsDelaysBelow10ms_AreValidAndAppliedAs10ms(int milliseconds)
        {
            var options = new HappyEyeballsOptions
            {
                FamilyStaggerDelay = TimeSpan.FromMilliseconds(milliseconds),
                AttemptSpacingDelay = TimeSpan.FromMilliseconds(milliseconds),
            };

            Assert.DoesNotThrow(options.Validate);
            Assert.AreEqual(TimeSpan.FromMilliseconds(10), options.EffectiveFamilyStaggerDelay);
            Assert.AreEqual(TimeSpan.FromMilliseconds(10), options.EffectiveAttemptSpacingDelay);
            // The configured values are reported as set.
            Assert.AreEqual(TimeSpan.FromMilliseconds(milliseconds), options.FamilyStaggerDelay);
        }

        [Test]
        public void HappyEyeballsDelaysAtOrAbove10ms_AreAppliedUnchanged()
        {
            var options = new HappyEyeballsOptions
            {
                FamilyStaggerDelay = TimeSpan.FromMilliseconds(10),
                AttemptSpacingDelay = TimeSpan.FromMilliseconds(250),
            };

            Assert.AreEqual(TimeSpan.FromMilliseconds(10), options.EffectiveFamilyStaggerDelay);
            Assert.AreEqual(TimeSpan.FromMilliseconds(250), options.EffectiveAttemptSpacingDelay);
            var defaults = new HappyEyeballsOptions();
            Assert.AreEqual(TimeSpan.FromMilliseconds(250), defaults.EffectiveFamilyStaggerDelay);
            Assert.AreEqual(TimeSpan.FromMilliseconds(125), defaults.EffectiveAttemptSpacingDelay);
        }

        [Test]
        public void HappyEyeballsNegativeDelay_StillFailsValidate()
        {
            var options = new HappyEyeballsOptions { AttemptSpacingDelay = TimeSpan.FromMilliseconds(-1) };

            Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        }
    }
}
