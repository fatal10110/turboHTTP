using System;
using System.Collections.Generic;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Files;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// <c>WithJsonBody</c> and <see cref="MultipartFormDataBuilder.ApplyTo"/> reject a null or disposed
    /// request before they rent a pooled buffer, and never leak the detached body owner (#1035).
    /// Every test asserts a zero <see cref="ByteArrayPool"/> outstanding-count delta.
    /// </summary>
    public class JsonBodyOwnershipTests
    {
        private long _baseline;

        private static long Active() => ByteArrayPool.GetDiagnostics().ActiveCount;

        [SetUp]
        public void SetUp()
        {
            // Drain finalizers of earlier tests' abandoned buffers so they cannot shift the delta.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            _baseline = Active();
        }

        private void AssertNoPoolDelta()
        {
            Assert.That(Active() - _baseline, Is.EqualTo(0), "the pooled body buffer must not leak");
        }

        private static UHttpRequest DisposedRequest()
        {
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/api"));
            request.Dispose();
            return request;
        }

        private static readonly Dictionary<string, object> Payload = new Dictionary<string, object>
        {
            ["name"] = new string('x', 4096),
        };

        [Test]
        public void WithJsonBody_String_DisposedRequest_ThrowsWithoutLeak()
        {
            var request = DisposedRequest();
            Assert.Throws<ObjectDisposedException>(() => request.WithJsonBody("{\"a\":\"" + new string('x', 4096) + "\"}"));
            AssertNoPoolDelta();
        }

        [Test]
        public void WithJsonBody_Value_DisposedRequest_ThrowsWithoutLeak()
        {
            var request = DisposedRequest();
            Assert.Throws<ObjectDisposedException>(() => request.WithJsonBody(Payload));
            AssertNoPoolDelta();
        }

        [Test]
        public void WithJsonBody_ValueAndSerializer_DisposedRequest_ThrowsWithoutLeak()
        {
            var request = DisposedRequest();
            Assert.Throws<ObjectDisposedException>(() => request.WithJsonBody(Payload, LiteJsonSerializer.Instance));
            AssertNoPoolDelta();
        }

        [Test]
        public void WithJsonBody_NullRequest_ThrowsArgumentNull()
        {
            UHttpRequest request = null;
            Assert.Throws<ArgumentNullException>(() => request.WithJsonBody("{}"));
            Assert.Throws<ArgumentNullException>(() => request.WithJsonBody(Payload));
            Assert.Throws<ArgumentNullException>(() => request.WithJsonBody(Payload, LiteJsonSerializer.Instance));
            AssertNoPoolDelta();
        }

        [Test]
        public void MultipartApplyTo_DisposedRequest_ThrowsWithoutLeak()
        {
            var builder = new MultipartFormDataBuilder("bound");
            builder.AddField("name", new string('x', 4096));

            var request = DisposedRequest();
            Assert.Throws<ObjectDisposedException>(() => builder.ApplyTo(request));
            AssertNoPoolDelta();
        }

        [Test]
        public void WithJsonBody_LiveRequest_TransfersOwnershipOnce()
        {
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/api"));
            request.WithJsonBody(Payload);
            Assert.That(Active() - _baseline, Is.GreaterThan(0), "the request holds the pooled body");
            Assert.That(request.Headers.Get("Content-Type"), Does.StartWith("application/json"));

            request.Dispose();
            AssertNoPoolDelta();
        }
    }
}
