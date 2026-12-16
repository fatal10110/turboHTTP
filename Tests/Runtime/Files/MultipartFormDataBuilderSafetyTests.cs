using System;
using System.Buffers;
using System.IO;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Files;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// A caller-supplied boundary must not occur as a delimiter in a part body (RFC 2046 section
    /// 5.1.1, #1029), and a part Content-Type must be a media-type without control characters
    /// (RFC 7578 section 4.4, RFC 9110 section 8.3.1, #1030).
    /// </summary>
    public class MultipartFormDataBuilderSafetyTests
    {
        private const string Injected =
            "\r\n--bnd\r\nContent-Disposition: form-data; name=\"admin\"\r\n\r\ntrue";

        // --- #1029: caller-supplied boundary inside part payloads ---

        [Test]
        public void Build_FieldWithDelimiterAndPartHeader_Throws()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("comment", "hello" + Injected);

            Assert.Throws<InvalidOperationException>(() => builder.Build());
        }

        [Test]
        public void Build_FieldStartingWithDelimiter_Throws()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("comment", "--bnd\r\nContent-Disposition: form-data; name=\"admin\"\r\n\r\ntrue");

            Assert.Throws<InvalidOperationException>(() => builder.Build());
        }

        [Test]
        public void Build_FieldWithBareLfDelimiter_Throws()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("comment", "a\n--bnd--");

            Assert.Throws<InvalidOperationException>(() => builder.Build());
        }

        [Test]
        public void Build_FieldWithDelimiterAsPrefixOfLongerWord_Throws()
        {
            // A parser matches the delimiter on its prefix, so "--bndx" at a line start still splits.
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("comment", "a\r\n--bndx");

            Assert.Throws<InvalidOperationException>(() => builder.Build());
        }

        [Test]
        public void Build_FileWithDelimiterInContent_Throws()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddFile("f", "a.bin", Encoding.ASCII.GetBytes("abc" + Injected));

            Assert.Throws<InvalidOperationException>(() => builder.Build());
        }

        [Test]
        public void Build_FileStartingWithDelimiter_Throws()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddFile("f", "a.bin", Encoding.ASCII.GetBytes("--bnd--\r\n"));

            Assert.Throws<InvalidOperationException>(() => builder.Build());
        }

        [Test]
        public void Build_DelimiterInLaterPart_Throws()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("ok", "fine");
            builder.AddFile("f", "a.bin", new byte[] { 1, 2, 3 });
            builder.AddField("bad", "x" + Injected);

            Assert.Throws<InvalidOperationException>(() => builder.Build());
        }

        [Test]
        public void WriteTo_DelimiterInPayload_ThrowsBeforeWritingAnything()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("first", "fine");
            builder.AddField("comment", "hello" + Injected);
            var output = new CountingBufferWriter();

            Assert.Throws<InvalidOperationException>(() => builder.WriteTo(output));
            Assert.AreEqual(0, output.Written);
        }

        [Test]
        public void BuildAsOwner_DelimiterInPayload_Throws()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddFile("f", "a.bin", Encoding.ASCII.GetBytes("abc" + Injected));

            Assert.Throws<InvalidOperationException>(() => builder.BuildAsOwner());
        }

        [Test]
        public void ApplyTo_DelimiterInPayload_ThrowsAndLeavesRequestUnchanged()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("comment", "hello" + Injected);

            var client = new UHttpClient(new UHttpClientOptions { Transport = new MockTransport() });
            using var request = client.Post("https://test.com/upload");

            Assert.Throws<InvalidOperationException>(() => builder.ApplyTo(request));
            Assert.IsNull(request.Headers.Get("Content-Type"));
        }

        [Test]
        public void Build_BoundaryTextNotAtLineStart_IsAllowed()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddField("comment", "x--bnd and \r\n-- bnd");
            builder.AddFile("f", "a.bin", Encoding.ASCII.GetBytes("abc--bnd\r\n-bnd"));

            var text = Encoding.UTF8.GetString(builder.Build());

            Assert.That(text, Does.Contain("x--bnd and \r\n-- bnd\r\n"));
            Assert.That(text, Does.Contain("abc--bnd\r\n-bnd\r\n"));
            Assert.That(text, Does.EndWith("--bnd--\r\n"));
        }

        [Test]
        public void Build_DefaultBoundary_UnaffectedByDashedContent()
        {
            var builder = new MultipartFormDataBuilder();
            builder.AddField("comment", "line\r\n--bnd\r\n--");
            builder.AddFile("f", "a.bin", Encoding.ASCII.GetBytes("--x\r\n--y"));

            var text = Encoding.UTF8.GetString(builder.Build());

            Assert.That(text, Does.Contain("line\r\n--bnd\r\n--\r\n"));
            Assert.That(text, Does.EndWith("--" + builder.Boundary + "--\r\n"));
        }

        // --- #1030: part Content-Type validation ---

        [Test]
        public void AddFile_ContentTypeWithCrLfAndInjectedPart_Throws()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            var evil = "text/plain\r\n\r\nx\r\n--bnd\r\nContent-Disposition: form-data; name=\"admin\"\r\n\r\ntrue";

            var ex = Assert.Throws<ArgumentException>(
                () => builder.AddFile("f", "a.txt", new byte[] { 65 }, evil));
            Assert.AreEqual("contentType", ex.ParamName);
            StringAssert.DoesNotContain("admin", Encoding.UTF8.GetString(builder.Build()));
        }

        [TestCase("text/plain\r")]
        [TestCase("text/plain\nX-Evil: 1")]
        [TestCase("text/plain\0")]
        [TestCase("text/plain\u007f")]
        [TestCase("text/plain;\tcharset=utf-8")]
        [TestCase("text/plaïn")]
        [TestCase("")]
        [TestCase("text")]
        [TestCase("text/")]
        [TestCase("/plain")]
        [TestCase(" text/plain")]
        [TestCase("text/plain ")]
        [TestCase("text/plain charset=utf-8")]
        [TestCase("text/plain; charset")]
        [TestCase("text/plain; charset=")]
        [TestCase("text/plain; charset=\"utf-8")]
        [TestCase("text/plain; charset=\"a\r\nb\"")]
        [TestCase("text/plain; name=a b")]
        public void AddFile_InvalidContentType_Throws(string contentType)
        {
            var builder = new MultipartFormDataBuilder();

            var ex = Assert.Throws<ArgumentException>(
                () => builder.AddFile("f", "a.txt", new byte[] { 65 }, contentType));
            Assert.AreEqual("contentType", ex.ParamName);
        }

        [TestCase("image/png")]
        [TestCase("text/plain; charset=utf-8")]
        [TestCase("text/plain;charset=\"utf-8\"")]
        [TestCase("application/vnd.api+json")]
        [TestCase("text/plain; a=b ; c=\"d e \\\" f\"")]
        [TestCase("text/plain;")]
        public void AddFile_ValidContentType_IsWrittenAsPartHeader(string contentType)
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddFile("f", "a.txt", new byte[] { 65 }, contentType);

            var text = Encoding.UTF8.GetString(builder.Build());

            Assert.That(text, Does.Contain("Content-Type: " + contentType + "\r\n\r\nA\r\n"));
        }

        [Test]
        public void AddFile_NullContentType_UsesOctetStream()
        {
            var builder = new MultipartFormDataBuilder("bnd");
            builder.AddFile("f", "a.bin", new byte[] { 65 }, null);

            var text = Encoding.UTF8.GetString(builder.Build());

            Assert.That(text, Does.Contain("Content-Type: " + ContentTypes.OctetStream + "\r\n\r\n"));
        }

        [Test]
        public void AddFileFromDisk_ContentTypeWithCrLf_Throws()
        {
            var path = Path.Combine(TestTempPath.Root, "turbohttp_multipart_" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllBytes(path, new byte[] { 65 });
            try
            {
                var builder = new MultipartFormDataBuilder("bnd");

                var ex = Assert.Throws<ArgumentException>(
                    () => builder.AddFileFromDisk("f", path, "text/plain\r\nX-Evil: 1"));
                Assert.AreEqual("contentType", ex.ParamName);
                Assert.Throws<ArgumentException>(
                    () => builder.AddFileFromDisk("f", path, "text/plain\u0001"));
            }
            finally
            {
                File.Delete(path);
            }
        }

        private sealed class CountingBufferWriter : IBufferWriter<byte>
        {
            private byte[] _buffer = new byte[256];

            public int Written { get; private set; }

            public void Advance(int count) => Written += count;

            public Memory<byte> GetMemory(int sizeHint = 0) => Ensure(sizeHint);

            public Span<byte> GetSpan(int sizeHint = 0) => Ensure(sizeHint).Span;

            private Memory<byte> Ensure(int sizeHint)
            {
                if (_buffer.Length - Written < Math.Max(sizeHint, 1))
                    Array.Resize(ref _buffer, Written + Math.Max(sizeHint, 256));
                return _buffer.AsMemory(Written);
            }
        }
    }
}
