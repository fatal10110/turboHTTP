using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// Record mode (#1085): the limit on the whole recording, entries that own their bodies until the save, and a
    /// failed save that leaves the previous recording alone.
    /// </summary>
    [TestFixture]
    public class RecordReplayTotalLimitAndSaveTests
    {
        private const string OctetStream = "application/octet-stream";

        private string _directory;
        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _directory = Path.Combine(TestTempPath.Root, "turbohttp-rr-total-" + Guid.NewGuid().ToString("N"));
            _path = Path.Combine(_directory, "recording.json");
        }

        [TearDown]
        public void TearDown()
        {
            JsonModuleRegistration.EnsureRegistered();
            if (Directory.Exists(_directory))
                Directory.Delete(_directory, recursive: true);
        }

        [Test]
        public void TotalLimit_IsOffByDefault()
        {
            Assert.IsNull(new RecordReplayTransportOptions().MaxTotalRecordBytes);
        }

        [Test]
        public void ResponseOverTheTotal_FailsLikeMaxRecordBytes([Values(false, true)] bool streamed)
        {
            var inner = new BodyTransport(streamed) { Body = Pattern(600) };
            Result over;
            using (var transport = Recorder(inner, maxTotal: 1000, autoFlush: true))
            {
                Assert.IsNull(Dispatch(transport, Get("first")).Error);
                over = Dispatch(transport, Get("second?token=hidden"));

                var save = Assert.Throws<InvalidOperationException>(transport.SaveRecordings);
                StringAssert.Contains("MaxTotalRecordBytes", save.Message);
            }

            Assert.IsNotNull(over.Error, "a response the recording lacks is not delivered");
            Assert.IsNull(over.Body);
            StringAssert.Contains("MaxTotalRecordBytes (1000 bytes", over.Error.Message);
            Assert.That(over.Error.Message, Does.Not.Contain("hidden"));
            Assert.IsTrue(inner.LastSource.Disposed);
            Assert.IsFalse(File.Exists(_path), "no recording file may be written, not even on dispose");
        }

        [Test]
        public void BodiesOfExactlyTheTotal_AreRecorded_RequestBodiesIncluded()
        {
            var inner = new BodyTransport(streamed: false) { Body = Pattern(300) };
            using var transport = Recorder(inner, maxTotal: 1000);
            Assert.IsNull(Dispatch(transport, Post("a", Pattern(200))).Error);
            Assert.IsNull(Dispatch(transport, Post("b", Pattern(200))).Error);
            transport.SaveRecordings();
            Assert.AreEqual(2, ReadEntries().Count);

            inner.Body = Array.Empty<byte>();
            Assert.IsNull(Dispatch(transport, Get("no-bodies")).Error, "nothing to count");
            Assert.IsNotNull(Dispatch(transport, Post("c", new byte[1])).Error, "a request body alone reaches the limit");
        }

        [Test]
        public void DecodedBody_CountsAtItsStoredSize()
        {
            var json = Encoding.UTF8.GetBytes("{\"value\":\"" + new string('x', 5000) + "\"}");
            var inner = new BodyTransport(streamed: false) { Body = Gzip(json), ContentType = "application/json", Coding = "gzip" };
            Assert.Less(inner.Body.Length, 1000, "test premise: the received body fits");
            using var transport = Recorder(inner, maxTotal: 1000);

            StringAssert.Contains("MaxTotalRecordBytes", Dispatch(transport, Get("gzip")).Error?.Message);
        }

        [Test]
        public void ExchangeThatIsNotRecorded_DoesNotUseUpTheTotal()
        {
            var inner = new BodyTransport(streamed: true) { Body = Pattern(600) };
            using var transport = Recorder(inner, maxTotal: 1000);

            // A handler whose error callback throws as well faults the dispatch, and nothing is recorded.
            Dispatch(transport, Get("rejected"), new Result { ThrowAlways = true });
            Assert.IsNull(Dispatch(transport, Get("kept")).Error);
            transport.SaveRecordings();
            Assert.AreEqual(1, ReadEntries().Count);
        }

        [Test]
        public void RequestThatFailedAnyway_KeepsItsError_AndFailsTheRecording()
        {
            var inner = new MockTransport();
            inner.EnqueueError(new UHttpError(UHttpErrorType.NetworkError, "connection reset"));
            using var transport = Recorder(inner, maxTotal: 10);

            Assert.AreEqual(
                UHttpErrorType.NetworkError,
                Dispatch(transport, Post("upload", Pattern(11))).Error?.HttpError.Type);
            Assert.Throws<InvalidOperationException>(transport.SaveRecordings);
        }

        [Test]
        public void EntryThatCannotBeBuilt_FailsTheRequest_AndDisposesTheSource([Values(false, true)] bool streamed)
        {
            // A body that cannot be decoded for redaction is logged, and this logger throws.
            var inner = new BodyTransport(streamed)
            {
                Body = Encoding.UTF8.GetBytes("{\"value\":1}"),
                ContentType = "application/json",
                Coding = "br"
            };
            var logged = 0;
            using var transport = new RecordReplayTransport(inner, new RecordReplayTransportOptions
            {
                Mode = RecordReplayMode.Record,
                RecordingPath = _path,
                AutoFlushOnDispose = false,
                Logger = _ =>
                {
                    logged++;
                    throw new InvalidDataException("the logger fails here");
                }
            });

            var result = Dispatch(transport, Get("undecodable"));

            Assert.Greater(logged, 0, "test premise: building the entry calls the logger");
            Assert.IsNotNull(result.Error);
            Assert.IsNull(result.Body, "the response must not be delivered before its entry exists");
            Assert.IsTrue(inner.LastSource.Disposed);
        }

        [Test]
        public void ConcurrentExchanges_NeverPassTheTotal()
        {
            const int requests = 64;
            using var transport = Recorder(new BodyTransport(streamed: false) { Body = Pattern(100) }, maxTotal: 1000);
            using var start = new ManualResetEventSlim();
            var tasks = new Task<bool>[requests];
            for (int i = 0; i < requests; i++)
            {
                var request = Get("n" + i);
                tasks[i] = Task.Run(async () =>
                {
                    start.Wait();
                    var result = new Result();
                    await transport.DispatchAsync(request, result, new RequestContext(request), CancellationToken.None);
                    return result.Error == null;
                });
            }

            start.Set();
            AssertAsync.Run(async () =>
            {
                var recorded = 0;
                foreach (var delivered in await Task.WhenAll(tasks))
                    recorded += delivered ? 1 : 0;
                Assert.AreEqual(10, recorded);
            });
        }

        [Test]
        public void RecordingSavedBeforeTheLimit_StaysAsItWas()
        {
            using var transport = Recorder(new BodyTransport(streamed: false) { Body = Pattern(600) }, maxTotal: 1000);
            Dispatch(transport, Get("first"));
            transport.SaveRecordings();
            var saved = File.ReadAllBytes(_path);

            Assert.IsNotNull(Dispatch(transport, Get("second")).Error);
            Assert.Throws<InvalidOperationException>(transport.SaveRecordings);
            CollectionAssert.AreEqual(saved, File.ReadAllBytes(_path));
        }

        // 16 KiB fills one pooled drain segment exactly.
        [TestCase(16 * 1024)]
        [TestCase(100)]
        public void Entries_OwnTheirBodies_UntilTheSave(int size)
        {
            var requestBody = Pattern(size);
            var inner = new BodyTransport(streamed: true) { Body = Pattern(size) };
            using var transport = Recorder(inner);

            var result = Dispatch(transport, Post("upload", requestBody));
            Assert.IsNull(result.Error);
            Array.Clear(requestBody, 0, size);
            Assert.IsTrue(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(result.Memory, out var delivered));
            Array.Clear(delivered.Array, 0, size);
            inner.Body = new byte[size];
            Dispatch(transport, Get("reuses-pooled-buffers"));
            transport.SaveRecordings();

            var entry = ReadEntries()[0];
            CollectionAssert.AreEqual(Pattern(size), Convert.FromBase64String((string)entry["RequestBodyBase64"]));
            CollectionAssert.AreEqual(Pattern(size), Convert.FromBase64String((string)entry["ResponseBodyBase64"]));
        }

        [Test]
        public void SaveThatFailsHalfway_KeepsThePreviousRecording_AndCanBeRepeated()
        {
            using var transport = Recorder(new BodyTransport(streamed: false) { Body = Pattern(50000) });
            Dispatch(transport, Get("first"));
            transport.SaveRecordings();
            var saved = File.ReadAllBytes(_path);
            Dispatch(transport, Get("second"));

            var bridge = new FailingBridge(ProjectJsonBridge.GetRequiredDom("test"));
            ProjectJsonBridge.Register(bridge);
            var error = Assert.Throws<InvalidOperationException>(transport.SaveRecordings);
            Assert.AreSame(bridge.Failure, error.InnerException);
            CollectionAssert.AreEqual(saved, File.ReadAllBytes(_path));
            CollectionAssert.AreEqual(new[] { _path }, Directory.GetFileSystemEntries(_directory), "no temporary file is left");

            JsonModuleRegistration.EnsureRegistered();
            transport.SaveRecordings();
            Assert.AreEqual(2, ReadEntries().Count);
            CollectionAssert.AreEqual(new[] { _path }, Directory.GetFileSystemEntries(_directory));
        }

        [Test]
        public void SaveThatCannotTakeThePlace_LeavesNoTemporaryFile()
        {
            Directory.CreateDirectory(_path);
            using var transport = Recorder(new BodyTransport(streamed: false) { Body = Pattern(10) });
            Dispatch(transport, Get("first"));

            Assert.That(transport.SaveRecordings, Throws.InstanceOf<SystemException>());
            CollectionAssert.AreEqual(new[] { _path }, Directory.GetFileSystemEntries(_directory));
        }

        private RecordReplayTransport Recorder(IHttpTransport inner, long? maxTotal = null, bool autoFlush = false)
        {
            return new RecordReplayTransport(inner, new RecordReplayTransportOptions
            {
                Mode = RecordReplayMode.Record,
                RecordingPath = _path,
                AutoFlushOnDispose = autoFlush,
                MaxTotalRecordBytes = maxTotal
            });
        }

        private List<Dictionary<string, object>> ReadEntries()
        {
            var root = LiteJsonSerializer.Instance.Deserialize<Dictionary<string, object>>(File.ReadAllText(_path));
            return ((List<object>)root["Entries"]).ConvertAll(entry => (Dictionary<string, object>)entry);
        }

        private static UHttpRequest Get(string path)
        {
            return new UHttpRequest(HttpMethod.GET, new Uri("https://total.example.test/" + path));
        }

        private static UHttpRequest Post(string path, byte[] body)
        {
            return new UHttpRequest(
                HttpMethod.POST, new Uri("https://total.example.test/" + path), new HttpHeaders(), body);
        }

        private static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i * 7 + 1);
            return bytes;
        }

        private static byte[] Gzip(byte[] data)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
                gzip.Write(data, 0, data.Length);
            return output.ToArray();
        }

        private static Result Dispatch(RecordReplayTransport transport, UHttpRequest request, Result result = null)
        {
            result ??= new Result();
            AssertAsync.Run(async () =>
            {
                try
                {
                    await transport.DispatchAsync(request, result, new RequestContext(request), CancellationToken.None);
                }
                catch (Exception) when (result.ThrowAlways)
                {
                }
            });
            return result;
        }

        private sealed class Result : IHttpHandler
        {
            internal bool ThrowAlways { get; set; }
            internal UHttpException Error { get; private set; }
            internal ReadOnlyMemory<byte> Memory { get; private set; }
            internal byte[] Body { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                if (ThrowAlways)
                    throw new InvalidDataException("rejected by the caller");

                Assert.IsTrue(body.TryGetBufferedData(out var data));
                Memory = data;
                Body = data.ToArray();
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                if (ThrowAlways)
                    throw new InvalidDataException("rejected by the caller");

                Error = error;
            }
        }

        // Answers every request with the current body.
        private sealed class BodyTransport : IHttpTransport
        {
            private readonly bool _streamed;

            internal BodyTransport(bool streamed)
            {
                _streamed = streamed;
            }

            internal byte[] Body { get; set; }
            internal string ContentType { get; set; } = OctetStream;
            internal string Coding { get; set; }
            internal RecordReplayTestBodySource LastSource { get; private set; }

            public async Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                var headers = new HttpHeaders();
                headers.Set("Content-Type", ContentType);
                if (Coding != null)
                    headers.Set("Content-Encoding", Coding);

                // Handed over as a local: concurrent dispatches overwrite LastSource.
                var source = new RecordReplayTestBodySource(Body, _streamed, chunkSize: 4096);
                LastSource = source;
                await handler.OnResponseStartAsync((int)HttpStatusCode.OK, headers, source, context);
            }

            public void Dispose()
            {
            }
        }

        // Fails once part of the second entry is written: 3 members before the entries, 11 in each entry.
        private sealed class FailingBridge : IJsonBridge, IJsonDomBridge
        {
            private const int WritesBeforeFailure = 20;

            private readonly IJsonDomBridge _dom;
            private int _writes;

            internal FailingBridge(IJsonDomBridge dom)
            {
                _dom = dom;
            }

            internal Exception Failure { get; } = new IOException("the save fails here");

            public object ParseDom(string json, int maxInputBytes)
            {
                return _dom.ParseDom(json, maxInputBytes);
            }

            public string WriteDom(object value)
            {
                if (_writes++ == WritesBeforeFailure)
                    throw Failure;
                return _dom.WriteDom(value);
            }

            public string Serialize(object value, Type type)
            {
                throw new NotSupportedException();
            }

            public object Deserialize(string json, Type type)
            {
                throw new NotSupportedException();
            }
        }
    }
}
