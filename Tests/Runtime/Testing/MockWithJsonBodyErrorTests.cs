using System;
using System.Net;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// <c>MockRouteBuilder.WithJsonBody/// <see cref="MockHttpServer.MockRouteBuilder.WithJsonBody{T}"/> treatslt;T/// <see cref="MockHttpServer.MockRouteBuilder.WithJsonBody{T}"/> treatsgt;</c> treats only a data-level JSON
    /// failure as "no match"; a missing JSON bridge, an unsupported target type and predicate exceptions
    /// propagate out of <see cref="MockHttpServer.DispatchAsync"/> (#1072).
    /// </summary>
    public class MockWithJsonBodyErrorTests
    {
        private IJsonSerializer _previous;

        [SetUp]
        public void SetUp()
        {
            // The built-in serializer, whatever the startup bootstrap installed, so "unsupported type" is defined.
            _previous = JsonSerializer.Default;
            JsonSerializer.SetDefault(LiteJsonSerializer.Instance);
            JsonModuleRegistration.EnsureRegistered();
        }

        [TearDown]
        public void TearDown()
        {
            JsonSerializer.Default = _previous;
            // Other mock, OAuth and coroutine tests depend on the default registration.
            JsonModuleRegistration.EnsureRegistered();
        }

        [Test]
        public void MatchingJson_Matches_MalformedJson_IsNoMatch()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.POST, "/items")
                .WithJsonBody<Dictionary<string, object>>(body => body.ContainsKey("id"))
                .Respond(r => r.Status(HttpStatusCode.OK));

            AssertAsync.Run(async () =>
            {
                Assert.AreEqual(HttpStatusCode.OK, await DispatchStatusAsync(server, "{\"id\":1}"));
                Assert.AreEqual(HttpStatusCode.NotFound, await DispatchStatusAsync(server, "{\"name\":1}"));
                Assert.AreEqual(HttpStatusCode.NotFound, await DispatchStatusAsync(server, "{not json"));
            });
        }

        [Test]
        public void ValueThatDoesNotFitTarget_IsNoMatch()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.POST, "/items")
                .WithJsonBody<int>(value => value == 5)
                .Respond(r => r.Status(HttpStatusCode.OK));

            AssertAsync.Run(async () =>
            {
                Assert.AreEqual(HttpStatusCode.OK, await DispatchStatusAsync(server, "5"));
                Assert.AreEqual(HttpStatusCode.NotFound, await DispatchStatusAsync(server, "\"five\""));
                Assert.AreEqual(HttpStatusCode.NotFound, await DispatchStatusAsync(server, "null"));
                Assert.AreEqual(HttpStatusCode.NotFound, await DispatchStatusAsync(server, "5.5"));
            });
        }

        [Test]
        public void PredicateException_Propagates()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.POST, "/items")
                .WithJsonBody<Dictionary<string, object>>(_ => throw new InvalidOperationException("predicate failed"))
                .Respond(r => r.Status(HttpStatusCode.OK));

            var ex = AssertAsync.ThrowsAsync<InvalidOperationException>(() => DispatchStatusAsync(server, "{}"));

            Assert.AreEqual("predicate failed", ex.Message);
        }

        [Test]
        public void PredicateThrowingSerializationException_Propagates()
        {
            // Only the deserialization of the body is a data-level failure, not the predicate's own errors.
            var server = new MockHttpServer();
            server.When(HttpMethod.POST, "/items")
                .WithJsonBody<Dictionary<string, object>>(_ => throw new JsonSerializationException("from predicate"))
                .Respond(r => r.Status(HttpStatusCode.OK));

            var ex = AssertAsync.ThrowsAsync<JsonSerializationException>(() => DispatchStatusAsync(server, "{}"));

            Assert.AreEqual("from predicate", ex.Message);
        }

        [Test]
        public void UnsupportedTargetType_Propagates()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.POST, "/items")
                .WithJsonBody<Payload>(_ => true)
                .Respond(r => r.Status(HttpStatusCode.OK));

            var ex = AssertAsync.ThrowsAsync<NotSupportedException>(() => DispatchStatusAsync(server, "{\"id\":1}"));

            StringAssert.Contains(nameof(Payload), ex.Message);
        }

        [Test]
        public void MissingJsonBridge_Propagates()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.POST, "/items")
                .WithJsonBody<Dictionary<string, object>>(_ => true)
                .Respond(r => r.Status(HttpStatusCode.OK));

            ProjectJsonBridge.Reset();

            var ex = AssertAsync.ThrowsAsync<InvalidOperationException>(() => DispatchStatusAsync(server, "{}"));

            StringAssert.Contains("MockHttpServer.WithJsonBody", ex.Message);
        }

        [Test]
        public void BridgeWithoutErrorClassifier_FailuresPropagate()
        {
            // A bridge that cannot classify its errors gets no "no match" fallback: nothing is swallowed.
            var server = new MockHttpServer();
            server.When(HttpMethod.POST, "/items")
                .WithJsonBody<Dictionary<string, object>>(_ => true)
                .Respond(r => r.Status(HttpStatusCode.OK));

            ProjectJsonBridge.Register(new ThrowingBridge());

            Assert.That(
                AssertAsync.ThrowsAsync<FormatException>(() => DispatchStatusAsync(server, "{}")).Message,
                Is.EqualTo("bridge failed"));
        }

        private static async Task<HttpStatusCode> DispatchStatusAsync(MockHttpServer server, string json)
        {
            var request = new UHttpRequest(
                HttpMethod.POST,
                new Uri("https://example.test/items"),
                body: Encoding.UTF8.GetBytes(json));
            using var response = await server.DispatchAsync(request, new RequestContext(request));
            return response.StatusCode;
        }

        private sealed class Payload
        {
            public int Id;
        }

        private sealed class ThrowingBridge : IJsonBridge
        {
            public string Serialize(object value, Type type) => throw new FormatException("bridge failed");

            public object Deserialize(string json, Type type) => throw new FormatException("bridge failed");
        }
    }
}
