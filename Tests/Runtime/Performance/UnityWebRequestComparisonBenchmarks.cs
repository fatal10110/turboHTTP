using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Transport;
using TurboHTTP.Transport;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// Loopback comparison of TurboHTTP with <see cref="UnityWebRequest"/> in the Unity runtime the test runs in
    /// (the Unity version is printed with every row): the same HTTP/1.1 cleartext requests against an in-process
    /// <see cref="LoopbackHttp11Peer"/>, one peer per client so the connections each client opens are counted.
    /// <para>
    /// <b>What a row is.</b> A request is timed from its start to the end of its disposal.
    /// </para>
    /// <list type="bullet">
    /// <item><c>uwr-frame</c> and <c>turbo-frame</c>: the request starts on the main thread and a coroutine looks
    /// for its completion once per frame, as game code does (<c>yield return request.SendWebRequest()</c>, or
    /// an <c>await</c> that resumes on Unity's synchronization context). Both wait at least one frame, so a small
    /// request costs about <c>frames_per_sample</c> frames of <c>frame_ms</c>; the row says how many.</item>
    /// <item><c>turbo-worker</c>: the same requests awaited on a thread-pool thread, where no frame is involved.
    /// UnityWebRequest has no such mode.</item>
    /// <item><c>uwr-spin</c>: the main thread spins on <see cref="UnityWebRequest.isDone"/> without yielding a
    /// frame. It is the nearest UnityWebRequest equivalent of <c>turbo-worker</c>, not something a game does,
    /// and not the same conditions: here no frame runs and one core spins, while the player loop keeps running
    /// uncapped during a <c>turbo-worker</c> row. A runtime where <c>isDone</c> does not turn true without a
    /// frame prints a <c>[Skip]</c> line instead.</item>
    /// </list>
    /// <para>
    /// <b>Defaults.</b> Both clients run as they come. TurboHTTP's connection limit per host is
    /// <see cref="PlatformConfig.RecommendedMaxConnectionsPerHost"/> (printed in the <c>[Env]</c> line; lower on
    /// mobile than the concurrent row's request count), UnityWebRequest's is whatever the engine uses.
    /// <c>connections_opened</c> is what each client opened to its peer during the row, warm-up included, so a
    /// row that reuses a connection of an earlier row prints 0; <c>connections_opened_measured</c> leaves the
    /// warm-up out. <c>expect_100</c> counts the row's requests (warm-up included) that carried
    /// <c>Expect: 100-continue</c>, which costs the client that sends it an interim response before its body.
    /// TurboHTTP ignores the proxy environment variables here, which have no loopback exemption.
    /// </para>
    /// <para>
    /// <b>Allocation.</b> <c>alloc_b_req</c> is the profiler's "GC Allocated In Frame" counter (managed heap,
    /// every thread) summed over the frames of the row, less the idle per-frame figure measured first, per
    /// request (negative when the row's frames allocated less than idle frames did: noise around zero). The peer
    /// allocates nothing per request, and about 66 KiB per connection it accepts: a row with
    /// <c>connections_opened_measured</c> above 0 carries that in its figure. Native memory, which UnityWebRequest uses for its buffers, is not in it. Neither client copies the response body into a new managed array: UnityWebRequest
    /// is read through <see cref="UnityWebRequest.downloadedBytes"/> and TurboHTTP through the buffered body's
    /// length.
    /// </para>
    /// <para>
    /// Nothing here is gated on speed: the fixture fails only when a request fails, returns the wrong number of
    /// bytes, or takes longer than <see cref="RequestBoundSeconds"/> (a <c>turbo-worker</c> row: that long per
    /// request of the row). A runtime that refuses cleartext HTTP to loopback skips the fixture. HTTPS, HTTP/2
    /// and anything off loopback are not measured.
    /// </para>
    /// </summary>
    [TestFixture]
    [Category("Benchmark")]
    public sealed class UnityWebRequestComparisonBenchmarks
    {
        private const int OneKiB = 1024;
        private const int ThirtyTwoKiB = 32 * 1024;
        private const int OneMiB = 1024 * 1024;
        private const int SmallIterations = 200;
        private const int LargeIterations = 16;
        private const int WarmupIterations = 5;
        private const int ConcurrentRequests = 16;
        private const int ConcurrentBatches = 10;
        private const int IdleFrames = 30;
        private const int RequestBoundSeconds = 30;
        private const int SpinProbeSeconds = 2;
        private const string FrameCounterName = "ProfilerRecorder(GC Allocated In Frame)";

        private readonly List<IDisposable> _owned = new List<IDisposable>();
        private int _vSyncCount;
        private int _targetFrameRate;

        [SetUp]
        public void UncapFrameRate()
        {
            // The frame rows wait for frames, so a vsync or frame-rate cap would be most of what they measure.
            _vSyncCount = QualitySettings.vSyncCount;
            _targetFrameRate = Application.targetFrameRate;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = Application.isMobilePlatform ? 120 : -1;
        }

        [TearDown]
        public void RestoreFrameRateAndDispose()
        {
            QualitySettings.vSyncCount = _vSyncCount;
            Application.targetFrameRate = _targetFrameRate;

            // Owned here and not by `using` in the test: a failed [UnityTest] is not resumed, so its finally
            // blocks may never run.
            for (var i = _owned.Count - 1; i >= 0; i--)
                _owned[i].Dispose();
            _owned.Clear();
        }

        [UnityTest]
        public IEnumerator Http11Sequential_UnityWebRequestAgainstTurboHttp()
        {
            var report = new Report();
            var allocations = Own(new FrameAllocations());
            var uwrPeer = Own(new LoopbackHttp11Peer(OneKiB, ThirtyTwoKiB, OneMiB));
            var spinPeer = Own(new LoopbackHttp11Peer(OneKiB, ThirtyTwoKiB, OneMiB));
            var framePeer = Own(new LoopbackHttp11Peer(OneKiB, ThirtyTwoKiB, OneMiB));
            var workerPeer = Own(new LoopbackHttp11Peer(OneKiB, ThirtyTwoKiB, OneMiB));
            var uwr = Own(new UwrClient(1));
            var spin = Own(new UwrClient(1));
            var frame = Own(new TurboFrameClient(1));
            var worker = Own(CreateTurboClient());

            var idle = allocations.MeasureIdle(IdleFrames);
            while (idle.MoveNext())
                yield return idle.Current;
            report.PrintEnvironment(allocations);

            var oneKiB = LoopbackHttp11Peer.Pattern(OneKiB);
            var oneMiB = LoopbackHttp11Peer.Pattern(OneMiB);
            var scenarios = new[]
            {
                new Scenario("h1-get-1k", "/bytes/1024", null, OneKiB, OneKiB, SmallIterations, sink: false),
                new Scenario("h1-get-32k", "/bytes/32768", null, ThirtyTwoKiB, ThirtyTwoKiB, SmallIterations, sink: false),
                new Scenario("h1-post-echo-1k", "/echo", oneKiB, OneKiB, 2 * OneKiB, SmallIterations, sink: false),
                new Scenario("h1-get-1m", "/bytes/1048576", null, OneMiB, OneMiB, LargeIterations, sink: false),
                new Scenario("h1-post-sink-1m", "/sink", oneMiB, 0, OneMiB, LargeIterations, sink: true)
            };

            var spinWorks = true;
            foreach (var scenario in scenarios)
            {
                var uwrRow = new Row("uwr-frame-" + scenario.Name, scenario.Iterations, 1, scenario.TransferBytes, frameDriven: true);
                var run = RunSequential(uwr, uwrPeer, scenario, uwrRow, allocations);
                while (run.MoveNext())
                    yield return run.Current;
                report.Add(uwrRow, uwrPeer);

                var frameRow = new Row("turbo-frame-" + scenario.Name, scenario.Iterations, 1, scenario.TransferBytes, frameDriven: true);
                run = RunSequential(frame, framePeer, scenario, frameRow, allocations);
                while (run.MoveNext())
                    yield return run.Current;
                report.Add(frameRow, framePeer);
                report.Compare(scenario.Name + ", frame-driven", frameRow, uwrRow);

                var workerRow = new Row("turbo-worker-" + scenario.Name, scenario.Iterations, 1, scenario.TransferBytes, frameDriven: false);
                run = RunOnWorker(worker, workerPeer, scenario, workerRow, allocations);
                while (run.MoveNext())
                    yield return run.Current;
                report.Add(workerRow, workerPeer);

                if (!spinWorks)
                    continue;
                var spinRow = new Row("uwr-spin-" + scenario.Name, scenario.Iterations, 1, scenario.TransferBytes, frameDriven: false);
                spinWorks = RunSpinning(spin, spinPeer, scenario, spinRow);
                if (spinWorks)
                {
                    report.Add(spinRow, spinPeer);
                    report.Compare(scenario.Name + ", no frame (turbo-worker vs uwr-spin)", workerRow, spinRow);
                }
                else
                {
                    report.Skip("uwr-spin: UnityWebRequest.isDone did not turn true within " +
                                SpinProbeSeconds.ToString(CultureInfo.InvariantCulture) +
                                " s while the main thread did not yield a frame; UnityWebRequest needs the player loop on this runtime");
                    yield return null; // let the aborted request settle before the next row
                }
            }
        }

        [UnityTest]
        public IEnumerator Http11ConcurrentGets_UnityWebRequestAgainstTurboHttp()
        {
            var report = new Report();
            var allocations = Own(new FrameAllocations());
            var uwrPeer = Own(new LoopbackHttp11Peer(ThirtyTwoKiB));
            var framePeer = Own(new LoopbackHttp11Peer(ThirtyTwoKiB));
            var uwr = Own(new UwrClient(ConcurrentRequests));
            var frame = Own(new TurboFrameClient(ConcurrentRequests));

            var idle = allocations.MeasureIdle(IdleFrames);
            while (idle.MoveNext())
                yield return idle.Current;
            report.PrintEnvironment(allocations);

            var scenario = new Scenario(
                "h1-" + ConcurrentRequests.ToString(CultureInfo.InvariantCulture) + "x-get-32k",
                "/bytes/32768", null, ThirtyTwoKiB, ThirtyTwoKiB, ConcurrentBatches, sink: false);

            var uwrRow = new Row("uwr-frame-" + scenario.Name, ConcurrentBatches, ConcurrentRequests, scenario.TransferBytes, frameDriven: true);
            var run = RunConcurrent(uwr, uwrPeer, scenario, uwrRow, allocations);
            while (run.MoveNext())
                yield return run.Current;
            report.Add(uwrRow, uwrPeer);

            var frameRow = new Row("turbo-frame-" + scenario.Name, ConcurrentBatches, ConcurrentRequests, scenario.TransferBytes, frameDriven: true);
            run = RunConcurrent(frame, framePeer, scenario, frameRow, allocations);
            while (run.MoveNext())
                yield return run.Current;
            report.Add(frameRow, framePeer);
            report.Compare(scenario.Name + ", frame-driven batch", frameRow, uwrRow);
        }

        private T Own<T>(T disposable) where T : IDisposable
        {
            _owned.Add(disposable);
            return disposable;
        }

        private static UHttpClient CreateTurboClient()
        {
            return new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Proxy = new ProxySettings { UseEnvironmentVariables = false },
                Transport = new RawSocketTransport(),
                DisposeTransport = true
            });
        }

        /// <summary>One request after the other, each started on the main thread and looked at once per frame.</summary>
        private static IEnumerator RunSequential(
            IFrameClient client, LoopbackHttp11Peer peer, Scenario scenario, Row row, FrameAllocations allocations)
        {
            var url = peer.Url(scenario.Path);
            row.Begin(peer);
            for (var i = -WarmupIterations; i < scenario.Iterations; i++)
            {
                if (i == 0)
                {
                    row.EndWarmup(peer);
                    CollectGarbage();
                    yield return null;
                    allocations.Reset();
                }

                var start = Stopwatch.GetTimestamp();
                client.Start(0, url, scenario.Upload);
                do
                {
                    yield return null;
                    if (i >= 0)
                    {
                        allocations.SampleFrame();
                        row.Frames++;
                    }

                    FailWhenOverdue(start, row.Name);
                }
                while (!client.IsDone(0));

                var received = client.Finish(0);
                if (i >= 0)
                    row.Ticks[i] = Stopwatch.GetTimestamp() - start;
                Verify(scenario, peer, received, row.Name);
            }

            // The counter reports a frame once it has ended: one more frame takes the last request's in.
            yield return null;
            allocations.SampleFrame();
            row.TakeAllocations(allocations);
        }

        /// <summary>Batches of requests started in one frame; a batch ends when its last request does.</summary>
        private static IEnumerator RunConcurrent(
            IFrameClient client, LoopbackHttp11Peer peer, Scenario scenario, Row row, FrameAllocations allocations)
        {
            var url = peer.Url(scenario.Path);
            row.Begin(peer);
            var done = new bool[row.RequestsPerSample];
            for (var batch = -1; batch < scenario.Iterations; batch++)
            {
                if (batch == 0)
                {
                    row.EndWarmup(peer);
                    CollectGarbage();
                    yield return null;
                    allocations.Reset();
                }

                Array.Clear(done, 0, done.Length);
                var start = Stopwatch.GetTimestamp();
                for (var slot = 0; slot < done.Length; slot++)
                    client.Start(slot, url, scenario.Upload);

                var pending = done.Length;
                do
                {
                    yield return null;
                    if (batch >= 0)
                    {
                        allocations.SampleFrame();
                        row.Frames++;
                    }

                    FailWhenOverdue(start, row.Name);
                    for (var slot = 0; slot < done.Length; slot++)
                    {
                        if (done[slot] || !client.IsDone(slot))
                            continue;
                        Verify(scenario, peer, client.Finish(slot), row.Name);
                        done[slot] = true;
                        pending--;
                    }
                }
                while (pending > 0);

                if (batch >= 0)
                    row.Ticks[batch] = Stopwatch.GetTimestamp() - start;
            }

            yield return null;
            allocations.SampleFrame();
            row.TakeAllocations(allocations);
        }

        /// <summary>TurboHTTP awaited on a thread-pool thread; the coroutine only waits and samples the counter.</summary>
        private static IEnumerator RunOnWorker(
            UHttpClient client, LoopbackHttp11Peer peer, Scenario scenario, Row row, FrameAllocations allocations)
        {
            var url = peer.Url(scenario.Path);
            row.Begin(peer);
            var warmup = Task.Run(() => SendSequentialAsync(client, url, scenario, peer, new long[WarmupIterations]));
            var start = Stopwatch.GetTimestamp();
            while (!warmup.IsCompleted)
            {
                yield return null;
                FailWhenOverdue(start, row.Name, WarmupIterations);
            }

            FailWhenFaulted(warmup, row.Name);

            row.EndWarmup(peer);
            CollectGarbage();
            yield return null;
            allocations.Reset();

            var measured = Task.Run(() => SendSequentialAsync(client, url, scenario, peer, row.Ticks));
            start = Stopwatch.GetTimestamp();
            do
            {
                yield return null;
                allocations.SampleFrame();
                row.Frames++;
                FailWhenOverdue(start, row.Name, scenario.Iterations);
            }
            while (!measured.IsCompleted);

            FailWhenFaulted(measured, row.Name);

            yield return null;
            allocations.SampleFrame();
            row.TakeAllocations(allocations);
        }

        private static async Task SendSequentialAsync(
            UHttpClient client, string url, Scenario scenario, LoopbackHttp11Peer peer, long[] ticks)
        {
            for (var i = 0; i < ticks.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                long received;
                using (var response = await SendAsync(client, url, scenario.Upload).ConfigureAwait(false))
                    received = ReadBuffered(response);
                ticks[i] = Stopwatch.GetTimestamp() - start;

                // Thrown, not asserted: this runs off the test's thread, and the coroutine reports the fault.
                var problem = Problem(scenario, peer, received);
                if (problem != null)
                    throw new InvalidOperationException(problem);
            }
        }

        /// <summary>
        /// UnityWebRequest with the main thread spinning on <c>isDone</c>. False, with the request abandoned, when
        /// a request does not complete within <see cref="SpinProbeSeconds"/> without a frame.
        /// </summary>
        private static bool RunSpinning(UwrClient client, LoopbackHttp11Peer peer, Scenario scenario, Row row)
        {
            var url = peer.Url(scenario.Path);
            row.Begin(peer);
            var bound = SpinProbeSeconds * Stopwatch.Frequency;
            for (var i = -WarmupIterations; i < scenario.Iterations; i++)
            {
                if (i == 0)
                {
                    row.EndWarmup(peer);
                    CollectGarbage();
                }

                var start = Stopwatch.GetTimestamp();
                client.Start(0, url, scenario.Upload);
                while (!client.IsDone(0))
                {
                    if (Stopwatch.GetTimestamp() - start > bound)
                    {
                        client.Abandon(0);
                        return false;
                    }

                    Thread.Yield();
                }

                var received = client.Finish(0);
                if (i >= 0)
                    row.Ticks[i] = Stopwatch.GetTimestamp() - start;
                Verify(scenario, peer, received, row.Name);
            }

            return true;
        }

        private static ValueTask<UHttpResponse> SendAsync(UHttpClient client, string url, byte[] upload)
        {
            return upload == null
                ? client.Get(url).SendBufferedAsync()
                : client.Post(url).WithBody(upload).SendBufferedAsync();
        }

        private static long ReadBuffered(UHttpResponse response)
        {
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidOperationException("TurboHTTP: status " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            return response.Body.Length;
        }

        private static void Verify(Scenario scenario, LoopbackHttp11Peer peer, long received, string row)
        {
            var problem = Problem(scenario, peer, received);
            if (problem != null)
                Assert.Fail(row + ": " + problem);
        }

        private static string Problem(Scenario scenario, LoopbackHttp11Peer peer, long received)
        {
            if (received != scenario.ResponseBytes)
            {
                return "response body of " + received.ToString(CultureInfo.InvariantCulture) + " bytes, expected " +
                       scenario.ResponseBytes.ToString(CultureInfo.InvariantCulture);
            }

            if (scenario.Sink && peer.LastSinkBytes != scenario.Upload.Length)
            {
                return "the peer received an upload of " + peer.LastSinkBytes.ToString(CultureInfo.InvariantCulture) +
                       " bytes, expected " + scenario.Upload.Length.ToString(CultureInfo.InvariantCulture);
            }

            return null;
        }

        /// <param name="requests">Requests the wait covers: one, or all of a row awaited on a worker.</param>
        private static void FailWhenOverdue(long start, string row, int requests = 1)
        {
            var seconds = (long)RequestBoundSeconds * requests;
            if (Stopwatch.GetTimestamp() - start > seconds * Stopwatch.Frequency)
                Assert.Fail(row + ": not complete after " + seconds.ToString(CultureInfo.InvariantCulture) + " s");
        }

        /// <summary>
        /// Skips the fixture when the runtime refuses cleartext HTTP (Player Settings, "Allow downloads over
        /// HTTP"): the comparison needs both clients on the same cleartext peer.
        /// </summary>
        private static void SkipWhenCleartextRefused(string message)
        {
            if (message != null && message.IndexOf("Insecure connection", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                TestRequirements.IgnoreEnvironment(
                    "UnityWebRequest refused cleartext HTTP to 127.0.0.1 (" + message +
                    "); set Player Settings > Other Settings > Allow downloads over HTTP to run the comparison.");
            }
        }

        private static void FailWhenFaulted(Task task, string row)
        {
            if (task.IsFaulted)
                Assert.Fail(row + ": " + task.Exception.GetBaseException());
            if (task.IsCanceled)
                Assert.Fail(row + ": canceled");
        }

        private static void CollectGarbage()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private static double ToMicroseconds(double ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;

        private sealed class Scenario
        {
            internal Scenario(string name, string path, byte[] upload, long responseBytes, long transferBytes, int iterations, bool sink)
            {
                Name = name;
                Path = path;
                Upload = upload;
                ResponseBytes = responseBytes;
                TransferBytes = transferBytes;
                Iterations = iterations;
                Sink = sink;
            }

            internal string Name { get; }
            internal string Path { get; }

            /// <summary>The POST body, or null for a GET.</summary>
            internal byte[] Upload { get; }

            internal long ResponseBytes { get; }

            /// <summary>Body bytes one request moves, both directions: the numerator of MiB/s.</summary>
            internal long TransferBytes { get; }

            /// <summary>Measured requests (sequential rows) or batches (concurrent rows).</summary>
            internal int Iterations { get; }

            /// <summary>True when the peer's received byte count is checked after each request.</summary>
            internal bool Sink { get; }
        }

        /// <summary>A client whose requests start on the main thread and are polled from it.</summary>
        private interface IFrameClient
        {
            void Start(int slot, string url, byte[] upload);
            bool IsDone(int slot);

            /// <summary>Checks the completed request of the slot, disposes it and returns its response body length.</summary>
            long Finish(int slot);
        }

        private sealed class UwrClient : IFrameClient, IDisposable
        {
            private readonly UnityWebRequest[] _requests;

            internal UwrClient(int slots)
            {
                _requests = new UnityWebRequest[slots];
            }

            public void Start(int slot, string url, byte[] upload)
            {
                UnityWebRequest request;
                if (upload == null)
                {
                    request = UnityWebRequest.Get(url);
                }
                else
                {
                    request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST)
                    {
                        uploadHandler = new UploadHandlerRaw(upload),
                        downloadHandler = new DownloadHandlerBuffer()
                    };
                }

                request.timeout = RequestBoundSeconds;
                try
                {
                    request.SendWebRequest();
                }
                catch (InvalidOperationException e)
                {
                    request.Dispose();
                    SkipWhenCleartextRefused(e.Message);
                    throw;
                }

                _requests[slot] = request;
            }

            public bool IsDone(int slot) => _requests[slot].isDone;

            public long Finish(int slot)
            {
                var request = _requests[slot];
                _requests[slot] = null;
                try
                {
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        SkipWhenCleartextRefused(request.error);
                        throw new InvalidOperationException("UnityWebRequest: " + request.result + ": " + request.error);
                    }
                    if (request.responseCode != 200)
                        throw new InvalidOperationException("UnityWebRequest: status " + request.responseCode.ToString(CultureInfo.InvariantCulture));
                    return (long)request.downloadedBytes;
                }
                finally
                {
                    request.Dispose();
                }
            }

            internal void Abandon(int slot)
            {
                var request = _requests[slot];
                _requests[slot] = null;
                request?.Dispose();
            }

            public void Dispose()
            {
                for (var slot = 0; slot < _requests.Length; slot++)
                    Abandon(slot);
            }
        }

        private sealed class TurboFrameClient : IFrameClient, IDisposable
        {
            private readonly UHttpClient _client = CreateTurboClient();
            private readonly Task<UHttpResponse>[] _pending;

            internal TurboFrameClient(int slots)
            {
                _pending = new Task<UHttpResponse>[slots];
            }

            public void Start(int slot, string url, byte[] upload)
            {
                // Started on the caller's thread (the main thread), as an await in a MonoBehaviour starts it.
                _pending[slot] = SendAsync(_client, url, upload).AsTask();
            }

            public bool IsDone(int slot) => _pending[slot].IsCompleted;

            public long Finish(int slot)
            {
                var task = _pending[slot];
                _pending[slot] = null;
                using (var response = task.GetAwaiter().GetResult()) // blocking-ok: completed (IsDone was true)
                    return ReadBuffered(response);
            }

            public void Dispose()
            {
                // A failed test leaves requests it never finished: their responses still go back to the pool.
                for (var slot = 0; slot < _pending.Length; slot++)
                {
                    var task = _pending[slot];
                    _pending[slot] = null;
                    task?.ContinueWith(DisposeResponse, TaskScheduler.Default);
                }

                _client.Dispose();
            }

            private static void DisposeResponse(Task<UHttpResponse> task)
            {
                if (task.Status == TaskStatus.RanToCompletion)
                    task.GetAwaiter().GetResult().Dispose(); // blocking-ok: a continuation, the task has completed
            }
        }

        /// <summary>
        /// The profiler's "GC Allocated In Frame" counter, summed over the frames a row samples. The counter
        /// reports a frame after it ended, so a row samples once after each frame it yields.
        /// </summary>
        private sealed class FrameAllocations : IDisposable
        {
            private readonly bool _valid;
            private ProfilerRecorder _recorder;

            internal FrameAllocations()
            {
                Unavailable = ManagedAllocationCounter.UnsafeRuntimeReason;
                if (Unavailable != null)
                    return;

                ManagedAllocationCounter.LogRead(FrameCounterName);
                _recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
                _valid = _recorder.Valid;
                if (!_valid)
                    Unavailable = "the profiler's \"GC Allocated In Frame\" counter is not available on this runtime";
            }

            /// <summary>Why no allocation figure is printed, or null when the counter works.</summary>
            internal string Unavailable { get; }

            internal long Bytes { get; private set; }
            internal long Frames { get; private set; }
            internal double IdleBytesPerFrame { get; private set; }
            internal double IdleFrameMilliseconds { get; private set; }

            internal void Reset()
            {
                Bytes = 0;
                Frames = 0;
            }

            internal void SampleFrame()
            {
                if (!_valid)
                    return;
                Bytes += _recorder.LastValue;
                Frames++;
            }

            /// <summary>Frames in which the test does nothing: what the test runner and the engine allocate, and how long a frame is.</summary>
            internal IEnumerator MeasureIdle(int frames)
            {
                yield return null;
                yield return null;
                Reset();
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < frames; i++)
                {
                    yield return null;
                    SampleFrame();
                }

                IdleFrameMilliseconds = ToMicroseconds(Stopwatch.GetTimestamp() - start) / 1000.0 / frames;
                IdleBytesPerFrame = Frames > 0 ? (double)Bytes / Frames : 0;
                Reset();
            }

            public void Dispose()
            {
                if (_valid)
                    _recorder.Dispose();
            }
        }

        /// <summary>The samples of one client in one scenario: a request each, or a batch of requests each.</summary>
        private sealed class Row
        {
            internal Row(string name, int samples, int requestsPerSample, long transferBytes, bool frameDriven)
            {
                Name = name;
                Ticks = new long[samples];
                RequestsPerSample = requestsPerSample;
                TransferBytes = transferBytes;
                FrameDriven = frameDriven;
            }

            internal string Name { get; }
            internal long[] Ticks { get; }
            internal int RequestsPerSample { get; }
            internal long TransferBytes { get; }
            internal bool FrameDriven { get; }

            /// <summary>Frames the row yielded while it measured.</summary>
            internal long Frames { get; set; }

            /// <summary>The peer's accept count when the row began, and when its warm-up ended.</summary>
            internal int AcceptCountAtStart { get; private set; }
            internal int AcceptCountAfterWarmup { get; private set; }

            /// <summary>The peer's count of <c>Expect: 100-continue</c> requests when the row began.</summary>
            internal int ExpectContinueCountAtStart { get; private set; }

            internal void Begin(LoopbackHttp11Peer peer)
            {
                AcceptCountAtStart = peer.AcceptCount;
                AcceptCountAfterWarmup = AcceptCountAtStart;
                ExpectContinueCountAtStart = peer.ExpectContinueCount;
            }

            internal void EndWarmup(LoopbackHttp11Peer peer)
            {
                AcceptCountAfterWarmup = peer.AcceptCount;
            }

            /// <summary>Managed bytes per request above the idle frames (signed), or null when not measured.</summary>
            internal double? AllocatedBytesPerRequest { get; private set; }

            internal int Requests => Ticks.Length * RequestsPerSample;
            internal double P50Microseconds => Percentile(0.50);
            internal double P95Microseconds => Percentile(0.95);

            internal double MeanMicroseconds
            {
                get
                {
                    double sum = 0;
                    foreach (var value in Ticks)
                        sum += value;
                    return ToMicroseconds(sum / Ticks.Length);
                }
            }

            internal void TakeAllocations(FrameAllocations allocations)
            {
                if (allocations.Unavailable != null || allocations.Frames == 0)
                    return;
                var above = allocations.Bytes - allocations.IdleBytesPerFrame * allocations.Frames;
                AllocatedBytesPerRequest = above / Requests;
            }

            private double Percentile(double quantile)
            {
                var sorted = (long[])Ticks.Clone();
                Array.Sort(sorted);
                var index = (int)Math.Ceiling(quantile * sorted.Length) - 1;
                return ToMicroseconds(sorted[Math.Max(0, Math.Min(sorted.Length - 1, index))]);
            }
        }

        /// <summary>Prints the rows. Nothing is judged: the comparison is for a person to read.</summary>
        private sealed class Report
        {
            internal void PrintEnvironment(FrameAllocations allocations)
            {
                TestContext.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "[UwrCompare][Env] unity={0} platform={1} runtime={2} idle_frame_ms={3:F3} idle_alloc_b_frame={4:F0} alloc_counter={5} turbo_max_connections_per_host={6}",
                    Application.unityVersion,
                    Application.platform,
                    RuntimeLabel(),
                    allocations.IdleFrameMilliseconds,
                    allocations.IdleBytesPerFrame,
                    allocations.Unavailable == null ? "gc-allocated-in-frame" : "none (" + allocations.Unavailable + ")",
                    PlatformConfig.RecommendedMaxConnectionsPerHost));
            }

            internal void Add(Row row, LoopbackHttp11Peer peer)
            {
                var p50 = row.P50Microseconds;
                TestContext.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "[UwrCompare][Bench] {0} unity={1} runtime={2} requests={3} requests_per_sample={4} p50_us={5:F1} p95_us={6:F1} mean_us={7:F1} frames_per_sample={8} connections_opened={9} connections_opened_measured={10} expect_100={11} alloc_b_req={12} mib_s={13:F1}",
                    row.Name,
                    Application.unityVersion,
                    RuntimeLabel(),
                    row.Requests,
                    row.RequestsPerSample,
                    p50,
                    row.P95Microseconds,
                    row.MeanMicroseconds,
                    row.FrameDriven
                        ? ((double)row.Frames / row.Ticks.Length).ToString("F2", CultureInfo.InvariantCulture)
                        : "n/a",
                    peer.AcceptCount - row.AcceptCountAtStart,
                    peer.AcceptCount - row.AcceptCountAfterWarmup,
                    peer.ExpectContinueCount - row.ExpectContinueCountAtStart,
                    row.AllocatedBytesPerRequest.HasValue
                        ? row.AllocatedBytesPerRequest.Value.ToString("F0", CultureInfo.InvariantCulture)
                        : "n/a",
                    row.TransferBytes * row.RequestsPerSample / (p50 / 1_000_000.0) / (1024.0 * 1024.0)));
            }

            internal void Compare(string what, Row turbo, Row unityWebRequest)
            {
                TestContext.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "[UwrCompare][Ratio] {0}: turbo_p50/uwr_p50={1:F3} ({2} vs {3})",
                    what,
                    turbo.P50Microseconds / unityWebRequest.P50Microseconds,
                    turbo.Name,
                    unityWebRequest.Name));
            }

            internal void Skip(string reason)
            {
                TestContext.WriteLine("[UwrCompare][Skip] " + reason);
            }

            private static string RuntimeLabel()
            {
#if ENABLE_IL2CPP
                const string backend = "il2cpp";
#else
                const string backend = "mono";
#endif
                return backend + (Application.isEditor ? "-editor" : "-player");
            }
        }
    }
}
