using System.IO;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// Fixed-seed mutation tests for ConnectReplyReader, the proxy's reply to CONNECT (RFC 9110 Section 9.3.6,
    /// RFC 9112 Sections 4-6), the Unity mirror of the <c>connect-reply</c> target in Tools~/fuzz/Targets.cs
    /// (#901). Only UHttpException may escape; an interim status as the final reply or a negative
    /// Content-Length is a defect.
    /// </summary>
    [TestFixture]
    public class ConnectReplyFuzzRegressionTests
    {
        private const int Iterations = 2000;
        private const int MaxLength = 2048;

        // Raw replies, as in Tools~/fuzz/Seeds.cs (from ConnectReplyTests and the proxy tests).
        private static readonly byte[][] Seeds =
        {
            SeededMutator.Ascii("HTTP/1.1 200 Connection Established\r\n\r\nTUNNEL"),
            SeededMutator.Ascii("HTTP/1.1 103 Early Hints\r\nLink: </a.css>; rel=preload\r\n\r\nHTTP/1.1 200 Connection Established\r\n\r\nTUNNEL"),
            SeededMutator.Ascii("HTTP/1.1 101 Switching Protocols\r\nUpgrade: x\r\n\r\nrest"),
            SeededMutator.Ascii("HTTP/1.1 407 Auth\r\nX-A: first\r\n  folded\r\n\tmore \r\n \r\nX-B: b\r\n\r\ntunnel"),
            SeededMutator.Ascii("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"proxy\"\r\nContent-Length: 4\r\n\r\nnope"),
            SeededMutator.Ascii("HTTP/1.0 407 Proxy Authentication Required\r\nConnection: keep-alive\r\nContent-Length: 0\r\n\r\n"),
            SeededMutator.Ascii("HTTP/1.1 407 X\r\nContent-Length: 5, 5\r\nContent-Length: 5\r\n\r\nhello"),
            SeededMutator.Ascii("HTTP/1.1 407 X\r\nTransfer-Encoding: gzip, chunked\r\n\r\n0\r\n\r\n"),
            SeededMutator.Ascii("HTTP/1.1 502 Bad Gateway\r\nConnection: keep-alive\r\nConnection: close\r\n\r\n"),
        };

        [Test]
        public void ReadAsync_MutatedReplies_FailOnlyWithUHttpException()
        {
            AssertAsync.Run(() => SeededMutator.RunAsync("connect-reply", 901, Iterations, MaxLength, Seeds, async data =>
            {
                using (var stream = new MemoryStream(data, writable: false))
                {
                    ConnectReply reply;
                    try
                    {
                        reply = await ConnectReplyReader.ReadAsync(new ReadAheadStream(stream), CancellationToken.None);
                    }
                    catch (UHttpException ex)
                    {
                        Assert.IsNotNull(ex.HttpError);
                        return;
                    }

                    Assert.IsTrue(reply.StatusCode == 101 || (reply.StatusCode >= 200 && reply.StatusCode <= 999),
                        "final CONNECT reply with status " + reply.StatusCode);
                    if (reply.TryGetContentLength(out long length))
                        Assert.GreaterOrEqual(length, 0L);
                    _ = reply.HasTransferCoding;
                    _ = reply.CanRetryOnSameConnection;
                }
            }));
        }
    }
}
