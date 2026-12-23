using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #521: Http2Options and StreamingOptions use the explicit-set rule of ConnectionPoolOptions (#184):
    /// IsDefault() means "never configured", so assigning a value equal to its default still makes the
    /// client build a dedicated transport. Clone keeps that state; a rejected assignment does not set it.
    /// </summary>
    [TestFixture]
    public class Http2AndStreamingOptionsExplicitSetTests
    {
        [Test]
        public void Untouched_IsDefault_AndCloneStaysDefault()
        {
            Assert.IsTrue(new Http2Options().IsDefault());
            Assert.IsTrue(new Http2Options().Clone().IsDefault());
            Assert.IsTrue(new StreamingOptions().IsDefault());
            Assert.IsTrue(new StreamingOptions().Clone().IsDefault());
        }

        [Test]
        public void Http2Options_AssigningDefaultValue_OfEachOption_IsNotDefault()
        {
            var probe = new Http2Options();
            var setters = new Action<Http2Options>[]
            {
                o => o.Enabled = probe.Enabled,
                o => o.EnablePush = probe.EnablePush,
                o => o.MaxConcurrentStreams = probe.MaxConcurrentStreams,
                o => o.MaxResponseBodySize = probe.MaxResponseBodySize,
                o => o.InitialWindowSize = probe.InitialWindowSize,
                o => o.MaxFrameSize = probe.MaxFrameSize,
                o => o.MaxHeaderListSize = probe.MaxHeaderListSize,
                o => o.MaxDecodedHeaderBytes = probe.MaxDecodedHeaderBytes,
                o => o.PingInterval = probe.PingInterval,
                o => o.PingTimeout = probe.PingTimeout,
                o => o.EnableHttp2ThroughConnectTunnels = probe.EnableHttp2ThroughConnectTunnels,
                o => o.MaxConnectionsPerOrigin = probe.MaxConnectionsPerOrigin,
                o => o.ReuseProbeIdleThreshold = probe.ReuseProbeIdleThreshold,
            };

            for (int i = 0; i < setters.Length; i++)
            {
                var options = new Http2Options();
                setters[i](options);
                Assert.IsFalse(options.IsDefault(), $"Http2Options setter #{i} assigned a default value but IsDefault() stayed true");
                Assert.IsFalse(options.Clone().IsDefault(), $"Http2Options setter #{i}: Clone() lost the explicit-set state");
            }
        }

        [Test]
        public void StreamingOptions_AssigningDefaultValue_OfEachOption_IsNotDefault()
        {
            var probe = new StreamingOptions();
            var setters = new Action<StreamingOptions>[]
            {
                o => o.SmallBufferedRequestThresholdBytes = probe.SmallBufferedRequestThresholdBytes,
                o => o.DefaultStreamingSendBufferBytes = probe.DefaultStreamingSendBufferBytes,
                o => o.DefaultStreamingReceiveBufferBytes = probe.DefaultStreamingReceiveBufferBytes,
                o => o.DefaultHttp2PerStreamReceiveBufferBytes = probe.DefaultHttp2PerStreamReceiveBufferBytes,
                o => o.BufferedDrainReuseThresholdBytes = probe.BufferedDrainReuseThresholdBytes,
                o => o.MaxConnectionBufferedBytes = probe.MaxConnectionBufferedBytes,
                o => o.Http2StallTimeoutSeconds = probe.Http2StallTimeoutSeconds,
                o => o.ExpectContinueTimeoutMs = probe.ExpectContinueTimeoutMs,
                o => o.AutoExpectContinueThresholdBytes = probe.AutoExpectContinueThresholdBytes,
                o => o.StreamingResponseIdleTimeoutMs = probe.StreamingResponseIdleTimeoutMs,
                o => o.MaxHttp11FieldLineBytes = probe.MaxHttp11FieldLineBytes,
                o => o.MaxHttp11HeaderBytes = probe.MaxHttp11HeaderBytes,
                o => o.MaxHttp11TrailerBytes = probe.MaxHttp11TrailerBytes,
                o => o.MaxHttp11InterimResponses = probe.MaxHttp11InterimResponses,
            };

            for (int i = 0; i < setters.Length; i++)
            {
                var options = new StreamingOptions();
                setters[i](options);
                Assert.IsFalse(options.IsDefault(), $"StreamingOptions setter #{i} assigned a default value but IsDefault() stayed true");
                Assert.IsFalse(options.Clone().IsDefault(), $"StreamingOptions setter #{i}: Clone() lost the explicit-set state");
            }
        }

        [Test]
        public void RejectedAssignment_LeavesOptionsDefault()
        {
            var http2 = new Http2Options();
            Assert.Throws<ArgumentOutOfRangeException>(() => http2.InitialWindowSize = 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => http2.MaxFrameSize = 1);
            Assert.IsTrue(http2.IsDefault(), "a rejected value configures nothing");

            var streaming = new StreamingOptions();
            Assert.Throws<ArgumentOutOfRangeException>(() => streaming.MaxConnectionBufferedBytes = 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => streaming.AutoExpectContinueThresholdBytes = -1);
            Assert.IsTrue(streaming.IsDefault(), "a rejected value configures nothing");
        }

        [Test]
        public void Defaults_MatchTheNamedConstants()
        {
            var options = new Http2Options();
            Assert.AreEqual(Http2Options.DefaultMaxConcurrentStreams, options.MaxConcurrentStreams);
            Assert.AreEqual(Http2Options.DefaultMaxResponseBodySize, options.MaxResponseBodySize);
            Assert.AreEqual(Http2Options.DefaultInitialWindowSize, options.InitialWindowSize);
            Assert.AreEqual(Http2Options.DefaultMaxFrameSize, options.MaxFrameSize);
            Assert.AreEqual(Http2Options.DefaultMaxHeaderListSize, options.MaxHeaderListSize);
            Assert.AreEqual(UHttpClientOptions.DefaultHttp2MaxDecodedHeaderBytes, options.MaxDecodedHeaderBytes);
            Assert.AreEqual(Http2Options.DefaultPingInterval, options.PingInterval);
            Assert.AreEqual(Http2Options.DefaultPingTimeout, options.PingTimeout);
            Assert.AreEqual(Http2Options.DefaultMaxConnectionsPerOrigin, options.MaxConnectionsPerOrigin);
            Assert.AreEqual(Http2Options.DefaultReuseProbeIdleThreshold, options.ReuseProbeIdleThreshold);
        }

        [Test]
        public void Http2Options_CarriesNoTestOverrides()
        {
            // #521/#679: test-only tuning lives in an internal transport type, not in the public options.
            var testMembers = typeof(Http2Options)
                .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(p => p.Name.StartsWith("Test", StringComparison.Ordinal))
                .Select(p => p.Name)
                .ToArray();
            CollectionAssert.IsEmpty(testMembers);
        }
    }
}
