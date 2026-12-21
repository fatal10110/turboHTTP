using System;
using System.Buffers;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.JSON.SystemTextJson;
using Stj = System.Text.Json;

namespace TurboHTTP.Tests.JSON.SystemTextJson
{
    // In Unity this compiles only with TURBOHTTP_USE_SYSTEM_TEXT_JSON (the asmdef's define constraint): the
    // shadow build's editor-opt-in variant builds it against the System.Text.Json NuGet package (#1036).
    // The Unity-free unit harness (Tools~/unit-tests) compiles the adapter source in and runs these tests
    // without the define, so the tests of the define-gated TurboHTTP.JSON overload sit behind #if.
    [TestFixture]
    public class SystemTextJsonSerializerTests
    {
        public sealed class Dto
        {
            public string Name { get; set; }
            public int Count { get; set; }
        }

        private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

        [Test]
        public void StringRoundTrip_PreservesValues()
        {
            var serializer = new SystemTextJsonSerializer();

            var json = serializer.Serialize(new Dto { Name = "a", Count = 2 });
            var back = serializer.Deserialize<Dto>(json);

            Assert.AreEqual("{\"Name\":\"a\",\"Count\":2}", json);
            Assert.AreEqual("a", back.Name);
            Assert.AreEqual(2, back.Count);
        }

        [Test]
        public void NonGenericOverloads_UseTheGivenType()
        {
            var serializer = new SystemTextJsonSerializer();

            var json = serializer.Serialize(new Dto { Name = "b", Count = 3 }, typeof(Dto));
            var back = (Dto)serializer.Deserialize(json, typeof(Dto));

            Assert.AreEqual("b", back.Name);
            Assert.AreEqual(3, back.Count);
        }

        [Test]
        public void Options_ArePassedThrough()
        {
            var options = new Stj.JsonSerializerOptions { PropertyNamingPolicy = Stj.JsonNamingPolicy.CamelCase };
            var serializer = new SystemTextJsonSerializer(options);

            Assert.AreSame(options, serializer.Options);
            Assert.AreEqual("{\"name\":\"c\",\"count\":4}", serializer.Serialize(new Dto { Name = "c", Count = 4 }));
            Assert.AreEqual(4, serializer.Deserialize<Dto>("{\"name\":\"c\",\"count\":4}").Count);
        }

        [Test]
        public void BufferWriter_ReceivesTheUtf8Document()
        {
            var serializer = new SystemTextJsonSerializer();
            var output = new GrowingBufferWriter();

            serializer.Serialize(new Dto { Name = "\u00e9", Count = 5 }, output);

            Assert.AreEqual(serializer.Serialize(new Dto { Name = "\u00e9", Count = 5 }),
                Encoding.UTF8.GetString(output.WrittenArray()));
        }

        [Test]
        public void BufferWriter_HonoursWriteIndented()
        {
            var serializer = new SystemTextJsonSerializer(new Stj.JsonSerializerOptions { WriteIndented = true });
            var output = new GrowingBufferWriter();

            serializer.Serialize(new Dto { Name = "d", Count = 6 }, output);

            StringAssert.Contains("\n", Encoding.UTF8.GetString(output.WrittenArray()));
        }

        [TestCase(1)]
        [TestCase(3)]
        [TestCase(7)]
        public void MultiSegmentSequence_IsReadAcrossSegments(int segmentSize)
        {
            var serializer = new SystemTextJsonSerializer();
            var bytes = Encoding.UTF8.GetBytes("{\"Name\":\"segmented\",\"Count\":12345}");

            var dto = serializer.Deserialize<Dto>(Segments(bytes, segmentSize));

            Assert.AreEqual("segmented", dto.Name);
            Assert.AreEqual(12345, dto.Count);
        }

        [Test]
        public void LeadingByteOrderMark_IsIgnored()
        {
            var serializer = new SystemTextJsonSerializer();
            var body = Encoding.UTF8.GetBytes("{\"Count\":7}");
            var withBom = new byte[Utf8Bom.Length + body.Length];
            Utf8Bom.CopyTo(withBom, 0);
            body.CopyTo(withBom, Utf8Bom.Length);

            Assert.AreEqual(7, serializer.Deserialize<Dto>(Segments(withBom, 2)).Count);
            Assert.AreEqual(7, serializer.Deserialize<Dto>("\uFEFF{\"Count\":7}").Count);
        }

        [Test]
        public void InvalidJson_ThrowsJsonSerializationException_WithTheSerializerError()
        {
            var serializer = new SystemTextJsonSerializer();

            var fromString = Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<Dto>("{\"Count\":"));
            var fromSequence = Assert.Throws<JsonSerializationException>(
                () => serializer.Deserialize<Dto>(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("{\"Count\":"))));

