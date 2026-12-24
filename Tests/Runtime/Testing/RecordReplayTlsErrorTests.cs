using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1351: a recording stores the error type by name, so a <see cref="UHttpErrorType.TlsError"/> replays as
    /// one, a TLS failure recorded before the type existed keeps replaying as the
    /// <see cref="UHttpErrorType.Unknown"/> it was recorded as, and a name this build does not know is Unknown.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayTlsErrorTests
    {
        private const string Detail = "TLS handshake failed: protocol_version(70)";
        private const string RecordedType = "\"Type\":\"TlsError\"";

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-tls-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [TestCase("TlsError", UHttpErrorType.TlsError)]
        [TestCase("Unknown", UHttpErrorType.Unknown)]
        [TestCase("AddedInALaterVersion", UHttpErrorType.Unknown)]
        public void RecordedTypeName_DecidesTheReplayedType(string recordedName, UHttpErrorType expected)
        {
            var inner = new MockTransport();
            inner.EnqueueError(new UHttpError(UHttpErrorType.TlsError, Detail));
            using (var recorder = new RecordReplayTransport(inner, Options(RecordReplayMode.Record)))
            {
                Assert.AreEqual(UHttpErrorType.TlsError, Dispatch(recorder)?.HttpError.Type);
                recorder.SaveRecordings();
            }

            var text = File.ReadAllText(_path);
            StringAssert.Contains(RecordedType, text);
            File.WriteAllText(_path, text.Replace(RecordedType, "\"Type\":\"" + recordedName + "\""));

            using var replay = new RecordReplayTransport(null, Options(RecordReplayMode.Replay));
            var replayed = Dispatch(replay);

            Assert.IsNotNull(replayed, "The recorded failure was not replayed.");
            Assert.AreEqual(expected, replayed.HttpError.Type);
            Assert.AreEqual(Detail, replayed.HttpError.Message);
            Assert.IsFalse(replayed.HttpError.IsRetryable());
        }

        private RecordReplayTransportOptions Options(RecordReplayMode mode)
        {
            return new RecordReplayTransportOptions
            {
                Mode = mode,
                RecordingPath = _path,
                AutoFlushOnDispose = false
            };
        }

        private static UHttpException Dispatch(RecordReplayTransport transport)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://api.example.test/tls"));
            var handler = new ErrorCollector();
            AssertAsync.Run(() =>
                transport.DispatchAsync(request, handler, new RequestContext(request), CancellationToken.None));
            return handler.Error;
        }

        private sealed class ErrorCollector : IHttpHandler
        {
            public UHttpException Error { get; private set; }

            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
                Error = error;
            }
        }
    }
}
