#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.Testing
{
    /// <summary>
    /// In-process mock server for deterministic runtime tests.
    /// </summary>
    public sealed class MockHttpServer
    {
        private const int RegexCacheHardLimit = 512;
        private static readonly ConcurrentDictionary<string, Regex> s_regexCache =
            new ConcurrentDictionary<string, Regex>(StringComparer.Ordinal);
        private readonly object _lock = new object();
        private readonly List<MockRoute> _routes = new List<MockRoute>();
        private readonly Queue<MockHistoryEntry> _history = new Queue<MockHistoryEntry>();
        private readonly int _historyCapacity;
        private long _nextRouteOrder;
        private int _maxRequestBodyBytes = MockTransport.DefaultMaxCapturedBodyBytes;

        public MockHttpServer(int historyCapacity = 256)
        {
            if (historyCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(historyCapacity), "History capacity must be > 0.");

            _historyCapacity = historyCapacity;
        }

        /// <summary>
        /// Most bytes of a stream, factory or file request body the server reads before matching (#1241).
        /// Body predicates, handlers (<see cref="MockRequestContext.Body"/>) and the history see at most this
        /// many bytes; <see cref="MockRequestContext.IsBodyTruncated"/> reports a longer body. A one-shot
        /// (non-seekable) stream body is consumed by this read, as a real server would consume it. Buffered
        /// bodies are seen whole. Default <see cref="MockTransport.DefaultMaxCapturedBodyBytes"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
        public int MaxRequestBodyBytes
        {
            get => Volatile.Read(ref _maxRequestBodyBytes);
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException(nameof(value), "Max request body bytes must be >= 0.");
                Volatile.Write(ref _maxRequestBodyBytes, value);
            }
        }

        /// <summary>
        /// Starts a mock route for the given HTTP method and path pattern. The route is published (seen by
        /// requests) only when the builder's <c>Respond</c> or <c>RespondSequence</c> is called, with the
        /// conditions configured so far; a later builder call republishes it atomically (#1070).
        /// A builder is not thread-safe: configure it from one thread.
        /// </summary>
        public MockRouteBuilder When(HttpMethod method, string pathPattern)
        {
            if (string.IsNullOrWhiteSpace(pathPattern))
                throw new ArgumentException("Path pattern is required.", nameof(pathPattern));

            return new MockRouteBuilder(this, method, pathPattern, "route-" + Guid.NewGuid().ToString("N"));
        }

        /// <summary>
        /// Publishes <paramref name="next"/>: adds it, or replaces <paramref name="previous"/> (the instance the
        /// same builder published before) in place, keeping its registration order and, unless
        /// <paramref name="resetInvocations"/>, its remaining invocations. A route removed or cleared since is
        /// not brought back. Returns the published instance.
        /// </summary>
        private MockRoute PublishRoute(MockRoute previous, MockRoute next, bool resetInvocations)
        {
            lock (_lock)
            {
                if (previous == null)
                {
                    next.RegistrationOrder = _nextRouteOrder++;
                    next.IsPublished = true;
                    _routes.Add(next);
                    return next;
                }

                if (!previous.IsPublished)
                    return previous;

                var index = _routes.IndexOf(previous);
                next.RegistrationOrder = previous.RegistrationOrder;
                if (!resetInvocations)
                    next.RemainingInvocations = previous.RemainingInvocations;

                previous.IsPublished = false;
                next.IsPublished = true;
                _routes[index] = next;
                return next;
            }
        }

        /// <summary>
        /// Removes a registered mock route by its ID.
        /// </summary>
        public bool RemoveRoute(string routeId)
        {
            if (string.IsNullOrWhiteSpace(routeId))
                return false;

            lock (_lock)
            {
                for (int i = 0; i < _routes.Count; i++)
                {
                    if (string.Equals(_routes[i].RouteId, routeId, StringComparison.OrdinalIgnoreCase))
                    {
                        _routes[i].IsPublished = false;
                        _routes.RemoveAt(i);
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Clears all registered mock routes.
        /// </summary>
        public void ClearRoutes()
        {
            lock (_lock)
            {
                for (int i = 0; i < _routes.Count; i++)
                    _routes[i].IsPublished = false;
                _routes.Clear();
            }
        }

        /// <summary>
        /// Gets the history of captured requests.
        /// </summary>
        public IReadOnlyList<MockHistoryEntry> GetHistory()
        {
            lock (_lock)
            {
                return _history.ToArray();
            }
        }

        /// <summary>
        /// Clears the request history.
        /// </summary>
        public void ClearHistory()
        {
            lock (_lock)
            {
                _history.Clear();
            }
        }

        /// <summary>
        /// Creates a new IHttpTransport bound to this mock server.
        /// </summary>
        public IHttpTransport CreateTransport()
        {
            return new MockTransport(DispatchAsync);
        }

        public async ValueTask<UHttpResponse> DispatchAsync(
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken = default)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (context == null) throw new ArgumentNullException(nameof(context));

            cancellationToken.ThrowIfCancellationRequested();

            var started = Stopwatch.StartNew();

            // #1241: a stream, factory or file body is read (bounded) before matching, so body predicates,
            // handlers and the history see its bytes. MockTransport shares a complete capture through the
            // context, so a body is not read twice.
            // ConfigureAwait(false) throughout: a caller that blocks a single-threaded context (the Unity
            // main thread) on the request must not deadlock on a delayed or truly async response (#1071).
            var body = await ReadRequestBodyAsync(request, context, cancellationToken).ConfigureAwait(false);
            var mockContext = new MockRequestContext(
                request,
                context,
                cancellationToken,
                body.Bytes,
                body.State == MockBodyCapture.Truncated);
            var route = TryMatchRoute(request, mockContext);
            var matchedRouteId = route?.RouteId;
            var historyBody = body.Bytes ?? Array.Empty<byte>();

            try
            {
                MockResponse responseModel;
                if (route == null)
                {
                    responseModel = new MockResponse
                    {
                        StatusCode = 404,
                        Headers = new HttpHeaders(),
                        Body = Encoding.UTF8.GetBytes("No mock route matched request.")
                    };
                }
                else
                {
                    responseModel = await route.Handler(mockContext).ConfigureAwait(false);
                    if (responseModel == null)
                        responseModel = new MockResponse();
                }

                if (responseModel.Delay > TimeSpan.Zero)
                    await Task.Delay(responseModel.Delay, cancellationToken).ConfigureAwait(false);

                var response = new UHttpResponse(
                    statusCode: (HttpStatusCode)responseModel.StatusCode,
                    headers: responseModel.Headers?.Clone() ?? new HttpHeaders(),
                    body: responseModel.Body != null ? (byte[])responseModel.Body.Clone() : Array.Empty<byte>(),
                    elapsedTime: context.Elapsed,
                    request: request);

                started.Stop();
                RecordHistory(request, historyBody, matchedRouteId, (int)response.StatusCode, started.Elapsed);
                return response;
            }
            catch (OperationCanceledException)
            {
                started.Stop();
                RecordHistory(request, historyBody, matchedRouteId, 499, started.Elapsed);
                throw;
            }
            catch (Exception ex)
            {
                started.Stop();
                RecordHistory(request, historyBody, matchedRouteId, 500, started.Elapsed);

                return new UHttpResponse(
                    statusCode: HttpStatusCode.InternalServerError,
                    headers: new HttpHeaders(),
                    body: Encoding.UTF8.GetBytes("Mock route failed: " + ex.Message),
                    elapsedTime: context.Elapsed,
                    request: request,
                    error: new UHttpError(UHttpErrorType.Unknown, ex.Message, ex, HttpStatusCode.InternalServerError));
            }
        }

        /// <summary>
        /// Asserts that a specific path has been requested exactly the specified number of times.
        /// </summary>
        public void AssertReceived(string path, int count)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));

            int actual;
            lock (_lock)
            {
                actual = _history.Count(entry =>
                    string.Equals(entry.Path, path, StringComparison.Ordinal));
            }

            if (actual != count)
            {
                throw new InvalidOperationException(
                    $"Expected {count} request(s) for path '{path}', but got {actual}.");
            }
        }

        /// <summary>
        /// Asserts that no requests were received that did not match a registered mock route.
        /// </summary>
        public void AssertNoUnexpectedRequests()
        {
            lock (_lock)
            {
                foreach (var entry in _history)
                {
                    if (string.IsNullOrEmpty(entry.RouteId))
                    {
                        throw new InvalidOperationException(
                            $"Unexpected request: {entry.Method} {entry.Path}.");
                    }
                }
            }
        }

        /// <summary>
        /// Asserts that the last received request satisfies the specified condition.
        /// </summary>
        public void AssertLastRequest(Func<MockHistoryEntry, bool> predicate, string failureMessage = null)
        {
            if (predicate == null) throw new ArgumentNullException(nameof(predicate));

            MockHistoryEntry last;
            lock (_lock)
            {
                if (_history.Count <= 0)
                    throw new InvalidOperationException("No request history available.");

                last = default;
                foreach (var entry in _history)
                    last = entry;
            }

            if (!predicate(last))
            {
                throw new InvalidOperationException(
                    failureMessage ??
                    $"Last request assertion failed for {last.Method} {last.Path}.");
            }
        }

        private async ValueTask<MockCapturedBody> ReadRequestBodyAsync(
            UHttpRequest request,
            RequestContext context,
            CancellationToken cancellationToken)
        {
            var maxBytes = MaxRequestBodyBytes;
            var shared = context.GetState<MockCapturedBody>(MockRequestBodyReader.ContextStateKey);
            if (shared != null &&
                ReferenceEquals(shared.Request, request) &&
                shared.Bytes != null)
            {
                // The transport's capture has its own cap: reuse it within this server's cap, cut it to a
                // prefix when it is longer, and read again only when it stopped short of this cap.
                if (shared.Bytes.Length > maxBytes ||
                    (shared.Bytes.Length == maxBytes && shared.State == MockBodyCapture.Truncated))
                {
                    var prefix = new byte[maxBytes];
                    Buffer.BlockCopy(shared.Bytes, 0, prefix, 0, maxBytes);
                    return new MockCapturedBody(request, prefix, MockBodyCapture.Truncated);
                }

                if (shared.State == MockBodyCapture.Complete)
                    return shared;
            }

            return await MockRequestBodyReader.ReadAsync(
                request,
                maxBytes,
                readOneShot: true,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Picks the best route for <paramref name="evalContext"/>. Candidates are snapshotted under the lock,
        /// user matchers run outside it (#1070), and the winner is re-checked (still published, invocations
        /// left) and its invocation counted under the lock.
        /// </summary>
        private MockRoute TryMatchRoute(UHttpRequest request, MockRequestContext evalContext)
        {
            List<MockRoute> candidates = null;
            lock (_lock)
            {
                for (int i = 0; i < _routes.Count; i++)
                {
                    var route = _routes[i];
                    if (route == null || route.Method != request.Method)
                        continue;
                    if (route.RemainingInvocations.HasValue && route.RemainingInvocations.Value <= 0)
                        continue;

                    candidates ??= new List<MockRoute>();
                    candidates.Add(route);
                }
            }

            if (candidates == null)
                return null;

            var path = request.Uri.AbsolutePath;
            List<MockRoute> matched = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                var route = candidates[i];
                if (!PathMatches(route.PathPattern, path))
                    continue;

                var matchers = route.Matchers;
                var isMatch = true;
                for (int matcherIndex = 0; matcherIndex < matchers.Length; matcherIndex++)
                {
                    if (!matchers[matcherIndex](evalContext))
                    {
                        isMatch = false;
                        break;
                    }
                }

                if (!isMatch)
                    continue;

                matched ??= new List<MockRoute>();
                matched.Add(route);
            }

            if (matched == null)
                return null;

            lock (_lock)
            {
                MockRoute best = null;
                for (int i = 0; i < matched.Count; i++)
                {
                    var route = matched[i];
                    if (!route.IsPublished)
                        continue;
                    if (route.RemainingInvocations.HasValue && route.RemainingInvocations.Value <= 0)
                        continue;

                    if (best == null ||
                        route.Priority > best.Priority ||
                        (route.Priority == best.Priority && route.RegistrationOrder < best.RegistrationOrder))
                    {
                        best = route;
                    }
                }

                if (best != null && best.RemainingInvocations.HasValue)
                    best.RemainingInvocations = best.RemainingInvocations.Value - 1;

                return best;
            }
        }

        private void RecordHistory(
            UHttpRequest request,
            byte[] requestBody,
            string routeId,
            int responseStatusCode,
            TimeSpan duration)
        {
            var entry = new MockHistoryEntry
            {
                TimestampUtc = DateTime.UtcNow,
                Method = request.Method,
                Path = request.Uri.AbsolutePath,
                RequestHeaders = request.Headers.Clone(),
                RequestBody = requestBody,
                RouteId = routeId,
                ResponseStatusCode = responseStatusCode,
                Duration = duration
            };

            lock (_lock)
            {
                _history.Enqueue(entry);
                while (_history.Count > _historyCapacity)
                    _history.Dequeue();
            }
        }

        private static bool PathMatches(string pattern, string path)
        {
            if (string.Equals(pattern, path, StringComparison.Ordinal))
                return true;

            if (pattern.StartsWith("regex:", StringComparison.Ordinal))
            {
                var regexPattern = pattern.Substring("regex:".Length);
                return GetCachedRegex(regexPattern).IsMatch(path);
            }

            int patternIndex = 0;
            int pathIndex = 0;
            while (true)
            {
                var hasPatternSegment = TryReadNextPathSegment(pattern, ref patternIndex, out var patternStart, out var patternLength);
                var hasPathSegment = TryReadNextPathSegment(path, ref pathIndex, out var pathStart, out var pathLength);

                if (!hasPatternSegment || !hasPathSegment)
                    return hasPatternSegment == hasPathSegment;

                if (IsWildcardOrParameter(pattern, patternStart, patternLength))
                {
                    continue;
                }

                if (patternLength != pathLength ||
                    string.CompareOrdinal(pattern, patternStart, path, pathStart, patternLength) != 0)
                {
                    return false;
                }
            }
        }

        private static bool TryReadNextPathSegment(
            string path,
            ref int index,
            out int start,
            out int length)
        {
            start = 0;
            length = 0;

            if (string.IsNullOrEmpty(path))
                return false;

            int trimmedStart = 0;
            int trimmedEnd = path.Length;
            while (trimmedStart < trimmedEnd && path[trimmedStart] == '/')
                trimmedStart++;
            while (trimmedEnd > trimmedStart && path[trimmedEnd - 1] == '/')
                trimmedEnd--;
            if (trimmedStart >= trimmedEnd)
                return false;

            int i = index < trimmedStart ? trimmedStart : index;
            if (i >= trimmedEnd)
            {
                index = i;
                return false;
            }

            start = i;
            while (i < trimmedEnd && path[i] != '/')
                i++;
            length = i - start;
            index = i < trimmedEnd ? i + 1 : i;
            return true;
        }

        private static bool IsWildcardOrParameter(string pattern, int start, int length)
        {
            if (length == 1 && pattern[start] == '*')
                return true;

            return length >= 2 &&
                pattern[start] == '{' &&
                pattern[start + length - 1] == '}';
        }

        private static Regex GetCachedRegex(string pattern)
        {
            if (s_regexCache.Count > RegexCacheHardLimit)
                s_regexCache.Clear();

            return s_regexCache.GetOrAdd(
                pattern,
                key => new Regex(key, RegexOptions.CultureInvariant));
        }

        /// <summary>
        /// Configures a route started by <see cref="When"/>. The route is published when
        /// <c>Respond</c> or <c>RespondSequence</c> is called; each later call republishes an immutable copy
        /// atomically. Not thread-safe: configure a builder from one thread.
        /// </summary>
        public sealed class MockRouteBuilder
        {
            private readonly MockHttpServer _server;
            private readonly HttpMethod _method;
            private readonly string _pathPattern;
            private readonly string _routeId;
            private readonly List<Func<MockRequestContext, bool>> _matchers = new List<Func<MockRequestContext, bool>>();
            private int _priority;
            private int? _times;
            private Func<MockRequestContext, ValueTask<MockResponse>> _handler;
            private MockRoute _published;

            internal MockRouteBuilder(MockHttpServer server, HttpMethod method, string pathPattern, string routeId)
            {
                _server = server ?? throw new ArgumentNullException(nameof(server));
                _method = method;
                _pathPattern = pathPattern;
                _routeId = routeId;
            }

            public string RouteId => _routeId;

            public MockRouteBuilder Priority(int value)
            {
                _priority = value;
                return Republish(resetInvocations: false);
            }

            public MockRouteBuilder Times(int count)
            {
                if (count <= 0)
                    throw new ArgumentOutOfRangeException(nameof(count), "Times must be > 0.");
                _times = count;
                return Republish(resetInvocations: true);
            }

            private MockRouteBuilder AddMatcher(Func<MockRequestContext, bool> matcher)
            {
                _matchers.Add(matcher);
                return Republish(resetInvocations: false);
            }

            private MockRouteBuilder Publish(Func<MockRequestContext, ValueTask<MockResponse>> handler)
            {
                _handler = handler;
                return Republish(resetInvocations: false);
            }

            // Before the first Respond the configuration is only staged; afterwards every change swaps in a
            // new immutable route (matchers copied to an array) under the server lock (#1070).
            private MockRouteBuilder Republish(bool resetInvocations)
            {
                if (_handler == null)
                    return this;

                var next = new MockRoute
                {
                    Method = _method,
                    PathPattern = _pathPattern,
                    Handler = _handler,
                    Priority = _priority,
                    RemainingInvocations = _times,
                    RouteId = _routeId,
                    Matchers = _matchers.ToArray()
                };

                _published = _server.PublishRoute(_published, next, resetInvocations);
                return this;
            }

            public MockRouteBuilder WithHeader(string name, Func<string, bool> predicate)
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("Header name is required.", nameof(name));
                if (predicate == null) throw new ArgumentNullException(nameof(predicate));

                return AddMatcher(ctx =>
                {
                    var value = ctx.Headers.Get(name);
                    return value != null && predicate(value);
                });
            }

            public MockRouteBuilder WithQuery(string name, Func<string, bool> predicate)
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("Query name is required.", nameof(name));
                if (predicate == null) throw new ArgumentNullException(nameof(predicate));

                return AddMatcher(ctx =>
                {
                    var value = GetQueryParameter(ctx.Query, name);
                    return value != null && predicate(value);
                });
            }

            public MockRouteBuilder WithBody(Func<byte[], bool> predicate)
            {
                if (predicate == null) throw new ArgumentNullException(nameof(predicate));
                return AddMatcher(ctx =>
                    predicate(ctx.TryGetBufferedBody(out var body) && !body.IsEmpty
                        ? body.ToArray()
                        : Array.Empty<byte>()));
            }

            /// <summary>
            /// Matches when the buffered request body deserializes to <typeparamref name="T"/> through the
            /// registered JSON module and <paramref name="predicate"/> returns true. An empty body, malformed
            /// JSON or a value that does not fit <typeparamref name="T"/> (a data-level
            /// <c>JsonSerializationException</c>) is "no match".
            /// </summary>
            /// <remarks>
            /// Configuration errors are not swallowed: a missing JSON module
            /// (<see cref="InvalidOperationException"/>), a <typeparamref name="T"/> the serializer cannot
            /// produce (<see cref="NotSupportedException"/>, or a <c>JsonSerializationException</c> wrapping
            /// one, as <c>JsonUtilitySerializer</c> throws) and exceptions thrown by
            /// <paramref name="predicate"/> propagate out of <see cref="MockHttpServer.DispatchAsync"/>.
            /// </remarks>
            public MockRouteBuilder WithJsonBody<T>(Func<T, bool> predicate)
            {
                if (predicate == null) throw new ArgumentNullException(nameof(predicate));

                return AddMatcher(ctx =>
                {
                    if (!ctx.TryGetBufferedBody(out var body))
                        return false;

                    if (body.IsEmpty)
                        return false;

                    // #1072: only a data-level failure (malformed JSON, a value that does not fit T) means
                    // "no match". A missing JSON bridge, an unsupported T and predicate exceptions are test
                    // configuration errors and propagate out of DispatchAsync to the test.
                    var bridge = ProjectJsonBridge.GetRequired("MockHttpServer.WithJsonBody(...)");
                    object raw;
                    try
                    {
                        raw = bridge.Deserialize(Encoding.UTF8.GetString(body.Span), typeof(T));
                    }
                    catch (Exception ex) when (bridge is IJsonErrorClassifier classifier && classifier.IsDataError(ex))
                    {
                        return false;
                    }

                    // JSON null for a non-nullable value type does not fit T either.
                    if (raw == null && default(T) != null)
                        return false;

                    return predicate((T)raw);
                });
            }

            public MockRouteBuilder Respond(Func<MockResponseBuilder, MockResponseBuilder> configure)
            {
                if (configure == null) throw new ArgumentNullException(nameof(configure));
                return Publish(_ =>
                {
                    var builder = configure(new MockResponseBuilder());
                    var response = (builder ?? new MockResponseBuilder()).Build();
                    return new ValueTask<MockResponse>(response);
                });
            }

            public MockRouteBuilder Respond(Func<MockRequestContext, ValueTask<MockResponse>> handler)
            {
                return Publish(handler ?? throw new ArgumentNullException(nameof(handler)));
            }

            public MockRouteBuilder RespondSequence(params Func<MockResponseBuilder, MockResponseBuilder>[] sequence)
            {
                if (sequence == null || sequence.Length == 0)
                    throw new ArgumentException("Sequence must include at least one response.", nameof(sequence));

                var responses = new Queue<MockResponse>(sequence.Length);
                for (int i = 0; i < sequence.Length; i++)
                {
                    if (sequence[i] == null)
                        throw new ArgumentException("Sequence contains null response builder.", nameof(sequence));
                    var response = sequence[i](new MockResponseBuilder())?.Build() ?? new MockResponseBuilder().Build();
                    responses.Enqueue(response);
                }

                var gate = new object();
                return Publish(_ =>
                {
                    lock (gate)
                    {
                        if (responses.Count == 0)
                        {
                            return new ValueTask<MockResponse>(new MockResponse
                            {
                                StatusCode = 410,
                                Body = Encoding.UTF8.GetBytes("Mock response sequence exhausted.")
                            });
                        }

                        var next = responses.Dequeue();
                        return new ValueTask<MockResponse>(new MockResponse
                        {
                            StatusCode = next.StatusCode,
                            Headers = next.Headers?.Clone() ?? new HttpHeaders(),
                            Body = next.Body != null ? (byte[])next.Body.Clone() : null,
                            Delay = next.Delay
                        });
                    }
                });
            }

            private static string GetQueryParameter(string query, string name)
            {
                if (string.IsNullOrEmpty(query))
                    return null;

                var trimmed = query[0] == '?' ? query.Substring(1) : query;
                var pairs = trimmed.Split('&');
                for (int i = 0; i < pairs.Length; i++)
                {
                    if (string.IsNullOrEmpty(pairs[i]))
                        continue;

                    var kv = pairs[i].Split(new[] { '=' }, 2);
                    var key = Uri.UnescapeDataString(kv[0]);
                    if (!string.Equals(key, name, StringComparison.Ordinal))
                        continue;

                    if (kv.Length == 1)
                        return string.Empty;
                    return Uri.UnescapeDataString(kv[1]);
                }

                return null;
            }
        }
    }
}
