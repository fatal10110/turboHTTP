#if NETCOREAPP
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// Allocations of one HTTP/1.1 response head (#645, #648, #657): the value strings and the header
    /// collection, nothing per line. Exact on .NET; the numbers say nothing about Mono or IL2CPP.
    /// </summary>
    [TestFixture]
    public sealed class Http11HeadAllocationTests
    {
        // 1440 B on .NET 8 for the fifteen value strings and the presized collection.
        private const long FifteenFieldBudgetBytes = 1500;

        // 3272 B for the whole ParseHeadAsync call, stream and reader included, against the unoptimized
        // DLLs the unit job uses, whose async state machines are heap objects (6568 B with a string per line).
        private const long FifteenFieldHeadBudgetBytes = 3500;

        private static readonly string[] Names =
        {
            "Date", "Server", "Content-Type", "Content-Length", "Connection", "Cache-Control", "ETag",
            "Last-Modified", "Expires", "Vary", "Age", "Accept-Ranges", "Via", "Set-Cookie", "X-Request-Id",
        };

        private static readonly string[] Values =
        {
            "Tue, 22 Dec 2026 10:00:00 GMT", "nginx", "application/json; charset=utf-8", "1234", "keep-alive",
            "max-age=60", "\"abc123\"", "Tue, 22 Dec 2026 09:00:00 GMT", "Tue, 22 Dec 2026 10:01:00 GMT",
            "Accept-Encoding", "1", "bytes", "1.1 edge", "id=42; Path=/; HttpOnly", "0f8fad5b",
        };

        [Test]
        public void FifteenFieldHead_AllocatesTheValueStringsAndTheCollectionOnly()
        {
            var values = Values.Select(value => Encoding.ASCII.GetBytes(value)).ToArray();
            long needed = ThreadAllocations.PerRun(() =>
            {
                var headers = new HttpHeaders(Names.Length);
                for (int i = 0; i < Names.Length; i++)
                    headers.Add(Names[i], EncodingHelper.Latin1.GetString(values[i], 0, values[i].Length));
            });
            long emptyCollection = ThreadAllocations.PerRun(() => new HttpHeaders(0));

            var emptyHead = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n");
            var fullHead = FifteenFieldHead();
            long empty = ThreadAllocations.PerRun(() => ParseHead(emptyHead));
            long full = ThreadAllocations.PerRun(() => ParseHead(fullHead));

            TestContext.WriteLine("[#657][Allocation] empty_head bytes=" + empty + " head_15 bytes=" + full
                + " values_and_collection_15 bytes=" + needed);
            Assert.AreEqual(needed, full - empty + emptyCollection, "bytes beyond the value strings and the collection");
            Assert.LessOrEqual(full - empty, FifteenFieldBudgetBytes);
            Assert.LessOrEqual(full, FifteenFieldHeadBudgetBytes);
        }

        [Test]
        public void HeadsWaitingForTheirStatusLine_CostTheSameHoweverManyWait()
        {
            // #645: each waiting head held one of 16 pooled scratch lists, so every head past the sixteenth
            // allocated its own.
            const int waiting = 32;
            var wire = FifteenFieldHead();
            long one = ThreadAllocations.PerRun(() => ParseWhileAllWait(wire, 1));
            long many = ThreadAllocations.PerRun(() => ParseWhileAllWait(wire, waiting));
            long arrays = ThreadAllocations.PerRun(() => AllocateArrays(waiting)) -
                (waiting * ThreadAllocations.PerRun(() => AllocateArrays(1)));

            TestContext.WriteLine("[#645][Allocation] waiting_1 bytes=" + one + " waiting_" + waiting + " bytes=" + many);
            Assert.AreEqual(waiting * one, many - arrays);
        }

        private static byte[] FifteenFieldHead() => Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n"
            + string.Concat(Names.Select((name, i) => name + ": " + Values[i] + "\r\n"))
            + "\r\n");

        private static void ParseHead(byte[] head)
        {
            using var stream = new MemoryStream(head);
            var parse = Http11ResponseParser.ParseHeadAsync(stream, HttpMethod.GET, CancellationToken.None).AsTask();
            Assert.IsTrue(parse.IsCompletedSuccessfully);
            parse.Result.Dispose();
        }

        private static void ParseWhileAllWait(byte[] wire, int count)
        {
            var streams = new GatedStream[count];
            var parses = new Task<ParsedResponseHead>[count];
            for (int i = 0; i < count; i++)
            {
                streams[i] = new GatedStream(wire);
                parses[i] = Http11ResponseParser.ParseHeadAsync(streams[i], HttpMethod.GET, CancellationToken.None).AsTask();
            }

            // Every parse continues inline on this thread, so its allocations are counted here.
            for (int i = 0; i < count; i++)
                streams[i].Open();
            for (int i = 0; i < count; i++)
            {
                if (!parses[i].IsCompletedSuccessfully || parses[i].Result.Headers.Count != Names.Length)
                    throw new InvalidOperationException("The head did not parse on the calling thread.");
                parses[i].Result.Dispose();
            }
        }

        private static void AllocateArrays(int count)
        {
            GC.KeepAlive(new GatedStream[count]);
            GC.KeepAlive(new Task<ParsedResponseHead>[count]);
        }

        // The first read waits for Open, then returns the whole wire.
        private sealed class GatedStream : MemoryStream
        {
            private readonly TaskCompletionSource<int> _read = new TaskCompletionSource<int>();
            private readonly byte[] _wire;
            private Memory<byte> _destination;

            internal GatedStream(byte[] wire)
            {
                _wire = wire;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _destination = buffer;
                return new ValueTask<int>(_read.Task);
            }

            internal void Open()
            {
                _wire.CopyTo(_destination);
                _read.SetResult(_wire.Length);
            }
        }
    }
}
#endif
