#if NETCOREAPP
using System;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.Tests.JSON
{
    /// <summary>
    /// Allocation gates for #1043 and #1044: a JSON body is encoded into the pooled request buffer and a
    /// single-segment body is decoded in place, neither through a <c>byte[]</c> of the body's size.
    /// </summary>
    [TestFixture]
    public sealed class JsonEncodingAllocationTests
    {
        private const int BodyBytes = 12 * 1024;

        // What a call may allocate besides the JSON text itself: far below the 12 KB array it used to add.
        private const long MaxOverheadBytes = 1024;

        private static readonly string Value = new string('a', BodyBytes - 2);
        private static readonly string Json = "\"" + Value + "\"";

        [Test]
        public void WithJsonBody_String_AllocatesNoBodySizedArray()
        {
            using var request = NewRequest();

            var perCall = ThreadAllocations.PerRun(() => request.WithJsonBody(Json));

            TestContext.WriteLine($"WithJsonBody(string), {BodyBytes} byte body: {perCall} B per call");
            Assert.Less(perCall, MaxOverheadBytes);
        }

        [Test]
        public void WithJsonBody_LiteJson_AllocatesOnlyTheJsonStringForTheBody()
        {
            AssertSerializerAddsNoArray(LiteJsonSerializer.Instance);
        }

        [Test]
        public void WithJsonBody_JsonUtilitySerializer_AllocatesOnlyTheJsonStringForTheBody()
        {
            // A string value takes the serializer's managed path, which never enters the engine.
            AssertSerializerAddsNoArray(JsonUtilitySerializer.Instance);
        }

        [Test]
        public void AsJson_SingleSegment_AllocatesNoCopyOfTheBody()
        {
            var body = Encoding.UTF8.GetBytes(Json);
            using var request = NewRequest();
            using var response = new UHttpResponse(
                System.Net.HttpStatusCode.OK, new HttpHeaders(), (ReadOnlyMemory<byte>)body, TimeSpan.Zero, request);
            Assert.IsTrue(response.Body.IsSingleSegment);

            var textAndParse = ThreadAllocations.PerRun(
                () => LiteJsonSerializer.Instance.Deserialize<string>(Encoding.UTF8.GetString(body)));
            var perCall = ThreadAllocations.PerRun(() => response.AsJson<string>(LiteJsonSerializer.Instance));

            TestContext.WriteLine(
                $"AsJson, {BodyBytes} byte single-segment body: {perCall} B per call; decoded text and parse alone: {textAndParse} B");
            Assert.Less(perCall - textAndParse, MaxOverheadBytes);
        }

        private static void AssertSerializerAddsNoArray(IJsonSerializer serializer)
        {
            using var request = NewRequest();

            var textOnly = ThreadAllocations.PerRun(() => serializer.Serialize(Value));
            var perCall = ThreadAllocations.PerRun(() => request.WithJsonBody(Value, serializer));

            TestContext.WriteLine(
                $"WithJsonBody<T> with {serializer.GetType().Name}, {BodyBytes} byte body: {perCall} B per call; JSON text alone: {textOnly} B");
            Assert.Less(perCall - textOnly, MaxOverheadBytes);
        }

        private static UHttpRequest NewRequest() => new UHttpRequest(HttpMethod.POST, new Uri("https://a.test/json"));
    }
}
#endif
