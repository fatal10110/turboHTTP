using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using NUnit.Framework;
using TurboHTTP.Core;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// <see cref="UHttpRequest.CreateDerived()"/> and <see cref="UHttpRequest.Clone"/> copy the headers and the
    /// metadata once (#569). Before, the private constructor copied the metadata copy again.
    /// </summary>
    [TestFixture]
    public class UHttpRequestCopyAllocationTests
    {
        private const int HeaderCount = 10;
        // Large enough that half a dictionary outweighs the request object and its empty body.
        private const int MetadataCount = 32;
        // Large enough that the rest of the frame does not matter where the meter counts whole frames.
        private const int Copies = 4000;

        [UnityTest]
        public IEnumerator Copy_OfATenHeaderRequest_AllocatesOneHeadersCopyAndOneMetadataDictionary()
        {
            using var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/copy"));
            var metadata = new Dictionary<string, object>();
            for (int i = 0; i < HeaderCount; i++)
                request.WithHeader("X-Header-" + i.ToString(CultureInfo.InvariantCulture), "value");
            for (int i = 0; i < MetadataCount; i++)
                metadata["key-" + i.ToString(CultureInfo.InvariantCulture)] = "value";
            request.WithMetadata(metadata);

            var meter = new AllocationMeter();
            try
            {
                yield return meter.Calibrate();

                // First pass: warm-up (JIT, static initializers). Second pass: measured.
                long headersCopy = 0, metadataCopy = 0, derived = 0, clone = 0;
                for (int pass = 0; pass < 2; pass++)
                {
                    yield return null;
                    meter.Begin();
                    for (int i = 0; i < Copies; i++)
                        GC.KeepAlive(HttpHeaders.CreateRequestFields(request.Headers));
                    meter.End();
                    yield return null;
                    headersCopy = meter.Allocated;

                    yield return null;
                    meter.Begin();
                    for (int i = 0; i < Copies; i++)
                        GC.KeepAlive(new Dictionary<string, object>(metadata));
                    meter.End();
                    yield return null;
                    metadataCopy = meter.Allocated;

                    yield return null;
                    meter.Begin();
                    for (int i = 0; i < Copies; i++)
                        GC.KeepAlive(request.CreateDerived());
                    meter.End();
                    yield return null;
                    derived = meter.Allocated;

                    yield return null;
                    meter.Begin();
                    for (int i = 0; i < Copies; i++)
                        GC.KeepAlive(request.Clone());
                    meter.End();
                    yield return null;
                    clone = meter.Allocated;
                }

                TestContext.WriteLine(
                    $"Bytes per copy ({meter.Name}): headers {headersCopy / Copies}, metadata {metadataCopy / Copies}, " +
                    $"CreateDerived {derived / Copies}, Clone {clone / Copies}.");

                // One copy of each plus the request object; a second metadata dictionary does not fit.
                var limit = headersCopy + metadataCopy + (metadataCopy / 2);
                Assert.Greater(metadataCopy, 0);
                Assert.Less(derived, limit, "CreateDerived");
                Assert.Less(clone, limit, "Clone");
            }
            finally
            {
                meter.Dispose();
            }
        }
    }
}
