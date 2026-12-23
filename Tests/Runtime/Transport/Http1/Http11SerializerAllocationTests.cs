#if NETCOREAPP
using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// What writing a request head allocates (#630, #662). The harness runs a DEBUG build of the transport, so
    /// a string built for an assertion message is counted here too.
    /// </summary>
    [TestFixture]
    public sealed class Http11SerializerAllocationTests
    {
        private static readonly StreamingOptions Options = new StreamingOptions();

        [Test]
        public void Serialize_TenHeaderRequest_AllocatesNothingBeyondPooledBuffers()
        {
            using var bare = Get(headerCount: 0);
            using var full = Get(headerCount: 10);

            long bareBytes = ThreadAllocations.PerRun(() => Serialize(bare));
            long fullBytes = ThreadAllocations.PerRun(() => Serialize(full));
            long stateMachine = StateMachineObjectBytes();

            TestContext.WriteLine("[#630][Allocation] serialize_0 bytes=" + bareBytes + " serialize_10 bytes=" + fullBytes +
                " of which state machine=" + stateMachine);
            Assert.AreEqual(0, fullBytes - bareBytes, "bytes ten header fields add");
            Assert.AreEqual(stateMachine, fullBytes, "bytes of the whole call, beyond pooled buffers");
        }

        [Test]
        public void GetLatin1Bytes_DebugBuild_BuildsNoAssertionMessage()
        {
            var destination = new byte[64];
            long bytes = ThreadAllocations.PerRun(() => EncodingHelper.GetLatin1Bytes("application/json", destination));

            TestContext.WriteLine("[#662][Allocation] get_latin1_bytes bytes=" + bytes);
            Assert.AreEqual(0, bytes);
        }

        /// <summary>
        /// The compiler makes the state machine of an async method a class without optimization (this harness)
        /// and a struct with it. The object is the compiler's, not the serializer's: 0 in an optimized build.
        /// </summary>
        private static long StateMachineObjectBytes()
        {
            var type = typeof(Http11RequestSerializer)
                .GetMethod(nameof(Http11RequestSerializer.SerializeAsync))
                .GetCustomAttribute<AsyncStateMachineAttribute>()
                .StateMachineType;
            return type.IsValueType ? 0 : ThreadAllocations.PerRun(() => RuntimeHelpers.GetUninitializedObject(type));
        }

        private static void Serialize(UHttpRequest request)
        {
            var write = Http11RequestSerializer.SerializeAsync(
                request, Stream.Null, CancellationToken.None, null, Options);
            // Not an Assert: a constraint allocates.
            if (!write.IsCompletedSuccessfully)
                throw new InvalidOperationException("Stream.Null completes every write synchronously.");
        }

        private static UHttpRequest Get(int headerCount)
        {
            var request = new UHttpRequest(HttpMethod.GET, new Uri("http://example.test/path?q=1"));
            for (int i = 0; i < headerCount; i++)
                request.WithHeader("X-Header-" + i, "value");
            return request;
        }
    }
}
#endif
