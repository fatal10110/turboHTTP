using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #555: the synchronous <see cref="ResponseBodyStream.Read(byte[], int, int)"/> bridge must not
    /// start the body source's read on a thread whose single-threaded
    /// <see cref="SynchronizationContext"/> it is about to block (Unity's main thread): a source that
    /// awaits without ConfigureAwait(false) posts its continuation there and the read never ends.
    /// </summary>
    [TestFixture]
    public class ResponseBodyStreamSyncContextTests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

        [Test]
        public void Read_OnAThreadWithASingleThreadedContext_DoesNotDeadlock()
        {
            RunOnContextThread(stream => stream.Read(new byte[16], 0, 16));
        }

        [Test]
        public void ReadSpan_OnAThreadWithASingleThreadedContext_DoesNotDeadlock()
        {
            RunOnContextThread(stream => stream.Read(new Span<byte>(new byte[16])));
        }

        [Test]
        public void ReadSpan_CopiesTheBytes_AndHonoursTheSpanLength()
        {
            var source = new ContextCapturingBodySource("payload");
            source.Gate.TrySetResult(true);
            using var response = new UHttpStreamingResponse(HttpStatusCode.OK, new HttpHeaders(), source);
            var target = new byte[4];

            int read = response.Body.Read(new Span<byte>(target));

            Assert.AreEqual(4, read);
            Assert.AreEqual("payl", Encoding.ASCII.GetString(target));
            Assert.AreEqual(0, response.Body.Read(Span<byte>.Empty));
        }

        /// <summary>
        /// Reads once on a dedicated thread that runs a <see cref="BlockingContext"/> and never pumps it
        /// while the read blocks (as Unity's main thread would not). The source's await completes from
        /// this thread after the read started. Without the offload its continuation is queued to the
        /// blocked context and the read never returns; the bound then fails the test, and the queued
        /// callbacks are run here so the reader thread does not stay stuck.
        /// </summary>
        private static void RunOnContextThread(Func<ResponseBodyStream, int> read)
        {
            var source = new ContextCapturingBodySource("payload");
            using var response = new UHttpStreamingResponse(HttpStatusCode.OK, new HttpHeaders(), source);
            var context = new BlockingContext();
            int result = -1;
            Exception failure = null;
            var thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    result = read(response.Body);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(null);
                }
            })
            { IsBackground = true, Name = "single-threaded-context" };
            thread.Start();

            Assert.IsTrue(source.ReadStarted.Wait(Bound), "the body source's read never started");
            source.Gate.TrySetResult(true);

            bool finished = thread.Join(Bound);
            if (!finished)
            {
                context.RunQueued();
                thread.Join(Bound);
            }

            Assert.IsTrue(finished, "Read deadlocked: the source's continuation was posted to the blocked context");
            Assert.IsNull(failure, $"Read failed: {failure}");
            Assert.AreEqual("payload".Length, result);
            Assert.IsNull(source.ContextAtRead, "the body source's read ran with the caller's SynchronizationContext current");
            Assert.AreEqual(0, context.PostCount, "a continuation was posted to the blocked context");
        }

        /// <summary>Queues every post; nothing runs until <see cref="RunQueued"/>.</summary>
        private sealed class BlockingContext : SynchronizationContext
        {
            private readonly Queue<(SendOrPostCallback, object)> _queue = new Queue<(SendOrPostCallback, object)>();
            private int _postCount;

            internal int PostCount => Volatile.Read(ref _postCount);

            public override void Post(SendOrPostCallback d, object state)
            {
                Interlocked.Increment(ref _postCount);
                lock (_queue)
                    _queue.Enqueue((d, state));
            }

            public override void Send(SendOrPostCallback d, object state) => throw new NotSupportedException();

            internal void RunQueued()
            {
                while (true)
                {
                    (SendOrPostCallback callback, object state) item;
                    lock (_queue)
                    {
                        if (_queue.Count == 0)
                            return;
                        item = _queue.Dequeue();
                    }

                    item.callback(item.state);
                }
            }
        }

        /// <summary>
        /// A body source (a third-party wrapper, say) whose read awaits without ConfigureAwait(false), so its
        /// continuation goes to whatever context was current when the read started.
        /// </summary>
        private sealed class ContextCapturingBodySource : IResponseBodySource
        {
            private readonly byte[] _data;
            private int _offset;

            internal ContextCapturingBodySource(string data)
            {
                _data = Encoding.ASCII.GetBytes(data);
            }

            internal TaskCompletionSource<bool> Gate { get; } = new TaskCompletionSource<bool>();
            internal ManualResetEventSlim ReadStarted { get; } = new ManualResetEventSlim();
            internal SynchronizationContext ContextAtRead { get; private set; }

            public long? Length => _data.Length;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                ContextAtRead = SynchronizationContext.Current;
                ReadStarted.Set();
                await Gate.Task; // no ConfigureAwait(false): the point of this source
                int count = Math.Min(destination.Length, _data.Length - _offset);
                _data.AsMemory(_offset, count).CopyTo(destination);
                _offset += count;
                return count;
            }

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => new ValueTask<HttpHeaders>(HttpHeaders.Empty);

            public ValueTask DisposeAsync() => default;
        }
    }
}
