using System;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// UHttpException.ToString keeps the structured error line and adds the stack trace and the
    /// inner exception chain (#568).
    /// </summary>
    public class UHttpExceptionToStringTests
    {
        [Test]
        public void ToString_IncludesStructuredLineInnerExceptionAndStackTrace()
        {
            var exception = Capture(() => ThrowWrapped());

            var text = exception.ToString();

            Assert.That(text, Does.StartWith("UHttpException: [NetworkError] (HTTP 502) connect failed"));
            Assert.That(text, Does.Contain(typeof(UHttpException).FullName + ": connect failed"));
            Assert.That(text, Does.Contain(typeof(SocketException).FullName));
            Assert.That(text, Does.Contain(nameof(ThrowWrapped)));
            // A stack frame line: .NET indents it with three spaces, Mono and IL2CPP with two (#1513).
            Assert.IsTrue(Regex.IsMatch(text, @"\n[ \t]+at "), "no stack frame line in: " + text);
        }

        [Test]
        public void ToString_MessageIsTheErrorMessageOnly()
        {
            var exception = Capture(() => ThrowWrapped());

            // The exception message is unchanged: the error's (caller-redacted) message.
            Assert.AreEqual("connect failed", exception.Message);
            Assert.IsInstanceOf<SocketException>(exception.InnerException);
        }

        [Test]
        public void ToString_WithoutInnerException_KeepsStructuredLine()
        {
            var exception = new UHttpException(new UHttpError(UHttpErrorType.Timeout, "timed out"));

            var text = exception.ToString();

            Assert.That(text, Does.StartWith("UHttpException: [Timeout] timed out"));
            Assert.That(text, Does.Contain(typeof(UHttpException).FullName + ": timed out"));
        }

        private static void ThrowWrapped()
        {
            try
            {
                throw new SocketException((int)SocketError.ConnectionRefused);
            }
            catch (SocketException socketException)
            {
                throw new UHttpException(new UHttpError(
                    UHttpErrorType.NetworkError,
                    "connect failed",
                    socketException,
                    HttpStatusCode.BadGateway));
            }
        }

        private static UHttpException Capture(Action action)
        {
            try
            {
                action();
            }
            catch (UHttpException exception)
            {
                return exception;
            }

            Assert.Fail("Expected a UHttpException.");
            return null;
        }
    }
}
