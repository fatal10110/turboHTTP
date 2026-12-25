using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #1722: a transport disposed while an HTTP/2 request waits for its response head, or while a streamed
    /// body is read, is a <see cref="UHttpErrorType.NetworkError"/>, never Unknown and never a raw
    /// <see cref="ObjectDisposedException"/> (the buffered body is covered by
    /// <see cref="TransportDispose_AfterFirstBodyBytes_BufferedDispatch_IsNetworkError"/>).
    /// </summary>
    public partial class RawSocketTransportHttp2ConnectionManagementTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void TransportDispose_BeforeTheResponseHead_IsNetworkError(bool idempotent)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                var requestReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                harness.AddIdleConnection(
                    (codec, ct) => ServeAsync(codec, (c, request) =>
                    {
                        requestReceived.TrySetResult(true);
                        return Task.CompletedTask;
                    }, ct),
                    cts.Token);

                using var client = NewClient(harness);
                var url = $"https://{Host}:{Port}/head";
                var request = idempotent ? client.Get(url) : client.Post(url).WithBody(new byte[16]);
                var send = CaptureAsync(() => client.SendBufferedAsync(request, cts.Token));
                await requestReceived.Task;

                harness.Transport.Dispose();

                AssertDisposedNetworkError(await send);
                Assert.IsFalse(cts.IsCancellationRequested);
            });
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TransportDispose_StreamedBody_IsNetworkError(bool readPending)
        {
            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(20000);
                using var harness = new Harness();
                harness.AddIdleConnection(
                    (codec, ct) => ServeAsync(codec, (c, request) => WriteResponseHeadersAsync(c, request.StreamId, ct), ct),
                    cts.Token);

                using var client = NewClient(harness);
                await using var response = await client.SendStreamingAsync(client.Get($"https://{Host}:{Port}/stream"), cts.Token);

                Task<int> Read() => response.Body.ReadAsync(new byte[16], 0, 16, CancellationToken.None);
                Task<int> read = null;
                if (readPending)
                {
                    read = Read();
                    Assert.IsFalse(read.IsCompleted, "no body byte was sent");
                }

                harness.Transport.Dispose();

                AssertDisposedNetworkError(await CaptureAsync(() => read ?? Read()));
                Assert.IsFalse(cts.IsCancellationRequested);
            });
        }

        private static void AssertDisposedNetworkError(Exception failure)
        {
            Assert.IsInstanceOf<UHttpException>(failure, failure?.ToString());
            var error = ((UHttpException)failure).HttpError;
            Assert.AreEqual(UHttpErrorType.NetworkError, error.Type, failure.ToString());
            StringAssert.Contains("dispose", failure.ToString());
        }
    }
}
