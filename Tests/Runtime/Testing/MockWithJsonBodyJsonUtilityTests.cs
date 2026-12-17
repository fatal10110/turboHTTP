using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// <see cref="MockHttpServer.MockRouteBuilder.WithJsonBody{T}"/> with <see cref="JsonUtilitySerializer"/>
    /// as <see cref="JsonSerializer.Default"/> (the TurboHTTP.Complete setup): a target type the serializer
    /// rejects propagates instead of becoming a silent 404, while bad data is still "no match" (#1072).
    /// </summary>
    public class MockWithJsonBodyJsonUtilityTests
    {
        private IJsonSerializer _previous;

        [SetUp]
        public void SetUp()
        {
            _previous = JsonSerializer.Default;
            JsonSerializer.SetDefault(JsonUtilitySerializer.Instance);
            JsonModuleRegistration.EnsureRegistered();
        }

        [TearDown]
        public void TearDown()
        {
            JsonSerializer.Default = _previous;
            JsonModuleRegistration.EnsureRegistered();
        }

        [Test]
        public void AutoPropertyTarget_Propagates()
        {
            var server = RouteFor<AutoPropertyDto>();

            var ex = AssertAsync.ThrowsAsync<JsonSerializationException>(
                () => DispatchStatusAsync(server, "{\"Id\":1}"));

            Assert.That(ex.InnerException, Is.InstanceOf<NotSupportedException>());
            StringAssert.Contains(nameof(AutoPropertyDto), ex.Message);
        }

        [Test]
        public void CollectionTarget_Propagates()
        {
            var server = RouteFor<List<FieldDto>>();

            var ex = AssertAsync.ThrowsAsync<JsonSerializationException>(
                () => DispatchStatusAsync(server, "[{\"id\":1}]"));

            Assert.That(ex.InnerException, Is.InstanceOf<NotSupportedException>());
        }

        [Test]
        public void MalformedJson_BuiltInShape_IsNoMatch()
        {
            var server = RouteFor<Dictionary<string, object>>();

            AssertAsync.Run(async () =>
            {
                Assert.AreEqual(HttpStatusCode.OK, await DispatchStatusAsync(server, "{\"id\":1}"));
                Assert.AreEqual(HttpStatusCode.NotFound, await DispatchStatusAsync(server, "{not json"));
            });
        }

        [Test]
        public void MalformedJson_SerializableDto_IsNoMatch()
        {
            // Goes through JsonUtility.FromJson (Unity engine code): runs in the Unity Test Runner.
            var server = RouteFor<FieldDto>();

            AssertAsync.Run(async () =>
            {
                Assert.AreEqual(HttpStatusCode.OK, await DispatchStatusAsync(server, "{\"id\":1}"));
                Assert.AreEqual(HttpStatusCode.NotFound, await DispatchStatusAsync(server, "{not json"));
            });
        }

        private static MockHttpServer RouteFor<T>()
        {
            var server = new MockHttpServer();
            server.When(HttpMethod.POST, "/items")
                .WithJsonBody<T>(_ => true)
                .Respond(r => r.Status(HttpStatusCode.OK));
            return server;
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

        [Serializable]
        public class AutoPropertyDto
        {
            public int Id { get; set; }
        }

        [Serializable]
        public class FieldDto
        {
            public int id;
        }
    }
}
