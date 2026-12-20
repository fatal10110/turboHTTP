using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;

namespace TurboHTTP.JSON
{
    /// <summary>
    /// Extension methods for JSON serialization/deserialization on responses and client.
    /// Uses the registered <see cref="JsonSerializer"/> (the built-in LiteJson serializer,
    /// or the <c>JsonUtility</c>-backed one when TurboHTTP.Complete is in the build, unless you set your own).
    /// </summary>
    public static class JsonExtensions
    {
        /// <summary>
        /// Deserialize the response body as JSON.
        /// Returns default(T) if body is null or empty.
        /// </summary>
        /// <remarks>
        /// Uses UTF-8 encoding unconditionally per RFC 8259 Section 8.1:
        /// "JSON text exchanged between systems MUST be encoded using UTF-8."
        /// </remarks>
        /// <exception cref="JsonSerializationException">Deserialization failed</exception>
        /// <exception cref="NotSupportedException">
        /// The default serializer cannot map <typeparamref name="T"/> (the engine-free LiteJson default
        /// reads only object/Dictionary/List/scalars; the <c>JsonUtility</c>-backed default of
        /// TurboHTTP.Complete follows <c>JsonUtility</c> rules for custom types); the message names the alternatives.
        /// </exception>
        public static T AsJson<T>(this UHttpResponse response)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            if (response.Body.IsEmpty)
                return default;

            return JsonSerializer.Default.Deserialize<T>(response.Body);
        }

        /// <summary>
        /// Deserialize the response body as JSON using a specific serializer.
        /// Returns default(T) if body is null or empty.
        /// </summary>
        public static T AsJson<T>(this UHttpResponse response, IJsonSerializer serializer)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            if (serializer == null) throw new ArgumentNullException(nameof(serializer));
            if (response.Body.IsEmpty)
                return default;

            return serializer.Deserialize<T>(response.Body);
        }

        /// <summary>
        /// Try to deserialize the response body as JSON.
        /// Returns false if the body is empty or the serializer reports the content as invalid JSON.
        /// </summary>
        /// <remarks>
        /// Only <see cref="JsonSerializationException"/> (bad data) is converted to false. A serializer
        /// adapter must wrap its own parse exceptions in <see cref="JsonSerializationException"/> to have
        /// them reported as false; any other exception it throws (including
        /// <see cref="ArgumentNullException"/>) propagates.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="response"/> is null.</exception>
        /// <exception cref="NotSupportedException">
        /// The serializer cannot map <typeparamref name="T"/> at all (a configuration error, not bad data).
        /// </exception>
        public static bool TryAsJson<T>(this UHttpResponse response, out T result)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            try
            {
                result = response.AsJson<T>();
                return !response.Body.IsEmpty;
            }
            catch (JsonSerializationException)
            {
                result = default;
                return false;
            }
        }

        /// <summary>
        /// Send a GET request and deserialize the JSON response.
        /// Throws on non-2xx status.
        /// </summary>
        /// <exception cref="UHttpException">The request failed, or the response is not 2xx: then the
        /// error is <see cref="UHttpErrorType.HttpError"/> and <see cref="UHttpError.ResponseBody"/> holds a
        /// bounded, redacted copy of the response body.</exception>
        public static async Task<T> GetJsonAsync<T>(
            this UHttpClient client,
            string url,
            CancellationToken cancellationToken = default)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));

            using var response = await client
                .Get(url)
                .WithHeader("Accept", ContentTypes.Json)
                .SendBufferedAsync(cancellationToken)
                .ConfigureAwait(false);

            JsonErrorBody.EnsureSuccessStatusCode(response);
            return response.AsJson<T>();
        }

        /// <summary>
        /// Send a POST request with JSON body and deserialize the response.
        /// Throws on non-2xx status.
        /// </summary>
        /// <exception cref="UHttpException">The request failed, or the response is not 2xx: then the
        /// error is <see cref="UHttpErrorType.HttpError"/> and <see cref="UHttpError.ResponseBody"/> holds a
        /// bounded, redacted copy of the response body.</exception>
        public static async Task<TResponse> PostJsonAsync<TRequest, TResponse>(
            this UHttpClient client,
            string url,
            TRequest data,
            CancellationToken cancellationToken = default)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));

            using var response = await client
                .Post(url)
                .WithJsonBody(data)
                .WithHeader("Accept", ContentTypes.Json)
                .SendBufferedAsync(cancellationToken)
                .ConfigureAwait(false);

            JsonErrorBody.EnsureSuccessStatusCode(response);
            return response.AsJson<TResponse>();
        }

        /// <summary>
        /// Send a PUT request with JSON body and deserialize the response.
        /// Throws on non-2xx status.
        /// </summary>
        /// <exception cref="UHttpException">The request failed, or the response is not 2xx: then the
        /// error is <see cref="UHttpErrorType.HttpError"/> and <see cref="UHttpError.ResponseBody"/> holds a
        /// bounded, redacted copy of the response body.</exception>
        public static async Task<TResponse> PutJsonAsync<TRequest, TResponse>(
            this UHttpClient client,
            string url,
            TRequest data,
            CancellationToken cancellationToken = default)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));

            using var response = await client
                .Put(url)
                .WithJsonBody(data)
                .WithHeader("Accept", ContentTypes.Json)
                .SendBufferedAsync(cancellationToken)
                .ConfigureAwait(false);

            JsonErrorBody.EnsureSuccessStatusCode(response);
            return response.AsJson<TResponse>();
        }

        /// <summary>
        /// Send a PATCH request with JSON body and deserialize the response.
        /// Throws on non-2xx status.
        /// </summary>
        /// <exception cref="UHttpException">The request failed, or the response is not 2xx: then the
        /// error is <see cref="UHttpErrorType.HttpError"/> and <see cref="UHttpError.ResponseBody"/> holds a
        /// bounded, redacted copy of the response body.</exception>
        public static async Task<TResponse> PatchJsonAsync<TRequest, TResponse>(
            this UHttpClient client,
            string url,
            TRequest data,
            CancellationToken cancellationToken = default)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));

            using var response = await client
                .Patch(url)
                .WithJsonBody(data)
                .WithHeader("Accept", ContentTypes.Json)
                .SendBufferedAsync(cancellationToken)
                .ConfigureAwait(false);

            JsonErrorBody.EnsureSuccessStatusCode(response);
            return response.AsJson<TResponse>();
        }

        /// <summary>
        /// Send a DELETE request and deserialize the JSON response.
        /// Throws on non-2xx status.
        /// </summary>
        /// <exception cref="UHttpException">The request failed, or the response is not 2xx: then the
        /// error is <see cref="UHttpErrorType.HttpError"/> and <see cref="UHttpError.ResponseBody"/> holds a
        /// bounded, redacted copy of the response body.</exception>
        public static async Task<T> DeleteJsonAsync<T>(
            this UHttpClient client,
            string url,
            CancellationToken cancellationToken = default)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));

            using var response = await client
                .Delete(url)
                .WithHeader("Accept", ContentTypes.Json)
                .SendBufferedAsync(cancellationToken)
                .ConfigureAwait(false);

            JsonErrorBody.EnsureSuccessStatusCode(response);
            return response.AsJson<T>();
        }
    }
}
