using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport.Http2.Helpers;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    /// <summary>
    /// #732: the stream, its body state and its queue are one pooled exchange, and a response body handle belongs to
    /// one rental of it. A handle that is used after its exchange was returned gets the result of an ended body and
    /// never reaches the request that reuses the exchange. The tests play the read loop; every return to the pool is
    /// synchronous, so the pool (last in, first out) hands the same object to the next request.
    /// </summary>
    [TestFixture]
    public sealed class Http2ExchangeReuseTests
    {
        public enum BodyEnd
        {
            Disposed,
            DisposedWhileUnread,
            AbortedByTheTransport,
            StalledThenAborted,
            Detached
        }

        [TestCase(BodyEnd.Disposed)]
        [TestCase(BodyEnd.DisposedWhileUnread)]
        [TestCase(BodyEnd.AbortedByTheTransport)]
        [TestCase(BodyEnd.StalledThenAborted)]
        [TestCase(BodyEnd.Detached)]
        public void StaleHandle_GetsTheEndedBody_AndTheNextResponseIsUntouched(BodyEnd end)
        {
            AssertAsync.Run(async () =>
            {
                using var connection = NewConnection();
                using var first = new Exchange(connection, 1, "first");
                await EndAsync(first.Body, end);
                string idleOutcome = await DescribeEndedBodyAsync(first.Body);

                using var next = new Exchange(connection, 3, "next");
                Assert.AreSame(first.Stream, next.Stream, "the exchange was reused");
                Accept(next.Body, 1, 2, 3);

                // Every member of the old handle, reader and producer side, while the next body is open.
                Assert.AreEqual(idleOutcome, await DescribeEndedBodyAsync(first.Body), "the reuse changes nothing");
                Assert.AreEqual(
                    Http2ResponseBodyEnqueueResult.Aborted,
                    first.Body.TryEnqueueData(new byte[] { 9 }, 0, 1, flowControlledLength: 1),
                    "late DATA");
                Assert.AreEqual(Http2ResponseBodyEnqueueResult.Aborted, first.Body.OnEmptyDataFrame());
                first.Body.SetTrailers(Trailers("stale"));
                first.Body.Fault(new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "stale")));
                first.Body.Complete();
                Assert.IsFalse(first.Body.IsStalled(long.MaxValue, 1));
                first.Body.Abort();
                await first.Body.DisposeAsync();

                await AssertReadsToEndAsync(next.Body, "next", 1, 2, 3);
            });
        }

        [Test]
        public void EndedBody_KeepsReportingItsOwnFault_AfterTheReuse()
        {
            AssertAsync.Run(async () =>
            {
                using var connection = NewConnection();
                using var first = new Exchange(connection, 1, "first");
                await EndAsync(first.Body, BodyEnd.StalledThenAborted);
                using var next = new Exchange(connection, 3, "next");
                next.Body.Fault(new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "next failed")));

                var stalled = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await first.Body.ReadAsync(new byte[4], CancellationToken.None));
                Assert.AreEqual(UHttpErrorType.Timeout, stalled.HttpError.Type);
                await first.Body.DrainAsync(CancellationToken.None); // nothing left to drain (#691)

                // After the caller's own dispose the fault is not reported any more (#691), here too.
                await first.Body.DisposeAsync();
                AssertAsync.ThrowsAsync<ObjectDisposedException>(
                    async () => await first.Body.ReadAsync(new byte[4], CancellationToken.None));

                var failed = AssertAsync.ThrowsAsync<UHttpException>(
                    async () => await next.Body.ReadAsync(new byte[4], CancellationToken.None));
                Assert.AreEqual("next failed", failed.HttpError.Message);
                await next.Body.DisposeAsync();
            });
        }

        [Test]
        public void PendingRead_KeepsTheExchange_UntilItHasItsResult()
        {
            AssertAsync.Run(async () =>
            {
                using var connection = NewConnection();
                using var first = new Exchange(connection, 1, "first");
                var pending = first.Body.ReadAsync(new byte[4], CancellationToken.None).AsTask();
                Assert.IsFalse(pending.IsCompleted);
                Assert.AreEqual(2, LifetimeReferences(first.Stream), "the body's reference and the read's");

                await first.Body.DisposeAsync();

                AssertAsync.ThrowsAsync<ObjectDisposedException>(async () => await pending);
                Assert.AreEqual(0, LifetimeReferences(first.Stream), "returned after the read, not before");

                using var next = new Exchange(connection, 3, "next");
                Accept(next.Body, 4);
                await AssertReadsToEndAsync(next.Body, "next", 4);
            });
        }

        [Test]
        public void CancelledRead_ThenReuse_TheOldTokenCancelsNothing()
        {
            AssertAsync.Run(async () =>
            {
                using var connection = NewConnection();
                using var cancelled = new CancellationTokenSource();
                using var late = new CancellationTokenSource();
                using var first = new Exchange(connection, 1, "first");
                var read = first.Body.ReadAsync(new byte[4], cancelled.Token).AsTask();
                cancelled.Cancel();
                AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(async () => await read);

                // This read ends with data; its token is cancelled only when the exchange serves another response.
                read = first.Body.ReadAsync(new byte[4], late.Token).AsTask();
                Accept(first.Body, 1);
                Assert.AreEqual(1, await read);
                await first.Body.DisposeAsync();

                using var next = new Exchange(connection, 3, "next");
                var nextRead = next.Body.ReadAsync(new byte[4], CancellationToken.None).AsTask();
                late.Cancel();
                Assert.IsFalse(nextRead.IsCompleted);
                Accept(next.Body, 7);
                Assert.AreEqual(1, await nextRead);
                await AssertReadsToEndAsync(next.Body, "next");
            });
        }

        [Test]
        public void TrailersWaiter_BelongsToItsResponse()
        {
            AssertAsync.Run(async () =>
            {
                using var connection = NewConnection();
                using var first = new Exchange(connection, 1, "first");
                var pending = first.Body.GetTrailersAsync(CancellationToken.None).AsTask();
                Assert.IsFalse(pending.IsCompleted);
                await first.Body.DisposeAsync();
                Assert.AreEqual(0, LifetimeReferences(first.Stream), "a waiter does not hold the exchange");

                using var next = new Exchange(connection, 3, "next");
                var nextPending = next.Body.GetTrailersAsync(CancellationToken.None).AsTask();
                AssertAsync.ThrowsAsync<ObjectDisposedException>(async () => await pending);

                next.Body.SetTrailers(Trailers("next"));
                next.Body.Complete();
                Assert.AreEqual("next", (await nextPending).Get("x-trailer"));
                Assert.AreEqual("next", (await next.Body.GetTrailersAsync(CancellationToken.None)).Get("x-trailer"));
                await next.Body.DisposeAsync();
            });
        }

        [Test]
        public void ReadsRacingDispose_NeverTakeTheNextResponsesData()
        {
            AssertAsync.Run(async () =>
            {
                using var connection = NewConnection();
                for (int i = 0; i < 500; i++)
                {
                    using var first = new Exchange(connection, 1, "first");
                    Accept(first.Body, 1, 1);
                    using var go = new ManualResetEventSlim();
                    var reader = Task.Run(async () =>
                    {
                        go.Wait();
                        var buffer = new byte[1];
                        try
                        {
                            while (await first.Body.ReadAsync(buffer, CancellationToken.None) > 0)
                                Assert.AreEqual(1, buffer[0], "a byte of another response");
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    });
                    var disposer = Task.Run(async () =>
                    {
                        go.Wait();
                        await first.Body.DisposeAsync();
                    });
                    go.Set();
                    await disposer;

                    // Without waiting for the reader: it may still be on its way to the old handle.
                    using var next = new Exchange(connection, 3, "next");
                    Accept(next.Body, 2, 2, 2);
                    await AssertReadsToEndAsync(next.Body, "next", 2, 2, 2);
                    await reader;
                }
            });
        }

        [Test]
        public void Lookup_OfAReturnedOrReusedStream_GivesNoLease()
        {
            AssertAsync.Run(async () =>
            {
                using var connection = NewConnection();
                using var first = new Exchange(connection, 1, "first");
                var streams = new Http2ActiveStreams(connection);
                streams.Add(1, first.Stream);
                Assert.IsTrue(streams.TryLease(1, out var lease));
                Assert.AreSame(first.Stream, lease.Stream);
                await first.Body.DisposeAsync();
                Assert.AreEqual(1, LifetimeReferences(first.Stream), "the lease keeps the exchange");
                lease.Dispose();
                Assert.AreEqual(0, LifetimeReferences(first.Stream));
                Assert.IsFalse(streams.TryLease(1, out _), "returned");

                using var next = new Exchange(connection, 3, "next");
                Assert.AreSame(first.Stream, next.Stream, "the exchange was reused");
                Assert.IsFalse(streams.TryLease(1, out _), "reused under another id");
                Assert.IsTrue(streams.TryTake(1, out lease), "the entry is still removed once");
                Assert.IsNull(lease.Stream);
                lease.Dispose();
                Assert.IsFalse(streams.TryTake(1, out _));
                Assert.AreEqual(1, LifetimeReferences(next.Stream), "the lookups left no reference behind");
                await next.Body.DisposeAsync();
            });
        }

        // IL2CPP strips the reflection this needs; the pooled objects are the same there.
        [TestCase(BodyEnd.Disposed)]
        [TestCase(BodyEnd.DisposedWhileUnread)]
        [TestCase(BodyEnd.AbortedByTheTransport)]
        [TestCase(BodyEnd.StalledThenAborted)]
        [TestCase(BodyEnd.Detached)]
        public void ReturnedExchange_HoldsNothingOfItsRequest(BodyEnd end)
        {
            AssertAsync.Run(async () =>
            {
                using var connection = NewConnection();
                using var token = new CancellationTokenSource();
                using var exchange = new Exchange(connection, 1, "secret");
                var read = exchange.Body.ReadAsync(new byte[4], token.Token).AsTask();
                if (end != BodyEnd.Detached)
                {
                    _ = exchange.Body.GetTrailersAsync(token.Token).AsTask().ContinueWith(
                        t => _ = t.Exception, TaskScheduler.Default);
                }

                token.Cancel();
                AssertAsync.ThrowsInstanceOfAsync<OperationCanceledException>(async () => await read);
                await EndAsync(exchange.Body, end);
                Assert.AreEqual(0, LifetimeReferences(exchange.Stream), "the exchange is idle");

                var reachable = Reachable(exchange.Stream);
                foreach (var item in reachable)
                {
                    Assert.IsTrue(
                        item is Http2Stream || item is Http2ExchangeBody || item.GetType() == typeof(object) ||
                        item is SingleReaderChannel<Http2ResponseBodyChunk> || item is TurboHTTP.Transport.NullHandler ||
                        item.GetType().DeclaringType == typeof(SingleReaderChannel<>),
                        "an idle exchange still reaches " + item.GetType());
                }

                Assert.LessOrEqual(reachable.Count, 12, "objects an idle exchange keeps");
            });
        }

        // --- helpers ---

        /// <summary>One response on a rented stream. The body handle holds the only lifetime reference.</summary>
        private sealed class Exchange : IDisposable
        {
            private readonly UHttpRequest _request;

            internal Exchange(Http2Connection connection, int streamId, string name)
            {
                _request = new UHttpRequest(HttpMethod.GET, new Uri("https://reuse.local/" + name))
                    .WithHeader("Authorization", "Bearer " + name);
                Stream = Http2StreamPool.Rent(
                    streamId, _request, NoOpHttpHandler.Instance, new RequestContext(_request), 65535, 65535, connection);
                Body = new Http2ResponseBodySource(connection, Stream, null, completed: false);
            }

            internal Http2Stream Stream { get; }

            internal Http2ResponseBodySource Body { get; }

            public void Dispose() => _request.Dispose();
        }

        private static Http2Connection NewConnection() =>
            new Http2Connection(Stream.Null, new Http2Options(), new StreamingOptions());

        private static HttpHeaders Trailers(string value)
        {
            var trailers = new HttpHeaders();
            trailers.Set("x-trailer", value);
            return trailers;
        }

        private static void Accept(Http2ResponseBodySource body, params byte[] payload) =>
            Assert.AreEqual(
                Http2ResponseBodyEnqueueResult.Accepted,
                body.TryEnqueueData(payload, 0, payload.Length, flowControlledLength: payload.Length));

        private static async Task EndAsync(Http2ResponseBodySource body, BodyEnd end)
        {
            Accept(body, 5, 5);
            switch (end)
            {
                case BodyEnd.Disposed:
                    body.SetTrailers(Trailers("first"));
                    body.Complete();
                    var buffer = new byte[4];
                    while (await body.ReadAsync(buffer, CancellationToken.None) > 0)
                    {
                    }

                    await body.DisposeAsync();
                    break;
                case BodyEnd.DisposedWhileUnread:
                    await body.DisposeAsync();
                    break;
                case BodyEnd.AbortedByTheTransport:
                    body.Abort();
                    break;
                case BodyEnd.StalledThenAborted: // as Http2Connection.ScanForStalledStreams
                    body.Fault(Http2Connection.CreateStallTimeoutError(1000));
                    body.Abort();
                    break;
                default:
                    body.Complete();
                    Assert.IsTrue(body.TryDetachBufferedBody(out var detached));
                    detached.Dispose();
                    break;
            }
        }

        /// <summary>What each reader member of an ended body gives, without the caller's dispose.</summary>
        private static async Task<string> DescribeEndedBodyAsync(IResponseBodySource body)
        {
            var results = new List<string>
            {
                "length " + body.Length,
                "detach " + body.TryDetachBufferedBody(out _),
                await OutcomeAsync("buffered", () => Task.FromResult(body.TryGetBufferedData(out _))),
                await OutcomeAsync("read", async () => await body.ReadAsync(new byte[4], CancellationToken.None)),
                await OutcomeAsync("empty read", async () => await body.ReadAsync(Memory<byte>.Empty, CancellationToken.None)),
                await OutcomeAsync("trailers", async () => await body.GetTrailersAsync(CancellationToken.None)),
                await OutcomeAsync("drain", async () =>
                {
                    await body.DrainAsync(CancellationToken.None);
                    return "done";
                })
            };
            body.Abort();
            return string.Join("; ", results);
        }

        private static async Task<string> OutcomeAsync<T>(string member, Func<Task<T>> call)
        {
            try
            {
                return member + " " + await call();
            }
            catch (Exception ex)
            {
                return member + " " + ex.GetType().Name + " " + ex.Message;
            }
        }

        private static async Task AssertReadsToEndAsync(Http2ResponseBodySource body, string trailer, params byte[] expected)
        {
            body.SetTrailers(Trailers(trailer));
            body.Complete();
            var received = new List<byte>();
            var buffer = new byte[2];
            int read;
            while ((read = await body.ReadAsync(buffer, CancellationToken.None)) > 0)
                received.AddRange(new ArraySegment<byte>(buffer, 0, read));
            CollectionAssert.AreEqual(expected, received);
            Assert.AreEqual(0, body.BufferedBytes);
            Assert.AreEqual(trailer, (await body.GetTrailersAsync(CancellationToken.None)).Get("x-trailer"));
            await body.DisposeAsync();
        }

        private static int LifetimeReferences(Http2Stream stream) =>
            (int)typeof(Http2Stream)
                .GetField("_lifetimeRefCount", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(stream);

        /// <summary>
        /// Every object the exchange reaches through fields, structs included. The segment pool is the shared one and
        /// a delegate or a task would be reported by the caller, so neither is followed.
        /// </summary>
        private static List<object> Reachable(object root)
        {
            var seen = new List<object>();
            var open = new Stack<object>();
            open.Push(root);
            while (open.Count > 0)
            {
                var item = open.Pop();
                if (item == null || item is string || item.GetType().IsPrimitive || item.GetType().IsEnum ||
                    item is System.Buffers.ArrayPool<Http2ResponseBodyChunk>)
                {
                    continue;
                }

                if (!item.GetType().IsValueType)
                {
                    if (seen.Exists(other => ReferenceEquals(other, item)))
                        continue;

                    seen.Add(item);
                    if (item is Delegate || item is Task || item is Http2Connection)
                        continue;
                }

                for (var type = item.GetType(); type != null; type = type.BaseType)
                {
                    foreach (var field in type.GetFields(
                                 BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        open.Push(field.GetValue(item));
                    }
                }
            }

            return seen;
        }
    }
}
