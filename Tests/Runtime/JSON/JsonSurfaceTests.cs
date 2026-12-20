using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Contract of the JSON module's public surface (#1042): TryAsJson's exception contract,
    /// HasCustomSerializer ignoring the startup default, and the reachable pretty-print writer option.
    /// </summary>
    [TestFixture]
    public class JsonSurfaceTests
    {
        private IJsonSerializer _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = JsonSerializer.Default;
            JsonSerializer.ResetToDefault();
        }

        [TearDown]
        public void TearDown()
        {
            JsonSerializer.Default = _previous;
        }

        [Test]
        public void TryAsJson_NullResponse_ThrowsArgumentNull()
        {
            UHttpResponse response = null;

            var ex = Assert.Throws<ArgumentNullException>(() => response.TryAsJson<string>(out _));
            Assert.That(ex.ParamName, Is.EqualTo("response"));
        }

        [Test]
        public void TryAsJson_SerializerThrowsArgumentNull_Propagates()
        {
            JsonSerializer.SetDefault(new ThrowingSerializer(() => new ArgumentNullException("input")));
            using (var response = MakeResponse("{\"a\":1}"))
            {
                Assert.Throws<ArgumentNullException>(
                    () => response.TryAsJson<Dictionary<string, object>>(out _));
            }
        }

        [Test]
        public void TryAsJson_SerializerThrowsJsonSerializationException_ReturnsFalse()
        {
            JsonSerializer.SetDefault(new ThrowingSerializer(() => new JsonSerializationException("bad")));
            using (var response = MakeResponse("{\"a\":1}"))
            {
                Assert.That(response.TryAsJson<Dictionary<string, object>>(out var result), Is.False);
                Assert.That(result, Is.Null);
            }
        }

        [Test]
        public void HasCustomSerializer_AfterStartupRegistration_ReturnsFalse()
        {
            TurboHttpBootstrap.RegisterJsonBridge();

            Assert.That(JsonSerializer.Default, Is.SameAs(JsonUtilitySerializer.Instance));
            Assert.That(JsonSerializer.HasCustomSerializer(), Is.False,
                "the bootstrap-installed JsonUtilitySerializer is not a user-supplied serializer");
        }

        [Test]
        public void HasCustomSerializer_UserSerializerOverStartupDefault_ReturnsTrue_AndStartupKeepsIt()
        {
            TurboHttpBootstrap.RegisterJsonBridge();
            var custom = new ThrowingSerializer(() => new JsonSerializationException("unused"));
            JsonSerializer.SetDefault(custom);

            Assert.That(JsonSerializer.HasCustomSerializer(), Is.True);

            TurboHttpBootstrap.RegisterJsonBridge();
            Assert.That(JsonSerializer.Default, Is.SameAs(custom), "startup registration keeps a user serializer");
        }

        [Test]
        public void JsonWriter_PrettyPrint_IndentsObjectsAndArrays()
        {
            var value = new Dictionary<string, object>
            {
                { "a", 1 },
                { "b", new List<object> { true } },
            };

            Assert.That(new JsonWriter(prettyPrint: true).Write(value),
                Is.EqualTo("{\n  \"a\": 1,\n  \"b\": [\n    true\n  ]\n}"));
            Assert.That(new JsonWriter().Write(value), Is.EqualTo("{\"a\":1,\"b\":[true]}"));
        }

        private static UHttpResponse MakeResponse(string json)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://test.com"));
            return new UHttpResponse(
                HttpStatusCode.OK, new HttpHeaders(), Encoding.UTF8.GetBytes(json), TimeSpan.Zero, request);
        }

        private sealed class ThrowingSerializer : IJsonSerializer
        {
            private readonly Func<Exception> _error;

            public ThrowingSerializer(Func<Exception> error)
            {
                _error = error;
            }

            public string Serialize<T>(T value) => throw _error();
            public string Serialize(object value, Type type) => throw _error();
            public T Deserialize<T>(string json) => throw _error();
            public object Deserialize(string json, Type type) => throw _error();
            public void Serialize<T>(T value, IBufferWriter<byte> output) => throw _error();
            public T Deserialize<T>(ReadOnlySequence<byte> input) => throw _error();
        }
    }
}
