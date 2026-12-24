using System;
using System.Collections;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Tests.Decoders;
using TurboHTTP.Unity;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// #998: flattenings of a segmented image body, counted through the public API and through a real decode
    /// that starts after its response was released. The engine-free part is in <see cref="TextureBodyCopyTests"/>.
    /// </summary>
    public class TextureBodyCopyDecodeTests
    {
        private const float WaitBoundSeconds = 30f;

        [Test]
        public void AsTexture2D_OverPixelLimit_NeverFlattensTheBody()
        {
            var body = new CountedBody(CreatePngBytes(), 32);
            using var response = CreateResponse(body, null);

            Assert.Throws<TextureDecodeLimitException>(
                () => response.AsTexture2D(new TextureOptions { MaxPixels = 1 }));

            Assert.AreEqual(0, body.Flattenings);
        }

        [UnityTest]
        public IEnumerator ReleasedResponse_DecodesFromItsOneCopy()
        {
            _ = MainThreadDispatcher.Instance;
            yield return null;

            var body = new CountedBody(CreatePngBytes(), 32);
            var owner = new DisposeProbe();
            var decode = Texture2DHandler.DecodeAndReleaseAsync(
                CreateResponse(body, owner),
                new TextureOptions { Readable = true, MipMaps = false },
                null,
                CancellationToken.None);
            Assert.AreEqual(1, owner.Disposals, "the response is released before the decode is queued");

            var deadline = Time.realtimeSinceStartup + WaitBoundSeconds;
            while (!decode.IsCompleted && Time.realtimeSinceStartup < deadline)
                yield return null;

            Assert.AreEqual(TaskStatus.RanToCompletion, decode.Status, "decode: " + decode.Exception);
            var texture = decode.Result;
            try
            {
                Assert.AreEqual(4, texture.width);
                Assert.AreEqual(2, texture.height);
                Assert.AreEqual(new Color32(255, 0, 0, 255), texture.GetPixels32()[0]);
                Assert.AreEqual(1, body.Flattenings);
            }
            finally
            {
                UnityEngine.Object.Destroy(texture);
            }
        }

        private static UHttpResponse CreateResponse(CountedBody body, IDisposable owner)
        {
            var headers = new HttpHeaders();
            headers.Set("Content-Type", "image/png");
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/image.png"));
            return new UHttpResponse(HttpStatusCode.OK, headers, body.Sequence, owner, TimeSpan.Zero, request);
        }

        private static byte[] CreatePngBytes()
        {
            var texture = new Texture2D(4, 2, TextureFormat.RGBA32, false);
            try
            {
                var pixels = new Color32[8];
                for (var i = 0; i < pixels.Length; i++)
                    pixels[i] = new Color32(255, 0, 0, 255);
                texture.SetPixels32(pixels);
                texture.Apply();
                return texture.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }
    }
}
