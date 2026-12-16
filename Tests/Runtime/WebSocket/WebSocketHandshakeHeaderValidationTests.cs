using System;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// Custom opening-handshake headers follow the RFC 9110 field rules (#1151): names are tokens,
    /// values carry no control characters or surrounding whitespace, and the framing headers a
    /// body-less upgrade GET owns cannot be supplied by the caller.
    /// </summary>
    [TestFixture]
    public sealed class WebSocketHandshakeHeaderValidationTests
    {
        private static readonly Uri SocketUri = new Uri("ws://localhost/socket");

        private static WebSocketHandshakeRequest Build(string name, string value)
        {
            return WebSocketHandshake.BuildRequest(
                SocketUri,
                customHeaders: new[] { new KeyValuePair<string, string>(name, value) });
        }

        [TestCase(" X")]
        [TestCase("X ")]
        [TestCase("X Y")]
        [TestCase("Host ")]
        [TestCase(" Host")]
        [TestCase("X\tY")]
        [TestCase("X(Y)")]
        [TestCase("X\"Y")]
        [TestCase("X/Y")]
        [TestCase("X@Y")]
        [TestCase("X\u0000Y")]
        [TestCase("X\u007FY")]
        [TestCase(":path")]
        [TestCase("X\u00E9")]
        [TestCase("")]
        [TestCase((string)null)]
        public void BuildRequest_NonTokenName_Throws(string name)
        {
            var ex = Assert.Throws<ArgumentException>(() => Build(name, "ok"));
            Assert.That(ex.ParamName, Is.EqualTo("name"));
        }

        [TestCase("a\u0000b")]
        [TestCase("a\u0001b")]
        [TestCase("a\u001Fb")]
        [TestCase("a\u007Fb")]
        [TestCase("a\rb")]
        [TestCase("a\nb")]
        [TestCase(" v1")]
        [TestCase("v1 ")]
        [TestCase("\tv2")]
        [TestCase("v2\t")]
        [TestCase("a\u00E9b")]
        [TestCase("a\u0100b")]
        public void BuildRequest_InvalidValue_ThrowsWithoutEchoingValue(string value)
        {
            var ex = Assert.Throws<ArgumentException>(() => Build("X-Custom", value));
            Assert.That(ex.ParamName, Is.EqualTo("value"));
            // Ordinal: a culture-sensitive Contains ignores control characters under ICU, so
            // "a\u0001b" would match the "ab" in "above" in the message.
            Assert.That(ex.Message.IndexOf(value, StringComparison.Ordinal), Is.EqualTo(-1));
        }

        [TestCase("Content-Length")]
        [TestCase("content-length")]
        [TestCase("Transfer-Encoding")]
        [TestCase("TRANSFER-ENCODING")]
        [TestCase("Host")]
        [TestCase("hOsT")]
        [TestCase("Connection")]
        [TestCase("Upgrade")]
        [TestCase("Sec-WebSocket-Key")]
        [TestCase("sec-websocket-version")]
        [TestCase("Sec-WebSocket-Protocol")]
        [TestCase("Sec-WebSocket-Extensions")]
        public void BuildRequest_ReservedName_Throws(string name)
        {
            var ex = Assert.Throws<ArgumentException>(() => Build(name, "1"));
            Assert.That(ex.ParamName, Is.EqualTo("customHeaders"));
        }

        [Test]
        public void BuildRequest_ValidCustomHeaders_AreSerialized()
        {
            var request = WebSocketHandshake.BuildRequest(
                SocketUri,
                customHeaders: new[]
                {
                    new KeyValuePair<string, string>("X-Trace!#$%&'*+-.^_`|~1", "a\tb c"),
                    new KeyValuePair<string, string>("X-Empty", null),
                    new KeyValuePair<string, string>("X-Blank", string.Empty)
                });

            string text = Encoding.ASCII.GetString(request.RequestBytes);
            Assert.That(text.IndexOf("\r\nX-Trace!#$%&'*+-.^_`|~1: a\tb c\r\n", StringComparison.Ordinal), Is.GreaterThanOrEqualTo(0));
            Assert.That(text.IndexOf("\r\nX-Empty: \r\n", StringComparison.Ordinal), Is.GreaterThanOrEqualTo(0));
            Assert.That(text.IndexOf("\r\nX-Blank: \r\n", StringComparison.Ordinal), Is.GreaterThanOrEqualTo(0));
            Assert.That(text.EndsWith("\r\n\r\n", StringComparison.Ordinal), Is.True);
        }
    }
}
