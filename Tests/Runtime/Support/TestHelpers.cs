using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.WebSocket;

namespace TurboHTTP.Tests
{
    public static class TestHelpers
    {
        public static (UHttpClient Client, MockTransport Transport) CreateMockClient(
            HttpStatusCode statusCode = HttpStatusCode.OK,
            HttpHeaders responseHeaders = null,
            byte[] responseBody = null,
            UHttpError responseError = null,
            IEnumerable<IHttpInterceptor> interceptors = null)
        {
            var transport = new MockTransport(
                statusCode,
                responseHeaders,
                responseBody,
                responseError);

            var options = new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true
            };

            if (interceptors != null)
            {
                options.Interceptors = new List<IHttpInterceptor>(interceptors);
            }

            return (new UHttpClient(options), transport);
        }

        /// <summary>
        /// Opts a request dispatched straight to a transport into cleartext. Loopback fixtures talk
        /// http:// and ws:// to in-process servers, and <c>AllowCleartext</c> defaults to false in iOS
        /// and Android players (true in the Editor, #85), so they opt in explicitly to behave the same
        /// on both (#321): <c>AllowCleartext = true</c> on <see cref="UHttpClientOptions"/>, this for a
        /// request that bypasses the client, or the overloads below for a WebSocket connect.
        /// </summary>
        public static UHttpRequest AllowLoopbackCleartext(UHttpRequest request)
        {
            return request.WithMetadata(RequestMetadataKeys.AllowCleartext, true);
        }

        /// <summary>
        /// Opts WebSocket options into <c>ws://</c> and returns the same instance. Every test that connects to
        /// <c>ws://</c> needs it, mock transports included: the connection checks the policy before it calls the
        /// transport (#1649). Only tests of the policy itself set <c>AllowCleartext</c> directly.
        /// </summary>
        public static WebSocketConnectionOptions AllowLoopbackCleartext(this WebSocketConnectionOptions options)
        {
            options.AllowCleartext = true;
            return options;
        }

        /// <summary>
        /// The same opt-in for a client whose <c>WebSocket(...)</c> extensions connect to <c>ws://</c>: the
        /// connection inherits <c>AllowCleartext</c> from the client options.
        /// </summary>
        public static UHttpClientOptions AllowLoopbackCleartext(this UHttpClientOptions options)
        {
            options.AllowCleartext = true;
            return options;
        }

        public static UHttpRequest CreateRequest(
            HttpMethod method = HttpMethod.GET,
            string url = "https://example.test/resource",
            HttpHeaders headers = null,
            byte[] body = null,
            TimeSpan? timeout = null,
            IReadOnlyDictionary<string, object> metadata = null)
        {
            return new UHttpRequest(
                method,
                new Uri(url),
                headers ?? new HttpHeaders(),
                body,
                timeout ?? TimeSpan.FromSeconds(30),
                metadata);
        }

        public static async Task AssertCompletesWithinAsync(
            Task task,
            TimeSpan timeout,
            string failureMessage = null,
            CancellationToken cancellationToken = default)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be greater than zero.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timeoutTask = Task.Delay(timeout, timeoutCts.Token);
            var completed = await Task.WhenAny(task, timeoutTask).ConfigureAwait(false);
            if (completed != task)
            {
                throw new AssertionException(
                    failureMessage ??
                    $"Expected task to complete within {timeout.TotalMilliseconds:F0}ms.");
            }

            timeoutCts.Cancel();
            await task.ConfigureAwait(false);
        }

        public static async Task<T> AssertCompletesWithinAsync<T>(
            Task<T> task,
            TimeSpan timeout,
            string failureMessage = null,
            CancellationToken cancellationToken = default)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be greater than zero.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timeoutTask = Task.Delay(timeout, timeoutCts.Token);
            var completed = await Task.WhenAny(task, timeoutTask).ConfigureAwait(false);
            if (completed != task)
            {
                throw new AssertionException(
                    failureMessage ??
                    $"Expected task to complete within {timeout.TotalMilliseconds:F0}ms.");
            }

            timeoutCts.Cancel();
            return await task.ConfigureAwait(false);
        }

        /// <summary>
        /// Awaits <paramref name="action"/> and expects exactly <typeparamref name="TException"/>: a
        /// subclass fails the assertion (#882). Use <see cref="AssertThrowsInstanceOfAsync{TException}"/>
        /// when the call site means a base type.
        /// </summary>
        public static Task<TException> AssertThrowsAsync<TException>(
            Func<Task> action,
            Func<TException, bool> predicate = null,
            string details = null)
            where TException : Exception
        {
            return ExpectThrowsAsync(action, predicate, details, exactType: true);
        }

        /// <summary>
        /// Awaits <paramref name="action"/> and expects <typeparamref name="TException"/> or any
        /// subclass of it.
        /// </summary>
        public static Task<TException> AssertThrowsInstanceOfAsync<TException>(
            Func<Task> action,
            Func<TException, bool> predicate = null,
            string details = null)
            where TException : Exception
        {
            return ExpectThrowsAsync(action, predicate, details, exactType: false);
        }

        private static async Task<TException> ExpectThrowsAsync<TException>(
            Func<Task> action,
            Func<TException, bool> predicate,
            string details,
            bool exactType)
            where TException : Exception
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            Exception caught = null;
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                caught = ex;
            }

            if (caught == null)
            {
                throw new AssertionException(
                    details ??
                    $"Expected exception {typeof(TException).Name} but no exception was thrown.");
            }

            if (!(caught is TException expected) || (exactType && caught.GetType() != typeof(TException)))
            {
                throw new AssertionException(
                    $"Expected exception {typeof(TException).Name} but got {caught.GetType().Name}: {caught.Message}",
                    caught);
            }

            if (predicate != null && !predicate(expected))
            {
                throw new AssertionException(
                    details ??
                    $"Exception predicate failed for {typeof(TException).Name}: {expected.Message}");
            }

            return expected;
        }
    }
}
