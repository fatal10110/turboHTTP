using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using static TurboHTTP.Tests.Testing.RecordReplayRoundTrip;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// #1868: a response whose content coding is cut or fails its checksum fails the recording instead of being stored
    /// as a complete, shorter body. The bodies are forms: a cut form still parses, so nothing else notices. Complete
    /// codings of every accepted shape are stored as before, and request bodies keep the keys they had.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayCodingIntegrityTests
    {
        private const string FormType = "application/x-www-form-urlencoded";
        private const string Secret = "SECRET-VALUE-1868";

        // RFC 1951: a last, empty block with fixed codes.
        private static readonly byte[] EmptyDeflate = { 0x03, 0x00 };

        private RecordReplayRoundTrip _recording;

        [SetUp]
        public void SetUp()
        {
            _recording = new RecordReplayRoundTrip();
        }

        [TearDown]
        public void TearDown()
        {
            _recording.Dispose();
        }

        [Test]
        public void FormCutInTheMiddle_FailsTheRecording(
            [Values("gzip", "zlib", "raw", "zlib in gzip")] string format)
        {
            var body = Code(format, Form(80 * 1000));

            AssertRefused(format, Cut(body, body.Length / 2), "it ends early");
        }

        // Every length: inside the header, the data and the trailer.
        [Test]
        public void ShortFormCutAnywhere_FailsTheRecording([Values("gzip", "zlib", "raw")] string format)
        {
            var body = Code(format, Form(60));
            for (var length = 1; length < body.Length; length++)
                AssertRefused(format, Cut(body, length), "could not be decoded for redaction");
        }

        [Test]
        public void ChangedTrailer_FailsTheRecording([Values("gzip", "zlib")] string format)
        {
            var body = Code(format, Form(5000));
            // gzip: CRC32, ISIZE. zlib: Adler-32.
            for (var i = 1; i <= (format == "gzip" ? 8 : 4); i++)
            {
                var changed = (byte[])body.Clone();
                changed[changed.Length - i] ^= 0x01;
                AssertRefused(format, changed, "its checksum");
            }
        }

        // The data ends at each distance from the portions in which the inflater gets its input.
        [Test]
        public void CompleteBody_OfAnyCodedLength_IsStored([Values("gzip", "zlib", "raw", "gzip members")] string format)
        {
            var random = new Random(1868);
            for (var size = 1980; size < 2080; size++)
            {
                // Random letters in stored blocks, so the coded length grows with the size.
                var form = Letters(random, size);
                AssertStored(format, Code(format, form, CompressionLevel.NoCompression), form);
            }
        }

        [Test]
        public void CompleteBody_IsStoredLikeTheIdentityBody(
            [Values("gzip", "zlib", "raw", "gzip members", "zlib in gzip")] string format,
            [Values(0, 60, 80 * 1000)] int size)
        {
            var form = size == 0 ? Array.Empty<byte>() : Form(size);

            AssertStored(format, Code(format, form), form);
        }

        [Test]
        public void CutNextMember_FailsTheRecording()
        {
            var form = Form(60);
            var first = Code("gzip", form);
            var second = Code("gzip", Utf8("&b=2"));
            for (var length = 1; length < second.Length; length++)
                AssertRefused("gzip", Join(first, Cut(second, length)), "could not be decoded for redaction");

            AssertStored("gzip", Join(first, second), Join(form, Utf8("&b=2")));
        }

        [Test]
        public void EmptyMembers_BetweenOthers_AreAccepted()
        {
            var form = Form(60);
            var member = Code("gzip", form);
            var empty = Join(GzipHeader(0), EmptyDeflate, new byte[8]);

            AssertStored("gzip", Join(empty, member, empty, empty), form);
        }

        // RFC 1950 section 2.2: such bytes are not part of the stream. They were ignored before, too.
        [Test]
        public void OtherBytesAfterTheCoding_AreIgnored(
            [Values("gzip", "zlib", "raw", "gzip members")] string format,
            [Values(1, 2, 8, 9000)] int count)
        {
            var form = Form(3000);
            foreach (var value in new byte[] { 0x00, 0x0A, 0xFF })
                AssertStored(format, Join(Code(format, form), Enumerable.Repeat(value, count).ToArray()), form);
        }

        // RFC 1952 section 2.3: FEXTRA, FNAME, FCOMMENT and FHCRC, alone and together.
        [Test]
        public void OptionalHeaderFields_AreSkipped([Values(0x01, 0x02, 0x04, 0x08, 0x10, 0x1F)] int flags)
        {
            var form = Form(3000);
            var member = Code("gzip", form);
            var header = GzipHeader(flags);
            var body = Join(header, member.Skip(10).ToArray());

            AssertStored("gzip", body, form);
            for (var length = 1; length <= header.Length; length++)
                AssertRefused("gzip", Cut(body, length), "it ends early");
        }

        // ID1, ID2, CM and a reserved flag. After a member, bytes without its IDs do not begin another one.
        [TestCase(0, false)]
        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(3, false)]
        [TestCase(2, true)]
        [TestCase(3, true)]
        public void InvalidMemberHeader_FailsTheRecording(int index, bool secondMember)
        {
            var member = Code("gzip", Form(60));
            var changed = (byte[])member.Clone();
            changed[index] ^= 0x80;

            AssertRefused("gzip", secondMember ? Join(member, changed) : changed, "a gzip member header is invalid");
        }

        [Test]
        public void WrongHeaderCrc_FailsTheRecording()
        {
            var header = GzipHeader(0x02);
            header[header.Length - 1] ^= 0x01;

            AssertRefused("gzip", Join(header, Code("gzip", Form(60)).Skip(10).ToArray()), "its checksum");
        }

        // RFC 1950 section 2.3: FDICT with an unknown dictionary is an error.
        [Test]
        public void PresetDictionary_FailsTheRecording()
        {
            var body = Join(new byte[] { 0x78, 0x20, 0, 0, 0, 1 }, Code("zlib", Form(60)).Skip(2).ToArray());
            Assert.AreEqual(0, ((body[0] << 8) | body[1]) % 31, "test premise: a zlib header");

            AssertRefused("zlib", body, "preset dictionary");
        }

        // The transport reported an error after half of the body: Replay delivers that error, never the body.
        [Test]
        public void CutBody_OfAFailedExchange_DoesNotFailTheRecording([Values("gzip", "zlib", "raw")] string format)
        {
            var body = Code(format, Form(80 * 1000));
            var request = new UHttpRequest(HttpMethod.GET, new Uri(Url));
            using (var transport = new RecordReplayTransport(
                       new BreakingTransport(FormType, CodingOf(format), Cut(body, body.Length / 2)),
                       new RecordReplayTransportOptions
                       {
                           Mode = RecordReplayMode.Record,
                           RecordingPath = _recording.Path,
                           AutoFlushOnDispose = false
                       }))
            {
                StringAssert.Contains("connection reset", Dispatch(transport, request).Error);
                transport.SaveRecordings();
            }

            StringAssert.Contains("connection reset", _recording.Replay(new UHttpRequest(HttpMethod.GET, new Uri(Url))).Error);
        }

        // Existing recordings hold the hash of what the platform decodes, so a request body is not held to its trailer.
        [Test]
        public void CutRequestBody_KeepsItsKey([Values("gzip", "zlib", "raw")] string format)
        {
            var body = Code(format, Form(80 * 1000));
            body = Cut(body, body.Length / 2);
            var expected = PlatformDecode(format, body);
            _recording.Record(
                Post(body, ("Content-Type", FormType), ("Content-Encoding", CodingOf(format))));

            Assert.AreEqual(
                expected == null ? "body-not-compared" : _recording.Hmac(expected),
                _recording.ReadEntries()[0].RequestBodyHash);
            Assert.AreEqual(
                "ok",
                _recording.Replay(Post(body, ("Content-Type", FormType), ("Content-Encoding", CodingOf(format)))).Body);
        }

        private void AssertStored(string format, byte[] coded, byte[] expected)
        {
            _recording.Record((
                Post(null), Response.Of(coded, ("Content-Type", FormType), ("Content-Encoding", CodingOf(format)))));

            CollectionAssert.AreEqual(expected, _recording.ReadEntries()[0].ResponseBody ?? Array.Empty<byte>());
            Assert.IsNull(_recording.ReadEntries()[0].ResponseHeader("Content-Encoding"));
        }

        private void AssertRefused(string format, byte[] coded, string reason)
        {
            File.Delete(_recording.Path);
            var save = Assert.Throws<InvalidOperationException>(() => _recording.Record((
                Post(null), Response.Of(coded, ("Content-Type", FormType), ("Content-Encoding", CodingOf(format))))));

            StringAssert.Contains(reason, save.Message);
            StringAssert.DoesNotContain(Secret, save.Message);
            Assert.IsFalse(File.Exists(_recording.Path), "no file is written");
        }

        private static string CodingOf(string format)
        {
            switch (format)
            {
                case "zlib":
                case "raw":
                    return "deflate";
                case "zlib in gzip":
                    return "deflate, gzip";
                default:
                    return "gzip";
            }
        }

        private static byte[] Code(
            string format, byte[] data, CompressionLevel level = CompressionLevel.Optimal)
        {
            using var output = new MemoryStream();
            switch (format)
            {
                case "raw":
                    using (var deflate = new DeflateStream(output, level, leaveOpen: true))
                        deflate.Write(data, 0, data.Length);
                    // The class libraries write nothing at all for an empty body.
                    return output.Length == 0 ? EmptyDeflate : output.ToArray();
                case "zlib":
                    return Join(new byte[] { 0x78, 0x9C }, Code("raw", data, level), Adler32(data));
                case "zlib in gzip":
                    return Code("gzip", Code("zlib", data, level), level);
                case "gzip members":
                    var half = data.Length / 2;
                    return Join(
                        Code("gzip", data.Take(half).ToArray(), level), Code("gzip", data.Skip(half).ToArray(), level));
                default:
                    if (data.Length == 0)
                        return Join(GzipHeader(0), EmptyDeflate, new byte[8]);
                    using (var gzip = new GZipStream(output, level, leaveOpen: true))
                        gzip.Write(data, 0, data.Length);
                    return output.ToArray();
            }
        }

        // What the recorder has always taken a request body for: null when the platform reports the cut.
        private static byte[] PlatformDecode(string format, byte[] coded)
        {
            var source = new MemoryStream(coded);
            if (format == "zlib")
                source.Position = 2;
            using var inflater = format == "gzip"
                ? (Stream)new GZipStream(source, CompressionMode.Decompress)
                : new DeflateStream(source, CompressionMode.Decompress);
            using var output = new MemoryStream();
            try
            {
                inflater.CopyTo(output);
                return output.ToArray();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static byte[] GzipHeader(int flags)
        {
            var header = new List<byte> { 0x1F, 0x8B, 8, (byte)flags, 0, 0, 0, 0, 0, 0xFF };
            if ((flags & 0x04) != 0)
                header.AddRange(new byte[] { 5, 0, (byte)'A', (byte)'p', 1, 0, 0 });
            if ((flags & 0x08) != 0)
                header.AddRange(Utf8("form.txt\0"));
            if ((flags & 0x10) != 0)
                header.AddRange(Utf8("a comment\0"));
            if ((flags & 0x02) != 0)
            {
                var crc = Crc32(header);
                header.Add((byte)crc);
                header.Add((byte)(crc >> 8));
            }

            return header.ToArray();
        }

        private static uint Crc32(IEnumerable<byte> data)
        {
            var crc = uint.MaxValue;
            foreach (var value in data)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                    crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }

            return ~crc;
        }

        private static byte[] Adler32(byte[] data)
        {
            uint a = 1, b = 0;
            foreach (var value in data)
            {
                a = (a + value) % 65521;
                b = (b + a) % 65521;
            }

            return new[] { (byte)(b >> 8), (byte)b, (byte)(a >> 8), (byte)a };
        }

        // Nothing in it is redacted, so it is stored as decoded.
        private static byte[] Form(int size)
        {
            var random = new Random(1868);
            var form = new StringBuilder("note=" + Secret);
            for (var i = 0; form.Length < size; i++)
                form.Append("&f").Append(i).Append('=').Append(random.Next());
            return Utf8(form.ToString());
        }

        private static byte[] Letters(Random random, int size)
        {
            var letters = new byte[size];
            for (var i = 0; i < size; i++)
                letters[i] = (byte)('a' + random.Next(26));
            letters[1] = (byte)'=';
            return letters;
        }

        private static byte[] Cut(byte[] body, int length) => body.Take(length).ToArray();

        private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

        // Answers with a body that breaks off, as on a lost connection, after the given bytes.
        private sealed class BreakingTransport : IHttpTransport
        {
            private readonly string _contentType;
            private readonly string _coding;
            private readonly byte[] _received;

            internal BreakingTransport(string contentType, string coding, byte[] received)
            {
                _contentType = contentType;
                _coding = coding;
                _received = received;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                var headers = new HttpHeaders();
                headers.Set("Content-Type", _contentType);
                headers.Set("Content-Encoding", _coding);
                return handler.OnResponseStartAsync(200, headers, new BreakingBody(_received), context).AsTask();
            }

            public void Dispose()
            {
            }
        }

        private sealed class BreakingBody : IResponseBodySource
        {
            private readonly RecordReplayTestBodySource _received;

            internal BreakingBody(byte[] received)
            {
                _received = new RecordReplayTestBodySource(received, streamed: true, chunkSize: 4096);
            }

            public long? Length => null;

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
                var read = await _received.ReadAsync(destination, ct);
                return read > 0 ? read : throw Reset();
            }

            public ValueTask DrainAsync(CancellationToken ct) => throw Reset();

            public ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct) => throw Reset();

            public void Abort()
            {
            }

            public ValueTask DisposeAsync() => default;

            private static UHttpException Reset()
            {
                return new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "connection reset"));
            }
        }
    }
}
