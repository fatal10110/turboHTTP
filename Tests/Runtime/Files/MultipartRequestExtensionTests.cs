using System;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Files;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// <see cref="FileRequestBuilderExtensions.WithMultipartBody"/> is the fluent form of
    /// <see cref="MultipartFormDataBuilder.ApplyTo"/> (#1028): same body, same Content-Type, same
    /// argument and disposed-request handling, and it returns the request.
    /// </summary>
    public class MultipartRequestExtensionTests
    {
        [Test]
        public void WithMultipartBody_SetsBuiltBodyAndContentType_AndReturnsRequest()
        {
            var builder = new MultipartFormDataBuilder("extbnd");
            builder.AddField("name", "value");
            builder.AddFile("file", "a.bin", new byte[] { 1, 2, 3 }, "application/octet-stream");

            using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/upload"));
            var returned = request.WithMultipartBody(builder);

            Assert.AreSame(request, returned);
            Assert.AreEqual(builder.GetContentType(), request.Headers.Get("Content-Type"));
            Assert.IsTrue(request.TryGetBufferedContent(out var body));
            Assert.AreEqual(builder.Build(), body.ToArray());
        }

        [Test]
        public void WithMultipartBody_MatchesApplyTo()
        {
            var builder = new MultipartFormDataBuilder("samebnd");
            builder.AddField("a", "1");

            using var viaExtension = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/upload"));
            using var viaApplyTo = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/upload"));
            viaExtension.WithMultipartBody(builder);
            builder.ApplyTo(viaApplyTo);

            Assert.AreEqual(viaApplyTo.Headers.Get("Content-Type"), viaExtension.Headers.Get("Content-Type"));
            Assert.IsTrue(viaExtension.TryGetBufferedContent(out var a));
            Assert.IsTrue(viaApplyTo.TryGetBufferedContent(out var b));
            Assert.AreEqual(b.ToArray(), a.ToArray());
        }

        [Test]
        public void WithMultipartBody_NullArguments_Throw()
        {
            var builder = new MultipartFormDataBuilder("nullbnd");
            UHttpRequest nullRequest = null;
            var ex = Assert.Throws<ArgumentNullException>(() => nullRequest.WithMultipartBody(builder));
            Assert.AreEqual("request", ex.ParamName);

            using var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/upload"));
            ex = Assert.Throws<ArgumentNullException>(() => request.WithMultipartBody(null));
            Assert.AreEqual("builder", ex.ParamName);
            Assert.IsNull(request.Headers.Get("Content-Type"));
        }

        [Test]
        public void WithMultipartBody_DisposedRequest_ThrowsWithoutLeak()
        {
            // Drain finalizers of earlier tests' abandoned buffers so they cannot shift the delta.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long baseline = ByteArrayPool.GetDiagnostics().ActiveCount;

            var builder = new MultipartFormDataBuilder("dispbnd");
            builder.AddField("name", new string('x', 4096));
            var request = new UHttpRequest(HttpMethod.POST, new Uri("https://test.com/upload"));
            request.Dispose();

            Assert.Throws<ObjectDisposedException>(() => request.WithMultipartBody(builder));
            Assert.AreEqual(baseline, ByteArrayPool.GetDiagnostics().ActiveCount, "no pooled body may leak");
        }

        [Test]
        public void WithMultipartBody_DelimiterInPayload_ThrowsAndLeavesRequestUnchanged()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("comment", "hello\r\n--bnd\r\nContent-Disposition: form-data; name=\"admin\"\r\n\r\ntrue");

            var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport() });
            using var request = client.Post("https://test.com/upload");

            Assert.Throws<InvalidOperationException>(() => request.WithMultipartBody(builder));
            Assert.IsNull(request.Headers.Get("Content-Type"));
        }

        [Test]
        public void FileRequestBody_DoesNotOverrideGetHashCode()
        {
            // The override only repeated object.GetHashCode (reference identity) without an Equals.
            var declared = typeof(FileRequestBody).GetMethod(
                nameof(GetHashCode),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null);
            Assert.IsNull(declared);
        }
    }
}
