using System;
using System.Collections;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.Files;
using TurboHTTP.Testing;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #632, #730: the rules both protocol stacks apply have one copy, so HTTP/1.1, HTTP/2 and the modules
    /// around them cannot drift apart. The same over the wire:
    /// RawSocketTransportHttp2ConnectionManagementTests.ProtocolParity.
    /// </summary>
    [TestFixture]
    public class ProtocolSharedRulesTests
    {
        private static UHttpRequest NewRequest() =>
            new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/")).WithTimeout(TimeSpan.FromSeconds(1.5));

        private static Exception MapHttp11(Exception ex, bool deadlineExpired)
        {
            var request = NewRequest();
            using var timeout = new CancellationTokenSource();
            if (deadlineExpired)
                timeout.Cancel();
            return RawSocketTransport.MapDispatchAttemptFailure(
                ex, request, new RequestContext(request), timeout, CancellationToken.None);
        }

        [Test]
        public void NetworkFailure_IsTheSameErrorOnBothProtocols()
        {
            Exception[] failures =
            {
                new IOException("connection reset"),
                new SocketException((int)SocketError.ConnectionReset),
                new OperationCanceledException("torn down"),
                new UHttpException(new UHttpError(UHttpErrorType.LimitExceeded, "already mapped")),
                new Http11RequestException("The request body source failed: no file", new FileNotFoundException("no file")),
            };

            foreach (var failure in failures)
            {
                string name = failure.GetType().Name;
                var http11 = (UHttpException)MapHttp11(failure, deadlineExpired: false);
                var http2 = (UHttpException)Http2Connection.ClassifyDispatchFailure(
                    failure, responseStarted: true, connectionClosed: true);
                var http2BeforeResponse = (UHttpException)Http2Connection.ClassifyDispatchFailure(
                    failure, responseStarted: false, connectionClosed: true);

                foreach (var other in new[] { http2, http2BeforeResponse })
                {
                    Assert.AreEqual(http11.HttpError.Type, other.HttpError.Type, name);
                    Assert.AreEqual(http11.HttpError.Message, other.HttpError.Message, name);
                    Assert.AreSame(http11.HttpError.InnerException, other.HttpError.InnerException, name);
                }
            }
        }

        [Test]
        public void SharedMapping_KeepsMappedErrors_AndWrapsTheRestAsNetworkError()
        {
            var mapped = new UHttpException(new UHttpError(UHttpErrorType.Timeout, "mapped"));
            Assert.AreSame(mapped, TransportFailure.Map(mapped));

            var protocolError = new Http2ProtocolException(Http2ErrorCode.FlowControlError, "window overflow");
            var error = TransportFailure.Map(protocolError).HttpError;
            Assert.AreEqual(UHttpErrorType.NetworkError, error.Type);
            Assert.AreEqual(protocolError.Message, error.Message);
            Assert.AreSame(protocolError, error.InnerException);
        }

        [Test]
        public void RequestTimeout_IsTheSameErrorFromTheTransportAndTheMock()
        {
            var expected = RequestTimeoutError.Create(NewRequest().Timeout).HttpError;
            Assert.AreEqual(UHttpErrorType.Timeout, expected.Type);

            var transport = (UHttpException)MapHttp11(new OperationCanceledException(), deadlineExpired: true);
            Assert.AreEqual(expected.Type, transport.HttpError.Type);
            Assert.AreEqual(expected.Message, transport.HttpError.Message);

            AssertAsync.Run(async () =>
            {
                // The mock's delay outlives the deadline, so only the deadline can end the request.
                using var mock = new MockTransport();
                mock.EnqueueResponse(HttpStatusCode.OK, delay: TimeSpan.FromMinutes(5));
                using var client = new UHttpClient(new UHttpClientOptions { Transport = mock });
                var timeout = TimeSpan.FromMilliseconds(20);

                var failure = await TestHelpers.AssertThrowsAsync<UHttpException>(async () =>
                {
                    using var response = await client.Get("https://example.test/").WithTimeout(timeout).SendBufferedAsync();
                });

                Assert.AreEqual(UHttpErrorType.Timeout, failure.HttpError.Type);
                Assert.AreEqual(RequestTimeoutError.Create(timeout).HttpError.Message, failure.HttpError.Message);
            });
        }

        [Test]
        public void TokenRule_IsTheSameInCoreTransportAndFiles()
        {
            // RFC 9110 Section 5.6.2 tchar, spelled out independently of the shared table.
            const string tchars =
                "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

            for (int i = 0; i <= 0x17F; i++)
            {
                char c = (char)i;
                bool expected = tchars.IndexOf(c) >= 0;
                string token = "x" + c + "y";
                string label = "U+" + i.ToString("X4");

                Assert.AreEqual(expected, HttpFieldSyntax.IsTokenChar(c), "table " + label);
                Assert.AreEqual(expected, Accepts(() => NewRequest().WithHeader(token, "v")), "Core header " + label);
                Assert.AreEqual(
                    expected,
                    Accepts(() => NewRequest().WithRequestTrailers(new[] { token }, () => null)),
                    "Core trailer " + label);
                Assert.AreEqual(
                    expected, Accepts(() => HttpFieldValidator.ValidateField(token, "v")), "Transport " + label);

                Assert.AreEqual(
                    expected,
                    Accepts(() => new MultipartFormDataBuilder().AddFile("f", "f", new byte[1], "a/b; " + token + "=v")),
                    "Files " + label);
            }
        }

        [Test]
        public void ProhibitedTrailerSet_IsNotReachableFromOutside()
        {
            const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            int sets = 0;
            foreach (var field in typeof(TrailerFieldValidator).GetFields(all))
            {
                if (!typeof(IEnumerable).IsAssignableFrom(field.FieldType))
                    continue;

                sets++;
                Assert.IsTrue(field.IsPrivate && field.IsInitOnly, field.Name);
            }

            Assert.AreEqual(1, sets, "one set for requests and responses");
        }

        [TestCase("X-Sum", "X-Sum", null)]
        [TestCase("X-Sum,X-Other", "X-Sum, X-Other", null)]
        [TestCase("authorization,X-Sum,HOST,X-Other", "X-Sum, X-Other", "authorization, HOST")]
        [TestCase("Content-Length", null, "Content-Length")]
        public void DeclaredTrailers_AreAnnouncedWithoutTheProhibitedOnes(string declared, string announced, string omitted)
        {
            var names = declared.Split(',');
            Assert.AreEqual(announced, TrailerFieldValidator.BuildTrailerHeaderValue(names));
            Assert.AreEqual(omitted, TrailerFieldValidator.GetProhibitedRequestTrailers(names));
        }

        [Test]
        public void DeclaredTrailers_NoneDeclared_AnnouncesNothing()
        {
            Assert.IsNull(TrailerFieldValidator.BuildTrailerHeaderValue(null));
            Assert.IsNull(TrailerFieldValidator.BuildTrailerHeaderValue(Array.Empty<string>()));
        }

        private static bool Accepts(Action validate)
        {
            try
            {
                validate();
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }
}
