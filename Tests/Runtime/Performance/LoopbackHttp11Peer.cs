using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// HTTP/1.1 keep-alive peer on loopback for benchmarks that compare two clients in one process: one thread per
    /// connection, <c>GET /bytes/N</c> (N pattern bytes, for the sizes given to the constructor), <c>POST /echo</c>
    /// (the body back) and <c>POST /sink</c> (counts the body, answers empty). The method is not read: only the
    /// target and the body length decide the answer, so a HEAD would get a body.
    /// <para>
    /// Two properties matter for a comparison. It answers <c>Expect: 100-continue</c> with an interim
    /// <c>100 Continue</c>, because a client that sends the header (libcurl does for a large body) otherwise waits
    /// for its own timeout before it sends the body. And a served request allocates nothing on the managed heap
    /// (the head is parsed in place, responses are prebuilt or written into a buffer the connection keeps), so a
    /// process-wide allocation counter read around a run counts the client and not this peer. An accepted
    /// connection does allocate (its thread and about 66 KiB of buffers): <see cref="AcceptCount"/> says how
    /// many a run opened.
    /// </para>
    /// </summary>
    internal sealed class LoopbackHttp11Peer : IDisposable
    {
        private const int HeadLimit = 64 * 1024;
        private const int MaxDecimalDigits = 10;

        private static readonly byte[] ContinueResponse = Ascii("HTTP/1.1 100 Continue\r\n\r\n");
        private static readonly byte[] EmptyOk = Ascii("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
        private static readonly byte[] NotFound = Ascii("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n");
        private static readonly byte[] LengthRequired =
            Ascii("HTTP/1.1 411 Length Required\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        private static readonly byte[] OkHeadPrefix =
            Ascii("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: ");
        private static readonly byte[] BytesPathPrefix = Ascii("/bytes/");
        private static readonly byte[] EchoPath = Ascii("/echo");
        private static readonly byte[] SinkPath = Ascii("/sink");
        private static readonly byte[] ContentLengthName = Ascii("content-length:");
        private static readonly byte[] ExpectName = Ascii("expect:");
        private static readonly byte[] TransferEncodingName = Ascii("transfer-encoding:");
        private static readonly byte[] ContinueToken = Ascii("100-continue");

        private readonly TcpListener _listener;
        private readonly Thread _acceptThread;
        private readonly List<TcpClient> _clients = new List<TcpClient>();
        private readonly Dictionary<int, byte[]> _responses = new Dictionary<int, byte[]>();
        private int _acceptCount;
        private int _requestCount;
        private int _expectContinueCount;
        private long _lastSinkBytes;
        private volatile bool _disposed;

        /// <param name="bodySizes">The N of every <c>/bytes/N</c> the peer serves; any other N is a 404.</param>
        internal LoopbackHttp11Peer(params int[] bodySizes)
        {
            foreach (var size in bodySizes)
                _responses[size] = BuildResponse(Pattern(size));

            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "LoopbackHttp11Peer.Accept" };
            _acceptThread.Start();
        }

        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>Connections accepted so far: what the client under test opened.</summary>
        internal int AcceptCount => Volatile.Read(ref _acceptCount);

        /// <summary>Request heads read so far.</summary>
        internal int RequestCount => Volatile.Read(ref _requestCount);

        /// <summary>Request heads so far that carried <c>Expect: 100-continue</c>.</summary>
        internal int ExpectContinueCount => Volatile.Read(ref _expectContinueCount);

        /// <summary>Body length of the last <c>POST /sink</c>.</summary>
        internal long LastSinkBytes => Interlocked.Read(ref _lastSinkBytes);

        internal string Url(string path) => "http://127.0.0.1:" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture) + path;

        /// <summary>The body bytes of <c>/bytes/N</c>: a fixed pattern, not zeros, also usable as an upload body.</summary>
        internal static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)((i * 31) % 251);
            return bytes;
        }

        public void Dispose()
        {
            _disposed = true;
            _listener.Stop();
            lock (_clients)
            {
                foreach (var client in _clients)
                    client.Close();
                _clients.Clear();
            }
        }

        private void AcceptLoop()
        {
            while (!_disposed)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (SocketException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (InvalidOperationException)
                {
                    // Dispose stopped the listener between the loop's check and the accept.
                    return;
                }

                // Before the client is tracked: once it is, Dispose may close it under this thread.
                client.NoDelay = true;
                lock (_clients)
                {
                    // Dispose has already closed every tracked client: one accepted after that is closed here.
                    if (_disposed)
                    {
                        client.Close();
                        return;
                    }

                    _clients.Add(client);
                }

                Interlocked.Increment(ref _acceptCount);
                new Thread(() => Serve(client)) { IsBackground = true, Name = "LoopbackHttp11Peer.Serve" }.Start();
            }
        }

        private void Serve(TcpClient client)
        {
            var buffer = new byte[HeadLimit];
            var response = new byte[OkHeadPrefix.Length + MaxDecimalDigits + 4 + 1024];
            var buffered = 0;
            try
            {
                var stream = client.GetStream();
                while (!_disposed)
                {
                    int headEnd;
                    while ((headEnd = IndexOfHeadEnd(buffer, buffered)) < 0)
                    {
                        if (buffered == buffer.Length)
                            throw new InvalidDataException("request head over 64 KiB");
                        var read = stream.Read(buffer, buffered, buffer.Length - buffered);
                        if (read == 0)
                            return;
                        buffered += read;
                    }

                    Interlocked.Increment(ref _requestCount);
                    var consumed = headEnd + 4;
                    if (!TryParseHead(buffer, headEnd, out var pathStart, out var pathLength, out var contentLength, out var expectsContinue))
                    {
                        // A chunked or malformed body length: this peer reads Content-Length bodies only.
                        stream.Write(LengthRequired, 0, LengthRequired.Length);
                        return;
                    }

                    // The route is read now: the body below is read over the head's bytes.
                    var isEcho = PathIs(buffer, pathStart, pathLength, EchoPath);
                    var isSink = PathIs(buffer, pathStart, pathLength, SinkPath);
                    var canned = NotFound;
                    if (TryParseBytesPath(buffer, pathStart, pathLength, out var size) && _responses.TryGetValue(size, out var found))
                        canned = found;

                    if (expectsContinue)
                        Interlocked.Increment(ref _expectContinueCount);
                    var inBuffer = (int)Math.Min(contentLength, buffered - consumed);
                    if (expectsContinue && inBuffer < contentLength)
                        stream.Write(ContinueResponse, 0, ContinueResponse.Length);

                    if (isEcho)
                    {
                        if (contentLength > int.MaxValue - response.Length)
                            throw new InvalidDataException("echo body too large");
                        var bodyLength = (int)contentLength;
                        var headLength = WriteOkHead(ref response, bodyLength);
                        Buffer.BlockCopy(buffer, consumed, response, headLength, inBuffer);
                        ReadExactly(stream, response, headLength + inBuffer, bodyLength - inBuffer);
                        Compact(buffer, ref buffered, consumed + inBuffer);
                        stream.Write(response, 0, headLength + bodyLength);
                        continue;
                    }

                    // Discard the body (a GET has none). Whatever was buffered past the head is body, so the
                    // buffer is empty when more of it is still on the wire.
                    var remaining = contentLength - inBuffer;
                    Compact(buffer, ref buffered, consumed + inBuffer);
                    while (remaining > 0)
                    {
                        var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (read == 0)
                            return;
                        remaining -= read;
                    }

                    if (isSink)
                    {
                        Interlocked.Exchange(ref _lastSinkBytes, contentLength);
                        stream.Write(EmptyOk, 0, EmptyOk.Length);
                        continue;
                    }

                    stream.Write(canned, 0, canned.Length);
                }
            }
            catch (IOException)
            {
                // The client closed the connection, or the peer is disposing.
            }
            catch (ObjectDisposedException)
            {
                // Dispose closed the stream under this thread.
            }
            catch (SocketException)
            {
                // The connection was reset.
            }
            catch (InvalidOperationException)
            {
                // Dispose closed the client before this thread took its stream.
            }
            catch (InvalidDataException)
            {
                // A request this peer does not serve (an oversized head or echo body): the connection is closed.
            }
            finally
            {
                client.Close();
            }
        }

        /// <summary>
        /// Reads the request target and the three fields the peer acts on. False for a body it cannot delimit
        /// (Transfer-Encoding, or a Content-Length that is not a decimal number).
        /// </summary>
        private static bool TryParseHead(
            byte[] buffer, int headEnd, out int pathStart, out int pathLength, out long contentLength, out bool expectsContinue)
        {
            pathStart = 0;
            pathLength = 0;
            contentLength = 0;
            expectsContinue = false;

            var lineEnd = IndexOfCrLf(buffer, 0, headEnd);
            var firstSpace = Array.IndexOf(buffer, (byte)' ', 0, lineEnd);
            if (firstSpace < 0)
                return false;
            var secondSpace = Array.IndexOf(buffer, (byte)' ', firstSpace + 1, lineEnd - firstSpace - 1);
            if (secondSpace < 0)
                return false;
            pathStart = firstSpace + 1;
            pathLength = secondSpace - pathStart;

            var lineStart = lineEnd + 2;
            while (lineStart < headEnd)
            {
                lineEnd = IndexOfCrLf(buffer, lineStart, headEnd);
                if (StartsWithIgnoreCase(buffer, lineStart, lineEnd, TransferEncodingName))
                    return false;
                if (StartsWithIgnoreCase(buffer, lineStart, lineEnd, ContentLengthName))
                {
                    if (!TryParseDecimal(buffer, lineStart + ContentLengthName.Length, lineEnd, out contentLength))
                        return false;
                }
                else if (StartsWithIgnoreCase(buffer, lineStart, lineEnd, ExpectName))
                {
                    expectsContinue = ContainsIgnoreCase(buffer, lineStart + ExpectName.Length, lineEnd, ContinueToken);
                }

                lineStart = lineEnd + 2;
            }

            return true;
        }

        private static bool TryParseBytesPath(byte[] buffer, int pathStart, int pathLength, out int size)
        {
            size = 0;
            if (pathLength <= BytesPathPrefix.Length || !StartsWithIgnoreCase(buffer, pathStart, pathStart + pathLength, BytesPathPrefix))
                return false;
            if (!TryParseDecimal(buffer, pathStart + BytesPathPrefix.Length, pathStart + pathLength, out var value) || value > int.MaxValue)
                return false;
            size = (int)value;
            return true;
        }

        private static bool PathIs(byte[] buffer, int pathStart, int pathLength, byte[] path)
        {
            if (pathLength != path.Length)
                return false;
            for (var i = 0; i < path.Length; i++)
            {
                if (buffer[pathStart + i] != path[i])
                    return false;
            }

            return true;
        }

        /// <summary>True when the bytes in [start, end) begin with <paramref name="lowerCasePrefix"/>, ASCII case ignored.</summary>
        private static bool StartsWithIgnoreCase(byte[] buffer, int start, int end, byte[] lowerCasePrefix)
        {
            if (end - start < lowerCasePrefix.Length)
                return false;
            for (var i = 0; i < lowerCasePrefix.Length; i++)
            {
                if (ToLower(buffer[start + i]) != lowerCasePrefix[i])
                    return false;
            }

            return true;
        }

        private static bool ContainsIgnoreCase(byte[] buffer, int start, int end, byte[] lowerCaseToken)
        {
            for (var i = start; i + lowerCaseToken.Length <= end; i++)
            {
                if (StartsWithIgnoreCase(buffer, i, end, lowerCaseToken))
                    return true;
            }

            return false;
        }

        /// <summary>Parses the decimal number in [start, end), spaces and tabs around it allowed.</summary>
        private static bool TryParseDecimal(byte[] buffer, int start, int end, out long value)
        {
            value = 0;
            while (start < end && (buffer[start] == ' ' || buffer[start] == '\t'))
                start++;
            while (end > start && (buffer[end - 1] == ' ' || buffer[end - 1] == '\t'))
                end--;
            if (start == end || end - start > 18)
                return false;
            for (var i = start; i < end; i++)
            {
                var digit = buffer[i] - '0';
                if (digit < 0 || digit > 9)
                    return false;
                value = value * 10 + digit;
            }

            return true;
        }

        private static byte ToLower(byte value)
        {
            return value >= 'A' && value <= 'Z' ? (byte)(value + ('a' - 'A')) : value;
        }

        private static int IndexOfCrLf(byte[] buffer, int start, int end)
        {
            for (var i = start; i + 1 < end; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n')
                    return i;
            }

            return end;
        }

        private static int IndexOfHeadEnd(byte[] buffer, int count)
        {
            for (var i = 3; i < count; i++)
            {
                if (buffer[i - 3] == '\r' && buffer[i - 2] == '\n' && buffer[i - 1] == '\r' && buffer[i] == '\n')
                    return i - 3;
            }

            return -1;
        }

        /// <summary>
        /// Writes "200 OK" with the given Content-Length at the start of <paramref name="response"/>, growing it to
        /// hold the head and the body, and returns the head's length.
        /// </summary>
        private static int WriteOkHead(ref byte[] response, int bodyLength)
        {
            var needed = OkHeadPrefix.Length + MaxDecimalDigits + 4 + bodyLength;
            if (response.Length < needed)
                response = new byte[needed];

            Buffer.BlockCopy(OkHeadPrefix, 0, response, 0, OkHeadPrefix.Length);
            var offset = OkHeadPrefix.Length;

            var digits = 1;
            for (var rest = bodyLength / 10; rest > 0; rest /= 10)
                digits++;
            var value = bodyLength;
            for (var i = digits - 1; i >= 0; i--)
            {
                response[offset + i] = (byte)('0' + value % 10);
                value /= 10;
            }

            offset += digits;
            response[offset++] = (byte)'\r';
            response[offset++] = (byte)'\n';
            response[offset++] = (byte)'\r';
            response[offset++] = (byte)'\n';
            return offset;
        }

        private static byte[] BuildResponse(byte[] body)
        {
            var response = new byte[0];
            var headLength = WriteOkHead(ref response, body.Length);
            Buffer.BlockCopy(body, 0, response, headLength, body.Length);
            Array.Resize(ref response, headLength + body.Length);
            return response;
        }

        private static void ReadExactly(NetworkStream stream, byte[] destination, int offset, int count)
        {
            while (count > 0)
            {
                var read = stream.Read(destination, offset, count);
                if (read == 0)
                    throw new IOException("connection closed inside the request body");
                offset += read;
                count -= read;
            }
        }

        private static void Compact(byte[] buffer, ref int buffered, int consumed)
        {
            Buffer.BlockCopy(buffer, consumed, buffer, 0, buffered - consumed);
            buffered -= consumed;
        }

        private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
    }
}