            Assert.IsInstanceOf<Stj.JsonException>(fromString.InnerException);
            Assert.IsInstanceOf<Stj.JsonException>(fromSequence.InnerException);
        }

        [Test]
        public void TypeMismatch_ThrowsJsonSerializationException_WithoutThePayload()
        {
            var serializer = new SystemTextJsonSerializer();

            var ex = Assert.Throws<JsonSerializationException>(
                () => serializer.Deserialize<Dto>("{\"Count\":\"secret-token\"}"));

            Assert.IsInstanceOf<Stj.JsonException>(ex.InnerException);
            StringAssert.DoesNotContain("secret-token", ex.Message);
        }

        [Test]
        public void TrailingDataAfterTheValue_IsRejectedOnTheSequencePath()
        {
            var serializer = new SystemTextJsonSerializer();
            var bytes = Encoding.UTF8.GetBytes("{\"Count\":1} {\"Count\":2}");

            Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<Dto>(Segments(bytes, 4)));
            Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<Dto>("{\"Count\":1} {\"Count\":2}"));
            Assert.AreEqual(1, serializer.Deserialize<Dto>(Segments(Encoding.UTF8.GetBytes("{\"Count\":1} \r\n"), 4)).Count);
        }

        [Test]
        public void EmptyInput_ThrowsJsonSerializationException()
        {
            var serializer = new SystemTextJsonSerializer();

            Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<Dto>((string)null));
            Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<Dto>(string.Empty));
            Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<Dto>(ReadOnlySequence<byte>.Empty));
            Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<Dto>(new ReadOnlySequence<byte>(Utf8Bom)));
        }

        [Test]
        public void ExcessiveNesting_ThrowsJsonSerializationException()
        {
            var serializer = new SystemTextJsonSerializer();
            var json = new string('[', 65) + new string(']', 65);

            Assert.Throws<JsonSerializationException>(() => serializer.Deserialize<object>(json));
            Assert.Throws<JsonSerializationException>(
                () => serializer.Deserialize<object>(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json))));
        }

        [Test]
        public void NullArguments_ThrowArgumentNullException()
        {
            var serializer = new SystemTextJsonSerializer();

            Assert.Throws<ArgumentNullException>(() => serializer.Serialize(new Dto(), (IBufferWriter<byte>)null));
            Assert.Throws<ArgumentNullException>(() => serializer.Serialize(new Dto(), (Type)null));
            Assert.Throws<ArgumentNullException>(() => serializer.Deserialize("{}", null));
        }

        [Test]
        public void SetDefault_RoutesWithJsonBodyThroughTheAdapter()
        {
            var previous = JsonSerializer.Default;
            try
            {
                JsonSerializer.SetDefault(new SystemTextJsonSerializer(
                    new Stj.JsonSerializerOptions { PropertyNamingPolicy = Stj.JsonNamingPolicy.CamelCase }));
                using var request = new UHttpRequest(HttpMethod.POST, new Uri("http://localhost/dto"))
                    .WithJsonBody(new Dto { Name = "e", Count = 8 });

                Assert.IsTrue(request.TryGetBufferedContent(out var body));
                Assert.AreEqual("{\"name\":\"e\",\"count\":8}", Encoding.UTF8.GetString(body.ToArray()));
            }
            finally
            {
                JsonSerializer.Default = previous;
            }
        }

#if TURBOHTTP_USE_SYSTEM_TEXT_JSON
        // Moved from Tests/Runtime/Core/UHttpClientTests.Builders.cs: the TurboHTTP.Tests.Runtime asmdef
        // overrides its references and lists no System.Text.Json.dll, so it cannot compile this in Unity.
        [Test]
        public void RequestBuilder_WithJsonBody_WithOptions_AcceptsJsonSerializerOptions()
        {
            var options = new Stj.JsonSerializerOptions { WriteIndented = false };

            using var request = new UHttpRequest(HttpMethod.POST, new Uri("http://example.com/"))
                .WithJsonBody(new Dto { Name = "Test" }, options);

            Assert.AreEqual("application/json", request.Headers.Get("Content-Type"));
            Assert.IsTrue(request.TryGetBufferedContent(out var body));
            Assert.AreEqual("{\"Name\":\"Test\",\"Count\":0}", Encoding.UTF8.GetString(body.ToArray()));
        }

        // The overload writes through a Utf8JsonWriter, whose own options decide indentation: they must
        // come from the serializer options, as in SystemTextJsonSerializer.WriterOptions().
        [Test]
        public void RequestBuilder_WithJsonBody_WithOptions_HonoursWriteIndented()
        {
            var options = new Stj.JsonSerializerOptions { WriteIndented = true };

            using var request = new UHttpRequest(HttpMethod.POST, new Uri("http://example.com/"))
                .WithJsonBody(new Dto { Name = "Test", Count = 2 }, options);

            Assert.IsTrue(request.TryGetBufferedContent(out var body));
            StringAssert.Contains("\n", Encoding.UTF8.GetString(body.ToArray()));
        }
#endif

        private static ReadOnlySequence<byte> Segments(byte[] bytes, int segmentSize)
        {
            Segment first = null, last = null;
            for (var offset = 0; offset < bytes.Length; offset += segmentSize)
            {
                var chunk = new byte[Math.Min(segmentSize, bytes.Length - offset)];
                Array.Copy(bytes, offset, chunk, 0, chunk.Length);
                last = first == null ? first = new Segment(chunk, 0) : last.Append(chunk);
            }
            return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
        }

        private sealed class Segment : ReadOnlySequenceSegment<byte>
        {
            public Segment(byte[] chunk, long runningIndex)
            {
                Memory = chunk;
                RunningIndex = runningIndex;
            }

            public Segment Append(byte[] chunk)
            {
                var next = new Segment(chunk, RunningIndex + Memory.Length);
                Next = next;
                return next;
            }
        }

        private sealed class GrowingBufferWriter : IBufferWriter<byte>
        {
            private byte[] _buffer = new byte[4];
            private int _written;

            public byte[] WrittenArray()
            {
                var copy = new byte[_written];
                Array.Copy(_buffer, copy, _written);
                return copy;
            }

            public void Advance(int count) => _written += count;

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                Ensure(sizeHint);
                return _buffer.AsMemory(_written);
            }

            public Span<byte> GetSpan(int sizeHint = 0)
            {
                Ensure(sizeHint);
                return _buffer.AsSpan(_written);
            }

            private void Ensure(int sizeHint)
            {
                var need = _written + Math.Max(sizeHint, 1);
                if (need > _buffer.Length)
                    Array.Resize(ref _buffer, Math.Max(need, _buffer.Length * 2));
            }
        }
    }
}
