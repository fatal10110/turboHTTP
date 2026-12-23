using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Cache;
using TurboHTTP.Core;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Cache
{
    /// <summary>
    /// The storage decision of a full response, end to end through <see cref="CacheStoringHandler"/> (#492). The
    /// decision moved from the background store to the response start; the expected column was recorded from the
    /// previous code, which this table also passes on, so a difference is a changed RFC 9111 decision.
    /// </summary>
    [TestFixture]
    public sealed class CacheStorabilityDecisionTests
    {
        private const string Fresh = "Cache-Control: max-age=60";
        private const string LastModified = "Last-Modified: Mon, 30 Nov 2026 00:00:00 GMT";
        private static readonly DateTime NowUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        // Response fields are "Name: value" separated by '|'. Policy names the flags changed from the defaults.
        private static IEnumerable<TestCaseData> Decisions()
        {
            // RFC 9111 section 3: explicit freshness, or a validator that makes reuse possible.
            yield return Case("Fresh", Fresh, stored: true);
            yield return Case("NoFields", "", stored: false);
            yield return Case("MaxAgeZero", "Cache-Control: max-age=0", stored: true);
            yield return Case("MaxAgeInvalid", "Cache-Control: max-age=abc", stored: true);
            yield return Case("SharedMaxAgeOnly", "Cache-Control: s-maxage=60", stored: false);
            yield return Case("ExpiresFuture", "Expires: Wed, 02 Dec 2026 00:00:00 GMT", stored: true);
            yield return Case("ExpiresPast", "Expires: Mon, 30 Nov 2026 00:00:00 GMT", stored: true);
            yield return Case("ExpiresInvalid", "Expires: 0", stored: true);
            yield return Case("ExpiresBlank", "Expires:  ", stored: false);
            yield return Case("ETagOnly", "ETag: \"v1\"", stored: false);
            yield return Case("AgeAboveMaxAge", Fresh + "|Age: 100", stored: true);
            yield return Case("NoCache", "Cache-Control: no-cache", stored: false);
            yield return Case("NoCacheWithETag", "Cache-Control: no-cache|ETag: \"v1\"", stored: true);
            yield return Case("PragmaNoCacheWithETag", "Pragma: no-cache|ETag: \"v1\"", stored: true);
            yield return Case("MustRevalidateWithETag", "Cache-Control: must-revalidate|ETag: \"v1\"", stored: true);
            yield return Case("MustRevalidate", "Cache-Control: must-revalidate", stored: false);
            yield return Case("NoFreshnessAllowed_ETag", "ETag: \"v1\"", stored: true, policy: "StoreWithoutFreshness");
            yield return Case("NoFreshnessAllowed_NoValidator", "", stored: false, policy: "StoreWithoutFreshness");
            yield return Case("NoFreshnessAllowed_InvalidLastModified", "Last-Modified: yesterday", stored: false, policy: "StoreWithoutFreshness");

            // Section 4.2.2: heuristic freshness needs a status defined as cacheable and a Last-Modified.
            yield return Case("Heuristic", LastModified, stored: true, policy: "Heuristic");
            yield return Case("Heuristic_WithDate", LastModified + "|Date: Tue, 01 Dec 2026 00:00:00 GMT", stored: true, policy: "Heuristic");
            yield return Case("Heuristic_InvalidDate", LastModified + "|Date: today", stored: true, policy: "Heuristic");
            yield return Case("Heuristic_LastModifiedAfterDate", LastModified + "|Date: Sun, 29 Nov 2026 00:00:00 GMT", stored: true, policy: "Heuristic");
            yield return Case("Heuristic_NoLastModified", "ETag: \"v1\"", stored: false, policy: "Heuristic");
            yield return Case("Heuristic_StatusNotHeuristic", LastModified, stored: false, status: 201, policy: "Heuristic");
            yield return Case("HeuristicOff_LastModified", LastModified, stored: false);

            // Sections 5.2.1.5, 5.2.2.5, 5.2.2.7 and 3.5.
            yield return Case("NoStore", "Cache-Control: no-store, max-age=60", stored: false);
            yield return Case("NoStoreInSecondLine", Fresh + "|Cache-Control: no-store", stored: false);
            yield return Case("RequestNoStore", Fresh, stored: false, request: "Cache-Control: no-store");
            yield return Case("Private", "Cache-Control: private, max-age=60", stored: true);
            yield return Case("PrivateDisallowed", "Cache-Control: private, max-age=60", stored: false, policy: "NoPrivate");
            yield return Case("SetCookie", Fresh + "|Set-Cookie: a=b", stored: false);
            yield return Case("SetCookieAllowed", Fresh + "|Set-Cookie: a=b", stored: true, policy: "SetCookie");
            yield return Case("Authorization", Fresh, stored: false, request: "Authorization: Bearer t");
            yield return Case("AuthorizationPublic", "Cache-Control: public, max-age=60", stored: true, request: "Authorization: Bearer t");
            yield return Case("AuthorizationAllowed", Fresh, stored: true, request: "Authorization: Bearer t", policy: "Authorized");
            yield return Case("AuthorizationAddedInside", Fresh, stored: false, added: "Authorization: Bearer t");

            // Section 4.1.
            yield return Case("VaryWildcard", Fresh + "|Vary: *", stored: false);
            yield return Case("VaryCookie", Fresh + "|Vary: Cookie", stored: false);
            yield return Case("VaryCookieAllowed", Fresh + "|Vary: Cookie", stored: true, policy: "VaryCookie");
            yield return Case("VaryAuthorization", Fresh + "|Vary: Authorization", stored: false);
            yield return Case("VaryAuthorizationAllowed", Fresh + "|Vary: Authorization", stored: true, policy: "VaryAuthorization");
            yield return Case("VaryAccept", Fresh + "|Vary: Accept", stored: true, request: "Accept: text/plain");
            yield return Case("VaryNominatedAddedInside", Fresh + "|Vary: X-User", stored: false, added: "X-User: alice");
            yield return Case("VaryAcceptEncodingAddedInside_Identity", Fresh + "|Vary: Accept-Encoding", stored: true, added: "Accept-Encoding: gzip");
            yield return Case("VaryAcceptEncodingAddedInside_Encoded", Fresh + "|Vary: Accept-Encoding|Content-Encoding: gzip", stored: false, added: "Accept-Encoding: gzip");

            // RFC 9110 section 7.6.1: a field the Connection header names is judged as received for the storage
            // rules, but it is not part of the stored response, so it gives no freshness and no validator (#481).
            yield return Case("ConnectionNamesCacheControl", "Cache-Control: no-store, max-age=60|Connection: Cache-Control", stored: false);
            yield return Case("ConnectionNamesFreshCacheControl", Fresh + "|Connection: Cache-Control", stored: true);
            yield return Case("ConnectionNamesExpires", "Expires: Wed, 02 Dec 2026 00:00:00 GMT|Connection: Expires", stored: false);
            yield return Case("ConnectionNamesETag", "Cache-Control: no-cache|ETag: \"v1\"|Connection: ETag", stored: false);
            yield return Case("ConnectionNamesLastModified", LastModified + "|Connection: close, Last-Modified", stored: false, policy: "Heuristic");
            yield return Case("ConnectionNamesDate", LastModified + "|Date: Tue, 01 Dec 2026 00:00:00 GMT|Connection: Date", stored: true, policy: "Heuristic");
            yield return Case("ConnectionNamesVary", Fresh + "|Vary: *|Connection: Vary", stored: false);
            yield return Case("ConnectionNamesContentEncoding", Fresh + "|Vary: Accept-Encoding|Content-Encoding: gzip|Connection: Content-Encoding", stored: true, added: "Accept-Encoding: gzip");

            // Method and status (section 3; section 3.3 for 206).
            yield return Case("PartialContent", Fresh, stored: false, status: 206);
            yield return Case("Created", Fresh, stored: true, status: 201);
            yield return Case("NotFound", Fresh, stored: true, status: 404);
            yield return Case("ServerError", Fresh, stored: false, status: 500);
            yield return Case("Options", Fresh, stored: false, method: HttpMethod.OPTIONS);
        }

        [TestCaseSource(nameof(Decisions))]
        public void ResponseFields_GiveTheRecordedDecision(
            HttpMethod method,
            int status,
            string policy,
            string request,
            string added,
            string response,
            bool stored)
        {
            AssertAsync.Run(async () =>
            {
                foreach (var buffered in new[] { false, true })
                {
                    var storage = new MemoryCacheStorage();
                    using var cache = new CacheInterceptor(Policy(policy, storage)) { UtcNowProvider = () => NowUtc };
                    var lookup = new UHttpRequest(method, new Uri("https://example.test/decision"), Fields(request));
                    var responseHeaders = Fields(response);
                    var receivedFields = Describe(responseHeaders);
                    var consumer = new CacheStorePathConsumer();
                    var handler = new CacheStoringHandler(consumer, cache, lookup, "GET https://example.test/decision");
                    var context = new RequestContext(lookup);

                    var effectiveHeaders = Fields(request + "|" + added);
                    handler.OnRequestStart(new UHttpRequest(lookup.Method, lookup.Uri, effectiveHeaders), context);
                    await handler.OnResponseStartAsync(status, responseHeaders, Body("payload", buffered), context);
                    CacheStorePathConsumer.WaitForStores(cache);

                    var shape = buffered ? "buffered" : "streamed";
                    Assert.AreEqual(stored, await storage.GetCountAsync() > 0, "Storage decision, " + shape + " body.");
                    Assert.AreEqual("payload", consumer.Text, "Delivered body, " + shape + ".");
                    Assert.AreEqual(receivedFields, Describe(consumer.Headers), "Delivered header fields, " + shape + ".");
                }
            });
        }

        private static TestCaseData Case(
            string name,
            string response,
            bool stored,
            HttpMethod method = HttpMethod.GET,
            int status = 200,
            string policy = "",
            string request = "",
            string added = "")
        {
            return new TestCaseData(method, status, policy, request, added, response, stored)
                .SetName("StorageDecision_" + name + (stored ? "_Stored" : "_NotStored"));
        }

        private static CachePolicy Policy(string change, ICacheStorage storage)
        {
            var policy = new CachePolicy { Storage = storage };
            switch (change)
            {
                case "":
                    break;
                case "StoreWithoutFreshness":
                    policy.DoNotCacheWithoutFreshness = false;
                    break;
                case "Heuristic":
                    policy.EnableHeuristicFreshness = true;
                    break;
                case "NoPrivate":
                    policy.AllowPrivateResponses = false;
                    break;
                case "SetCookie":
                    policy.AllowSetCookieResponses = true;
                    break;
                case "Authorized":
                    policy.AllowCacheForAuthorizedRequests = true;
                    break;
                case "VaryCookie":
                    policy.AllowVaryCookie = true;
                    break;
                case "VaryAuthorization":
                    policy.AllowVaryAuthorization = true;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change), change, "Unknown policy change.");
            }

            return policy;
        }

        private static IResponseBodySource Body(string text, bool buffered)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            return new MockResponseBodySource(
                new[] { (ReadOnlyMemory<byte>)bytes },
                bytes.Length,
                HttpHeaders.Empty,
                exposeBufferedData: buffered);
        }

        private static HttpHeaders Fields(string lines)
        {
            var headers = new HttpHeaders();
            foreach (var line in lines.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = line.IndexOf(':');
                headers.Add(line.Substring(0, colon), line.Substring(colon + 1).TrimStart());
            }

            return headers;
        }

        private static string Describe(HttpHeaders headers)
        {
            var text = new StringBuilder();
            foreach (var name in headers.Names)
                text.Append(name).Append(": ").Append(string.Join("|", headers.GetValues(name))).Append('\n');

            return text.ToString();
        }
    }

    /// <summary>Records what the cache delivers and reads the body to its end.</summary>
    internal sealed class CacheStorePathConsumer : IHttpHandler
    {
        private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(10);
        private readonly byte[] _buffer;
        private byte[] _received = Array.Empty<byte>();

        internal CacheStorePathConsumer(int readBufferBytes = 4)
        {
            _buffer = new byte[readBufferBytes];
        }

        /// <summary>False reads and drops the body without recording it (allocation measurements).</summary>
        internal bool Record { get; set; } = true;

        /// <summary>Runs once the body is disposed, still inside the response callback.</summary>
        internal Action AfterDispose { get; set; }

        internal IResponseBodySource Body { get; private set; }

        internal HttpHeaders Headers { get; private set; }

        internal long BytesRead { get; private set; }

        internal string Text => Encoding.ASCII.GetString(_received);

        public void OnRequestStart(UHttpRequest request, RequestContext context)
        {
        }

        public async ValueTask OnResponseStartAsync(
            int statusCode,
            HttpHeaders headers,
            IResponseBodySource body,
            RequestContext context)
        {
            Headers = headers;
            Body = body;
            int read;
            while ((read = await body.ReadAsync(_buffer, CancellationToken.None)) != 0)
            {
                BytesRead += read;
                if (!Record)
                    continue;

                var offset = _received.Length;
                Array.Resize(ref _received, offset + read);
                Array.Copy(_buffer, 0, _received, offset, read);
            }

            await body.DisposeAsync();
            AfterDispose?.Invoke();
        }

        public void OnResponseError(UHttpException error, RequestContext context)
        {
            Assert.Fail("Unexpected error: " + error);
        }

        /// <summary>
        /// Waits for the background stores the response queued. Blocks on purpose: the stores run on the thread
        /// pool, and a yielding wait would add its own allocations to the measurements.
        /// </summary>
        internal static void WaitForStores(CacheInterceptor cache)
        {
            Assert.IsTrue(
                SpinWait.SpinUntil(() => cache.PendingMutationCount == 0, WaitBound),
                "A queued store did not finish.");
        }
    }
}
