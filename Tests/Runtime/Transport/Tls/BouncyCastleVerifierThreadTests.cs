using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #923: a BouncyCastle handshake never blocks the thread that completed its read while the
    /// platform certificate verifier runs or while it waits for a verifier slot. The handshakes are
    /// real (loopback TLS server); a managed verifier takes the place of the platform one, so the
    /// tests run on Linux too, and every read completes on one <see cref="Pump"/> thread that stands
    /// for the thread pool.
    /// </summary>
    [TestFixture]
    public class BouncyCastleVerifierThreadTests
    {
        private const string Host = "localhost";
        private const byte AlertRecord = 21; // RFC 8446 section 5.1

        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

        // Under the verifier's production bound (10 s), so a thread blocked for it is noticed.
        private static readonly TimeSpan ProbeBound = TimeSpan.FromSeconds(5);

        private ITlsProvider _provider;
        private BouncyCastleLoopbackServer _server;
        private Pump _pump;
        private ManualResetEventSlim _release;
        private byte[][] _savedAnchors;
        private object _savedVerifier;
        private bool _verifierReplaced;

        [SetUp]
        public void SetUp()
        {
            _release = new ManualResetEventSlim(false);
            // First: TearDown restores them also when SetUp ends early.
            _savedAnchors = ServerCertificateVerifier.SnapshotTestTrustAnchors();
#if UNITY_ANDROID && !UNITY_EDITOR
            TestRequirements.IgnoreEnvironment("The Android trust manager holds the platform verifier slot in a player.");
#endif
            _provider = TlsProviderSelector.GetRegisteredProvider(TlsBackend.BouncyCastle);
            if (_provider == null)
                throw TestRequirements.BouncyCastleMissing("no BouncyCastle TLS provider is registered.");

            _server = BouncyCastleLoopbackServer.TryStartTlsAsync(BouncyCastleLoopbackServer.DrainUntilClosedAsync);
            if (_server == null)
                TestRequirements.IgnoreEnvironment("The committed test certificate (TestLocalhostCertificate) could not be loaded in this runtime.");

            // Loading the certificate registered a test anchor, which would bypass the platform verifier.
            ServerCertificateVerifier.RestoreTestTrustAnchors(null);
            _savedVerifier = VerifierSlot().GetValue(null);
            _verifierReplaced = true;
            _pump = new Pump();
        }

        [TearDown]
        public void TearDown()
        {
            _release?.Set();
            if (_verifierReplaced)
                VerifierSlot().SetValue(null, _savedVerifier);
            _verifierReplaced = false;
            _server?.Dispose();
            _pump?.Dispose();
            _server = null;
            _pump = null;
            ServerCertificateVerifier.RestoreTestTrustAnchors(_savedAnchors);
        }

        [Test]
        public void BlockedVerifiers_LeaveTheReadThreadFree_AndEveryHandshakeReachesItsVerifier()
        {
            const int handshakes = 8;
            var release = _release;
            var allEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int entered = 0, onPoolThread = 0;
            Install((chain, host, time) =>
            {
                if (Thread.CurrentThread.IsThreadPoolThread)
                    Interlocked.Increment(ref onPoolThread);
                if (Interlocked.Increment(ref entered) == handshakes)
                    allEntered.TrySetResult(true);
                release.Wait();
                return Trust(chain);
            });

            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(Bound);
                var wraps = new Task<TlsResult>[handshakes];
                for (int i = 0; i < handshakes; i++)
                {
                    var inner = new PumpedStream(await BouncyCastleLoopbackServer.ConnectAsync(_server.Port), _pump);
                    wraps[i] = _provider.WrapAsync(inner, Host, Array.Empty<string>(), cts.Token);
                }

                // One thread runs the continuation of every read: it gets to all of them only if no
                // handshake blocks it.
                await Within(allEntered.Task, ProbeBound, "A verifier that blocks must not hold up the other handshakes.");
                await Within(_pump.Probe(), ProbeBound, "Other continuations must run while the verifiers are blocked.");
                foreach (var wrap in wraps)
                    Assert.IsFalse(wrap.IsCompleted, "No handshake may end before its verdict.");

                release.Set();
                foreach (var wrap in wraps)
                {
                    var tls = await wrap;
                    tls.SecureStream.Dispose();
                }

                Assert.AreEqual(0, onPoolThread, "The verifier must not run on a pool thread.");
                Assert.AreEqual(handshakes, entered, "One verification per handshake.");
            });
        }

        [Test]
        public void WaitForAVerifierSlot_LeavesTheReadThreadFree()
        {
            int entered = 0;
            Install((chain, host, time) =>
            {
                Interlocked.Increment(ref entered);
                return Trust(chain);
            });

            AssertAsync.Run(async () =>
            {
                var limits = PlatformVerifierLimits.Default;
                int taken = 0;
                try
                {
                    for (; taken < limits.MaxRunning; taken++)
                        Assert.IsTrue(limits.TryEnterRunning());

                    using var cts = new CancellationTokenSource(Bound);
                    var inner = new PumpedStream(await BouncyCastleLoopbackServer.ConnectAsync(_server.Port), _pump);
                    var wrap = _provider.WrapAsync(inner, Host, Array.Empty<string>(), cts.Token);
                    await Within(inner.FirstReadDelivered, ProbeBound, "The handshake must not hold the read thread while no slot is free.");
                    await Within(_pump.Probe(), ProbeBound, "Other continuations must run while no slot is free.");
                    Assert.AreEqual(0, entered, "No verifier may run without a slot.");
                    Assert.IsFalse(wrap.IsCompleted);

                    for (; taken > 0; taken--)
                        limits.ExitRunning();
                    (await wrap).SecureStream.Dispose();
                    Assert.AreEqual(1, entered);
                }
                finally
                {
                    for (; taken > 0; taken--)
                        limits.ExitRunning();
                }
            });
        }

        [Test]
        public void Cancel_DuringTheSlotWait_NeverStartsTheVerification()
        {
            int entered = 0;
            Install((chain, host, time) =>
            {
                Interlocked.Increment(ref entered);
                return Trust(chain);
            });

            AssertAsync.Run(async () =>
            {
                var limits = PlatformVerifierLimits.Default;
                int taken = 0;
                try
                {
                    for (; taken < limits.MaxRunning; taken++)
                        Assert.IsTrue(limits.TryEnterRunning());

                    using var cts = new CancellationTokenSource();
                    var inner = new PumpedStream(await BouncyCastleLoopbackServer.ConnectAsync(_server.Port), _pump);
                    var wrap = _provider.WrapAsync(inner, Host, Array.Empty<string>(), cts.Token);
                    await Within(inner.FirstReadDelivered, ProbeBound, "The handshake must be waiting for a slot.");

                    cts.Cancel();
                    Assert.IsInstanceOf<OperationCanceledException>(await FailureOf(wrap));
                    Assert.IsTrue(inner.IsDisposed);

                    // The first slot goes straight to the waiting handshake, so none is held once its
                    // step has ended, and only then.
                    for (; taken > 0; taken--)
                        limits.ExitRunning();
                    Assert.IsTrue(SpinWait.SpinUntil(() => limits.Running == 0, Bound), "Every slot must be given back.");
                    Assert.AreEqual(0, entered, "Nobody waits for this verdict: the verifier must not run.");
                    Assert.AreEqual(1, inner.Writes, "Only the ClientHello was sent.");
                }
                finally
                {
                    for (; taken > 0; taken--)
                        limits.ExitRunning();
                }
            });
        }

        [Test]
        public void ServerFlightInSingleBytes_CompletesWithOneVerification_OnAVerifierThread()
        {
            int entered = 0, offVerifierThread = 0;
            Install((chain, host, time) =>
            {
                Interlocked.Increment(ref entered);
                if (PlatformVerifierThread.Current == null)
                    Interlocked.Increment(ref offVerifierThread);
                return Trust(chain);
            });

            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource(Bound);
                var inner = new PumpedStream(await BouncyCastleLoopbackServer.ConnectAsync(_server.Port), _pump, maxRead: 1);
                (await _provider.WrapAsync(inner, Host, Array.Empty<string>(), cts.Token)).SecureStream.Dispose();
                Assert.AreEqual(1, entered);
                Assert.AreEqual(0, offVerifierThread,
                    "A Certificate record that a later read completes must not be processed on the read thread.");
            });
        }

        [Test]
        public void VerifierThatNeverReturns_FailsTheHandshake_SendsNothing_AndGivesTheReadPathBackOnce()
        {
            var release = _release;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Install((chain, host, time) =>
            {
                entered.TrySetResult(true);
                release.Wait();
                return Trust(chain);
            });

            AssertAsync.Run(async () =>
            {
                var limits = new PlatformVerifierLimits(TimeSpan.FromMilliseconds(500), maxAbandoned: 4, maxRunning: 1);
                var inner = new PumpedStream(await BouncyCastleLoopbackServer.ConnectAsync(_server.Port), _pump);
                var (stream, handshake) = StartHandshake(inner, limits);

                AssertCertificateRejection(await FailureOf(handshake), "platform verifier timed out");
                await Within(entered.Task, Bound, "The handshake must have reached the verifier.");
                int writes = inner.Writes;
                Assert.AreEqual(1, writes, "Only the ClientHello was sent.");
                Assert.IsTrue(inner.IsDisposed, "The connection is closed without waiting for the verifier.");
                Assert.AreEqual(1, limits.Abandoned);
                Assert.AreEqual(1, limits.Running, "The stuck verifier keeps its slot.");
                Assert.AreEqual(1, Field<int>(stream, "_readInProgress"), "The stuck thread still owns the read buffer.");

                release.Set();
                Assert.IsTrue(SpinWait.SpinUntil(() => limits.Running == 0 && limits.Abandoned == 0 &&
                                                       Field<int>(stream, "_readInProgress") == 0 &&
                                                       Field<byte[]>(stream, "_readBuffer") == null, Bound),
                    "The slot, the count, the read path and its buffer must be given back.");
                Assert.AreEqual(writes, inner.Writes, "A late trusted verdict must not send anything.");
            });
        }

        [TestCase("test rejection")]
        [TestCase("platform verifier failed: InvalidOperationException")]
        [TestCase("platform verifier busy")]
        public void NoTrustedVerdict_FailsTheHandshake_AndStillSendsTheAlert(string detail)
        {
            bool busy = detail == "platform verifier busy";
            int entered = 0;
            Install((chain, host, time) =>
            {
                Interlocked.Increment(ref entered);
                if (detail != "test rejection")
                    throw new InvalidOperationException();
                return new CertificateVerificationResult(CertificateVerificationStatus.UntrustedRoot, "test rejection", null);
            });

            AssertAsync.Run(async () =>
            {
                var limits = new PlatformVerifierLimits(
                    busy ? TimeSpan.FromMilliseconds(100) : Bound, maxAbandoned: 4, maxRunning: 1);
                if (busy)
                    Assert.IsTrue(limits.TryEnterRunning());
                var inner = new PumpedStream(await BouncyCastleLoopbackServer.ConnectAsync(_server.Port), _pump);
                var (_, handshake) = StartHandshake(inner, limits);

                AssertCertificateRejection(await FailureOf(handshake), detail);
                Assert.AreEqual(busy ? 0 : 1, entered);
                Assert.AreEqual(2, inner.Writes, "The ClientHello and the alert, nothing else.");
                Assert.AreEqual(AlertRecord, inner.LastRecordType, "RFC 8446 section 6.2: the rejection is reported with an alert.");
                Assert.AreEqual(busy ? 1 : 0, limits.Running);
                Assert.AreEqual(0, limits.Abandoned);
            });
        }

        [Test]
        public void Cancel_DuringVerification_EndsTheCallAtOnce_AndTheLateVerdictSendsNothing()
        {
            var release = _release;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Install((chain, host, time) =>
            {
                entered.TrySetResult(true);
                release.Wait();
                return Trust(chain);
            });

            AssertAsync.Run(async () =>
            {
                using var cts = new CancellationTokenSource();
                var inner = new PumpedStream(await BouncyCastleLoopbackServer.ConnectAsync(_server.Port), _pump);
                var wrap = _provider.WrapAsync(inner, Host, Array.Empty<string>(), cts.Token);
                await Within(entered.Task, Bound, "The handshake must reach the verifier.");

                cts.Cancel(); // must return although the verifier is blocked (#905)
                Assert.IsInstanceOf<OperationCanceledException>(await FailureOf(wrap));
                Assert.IsFalse(release.IsSet);
                Assert.IsTrue(inner.IsDisposed);
                Assert.AreEqual(1, PlatformVerifierLimits.Default.Running, "The running verifier keeps its slot.");

                release.Set();
                Assert.IsTrue(SpinWait.SpinUntil(() => PlatformVerifierLimits.Default.Running == 0, Bound));
                Assert.AreEqual(1, inner.Writes, "Only the ClientHello was sent.");
            });
        }

        private static CertificateVerificationResult Trust(byte[][] chain) =>
            new CertificateVerificationResult(CertificateVerificationStatus.Trusted, null, chain);

        private static void Install(PlatformCertificateVerifier verifier) => VerifierSlot().SetValue(null, verifier);

        private static FieldInfo VerifierSlot()
        {
            var slot = typeof(ServerCertificateVerifier).GetField("s_platformVerifier", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(slot, "ServerCertificateVerifier.s_platformVerifier is missing.");
            return slot;
        }

        /// <summary>
        /// The provider's handshake with its error mapping, on a stream with these limits (the test
        /// assembly does not reference the BouncyCastle assembly, hence the reflection).
        /// </summary>
        private (Stream stream, Task handshake) StartHandshake(Stream inner, PlatformVerifierLimits limits)
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            var handshake = _provider.GetType().GetMethod("HandshakeAsync", instance);
            Assert.IsNotNull(handshake, "BouncyCastleTlsProvider.HandshakeAsync is missing.");
            var streamType = handshake.GetParameters()[0].ParameterType;
            var stream = (Stream)streamType.GetConstructor(instance, null, new[] { typeof(Stream) }, null).Invoke(new object[] { inner });
            streamType.GetProperty("VerifierLimits", instance).SetValue(stream, limits);
            return (stream, (Task)handshake.Invoke(_provider, new object[] { stream, Host, Array.Empty<string>() }));
        }

        private static T Field<T>(object target, string name) =>
            (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);

        private static void AssertCertificateRejection(Exception failure, string detail)
        {
            Assert.IsInstanceOf<TlsHandshakeException>(failure, failure?.ToString());
            Assert.AreEqual(TlsFailureCategory.Certificate, ((TlsHandshakeException)failure).Category);
            StringAssert.Contains(detail, failure.Message);
        }

        private static async Task<Exception> FailureOf(Task task)
        {
            await Within(task, Bound, "The handshake must end.");
            return task.IsCanceled ? new OperationCanceledException() : task.Exception?.GetBaseException();
        }

        private static async Task Within(Task task, TimeSpan bound, string because)
        {
            Assert.AreSame(task, await Task.WhenAny(task, Task.Delay(bound)), because);
        }

        /// <summary>One thread that runs what is posted to it, in order.</summary>
        private sealed class Pump : IDisposable
        {
            private readonly BlockingCollection<Action> _queue = new BlockingCollection<Action>();

            internal Pump()
            {
                new Thread(() =>
                {
                    foreach (var action in _queue.GetConsumingEnumerable())
                        action();
                })
                { IsBackground = true, Name = "TurboHTTP test pump" }.Start();
            }

            internal void Post(Action action)
            {
                try
                {
                    _queue.Add(action);
                }
                catch (InvalidOperationException)
                {
                    // The test is over: a read that ends late has nobody to tell.
                }
            }

            /// <summary>Ends once the pump has run everything posted before.</summary>
            internal Task Probe()
            {
                var ran = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Post(() => ran.TrySetResult(true));
                return ran.Task;
            }

            public void Dispose() => _queue.CompleteAdding();
        }

        /// <summary>A stream whose reads complete on the pump thread, continuations inline as in SAEA.</summary>
        private sealed class PumpedStream : Stream
        {
            private readonly Stream _inner;
            private readonly Pump _pump;
            private readonly int _maxRead;
            private readonly TaskCompletionSource<bool> _firstReadDelivered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _writes;
            private int _lastRecordType;
            private int _disposed;

            internal PumpedStream(Stream inner, Pump pump, int maxRead = int.MaxValue)
            {
                _inner = inner;
                _pump = pump;
                _maxRead = maxRead;
            }

            /// <summary>Ends when the continuation of the first read has returned to the pump.</summary>
            internal Task FirstReadDelivered => _firstReadDelivered.Task;

            /// <summary>Writes that reached the open connection; one on the disposed stream only fails.</summary>
            internal int Writes => Volatile.Read(ref _writes);

            internal int LastRecordType => Volatile.Read(ref _lastRecordType);

            internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                var completion = new TaskCompletionSource<int>(); // inline continuations
                _ = ReadThenPostAsync(buffer.Slice(0, Math.Min(buffer.Length, _maxRead)), completion);
                return new ValueTask<int>(completion.Task);
            }

            private async Task ReadThenPostAsync(Memory<byte> buffer, TaskCompletionSource<int> completion)
            {
                try
                {
                    int read = await _inner.ReadAsync(buffer).ConfigureAwait(false);
                    _pump.Post(() =>
                    {
                        completion.TrySetResult(read);
                        _firstReadDelivered.TrySetResult(true);
                    });
                }
                catch (Exception ex)
                {
                    _pump.Post(() => completion.TrySetException(ex));
                }
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            {
                if (!IsDisposed)
                {
                    Volatile.Write(ref _lastRecordType, buffer.Span[0]);
                    Interlocked.Increment(ref _writes);
                }

                return _inner.WriteAsync(buffer, ct);
            }

            public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                    _inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
