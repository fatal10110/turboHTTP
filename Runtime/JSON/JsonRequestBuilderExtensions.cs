using System;
using System.Text;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.JSON
{
    /// <summary>
    /// Extension methods for adding JSON body support to <see cref="UHttpRequest"/>.
    /// </summary>
    public static class JsonRequestBuilderExtensions
    {
        /// <summary>
        /// Set body to pre-serialized JSON string. Sets Content-Type to application/json.
        /// This is the recommended approach for IL2CPP builds — users can serialize
        /// with their own IL2CPP-safe serializer (Unity's JsonUtility, Newtonsoft with AOT,
        /// or source-generated System.Text.Json).
        /// </summary>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="request"/> or <paramref name="json"/> is null.</exception>
        /// <exception cref="ObjectDisposedException">Thrown when <paramref name="request"/> is disposed; nothing is serialised.</exception>
        public static UHttpRequest WithJsonBody(this UHttpRequest request, string json)
        {
            ValidateRequest(request);
            if (json == null) throw new ArgumentNullException(nameof(json));
            // UTF-8 encode into a pooled buffer. Uses GetByteCount+GetBytes (two passes) because
            // Encoding.UTF8.GetBytes(ReadOnlySpan<char>, Span<byte>) requires .NET Core 2.1+
            // and is unavailable on .NET Standard 2.1 / Unity IL2CPP. A temporary byte[] is
            // allocated by GetBytes; the final body bytes land in the pooled writer.
            var writer = new PooledArrayBufferWriter();
            try
            {
                var byteCount = Encoding.UTF8.GetByteCount(json);
                var span = writer.GetSpan(byteCount);
                var bytes = Encoding.UTF8.GetBytes(json);
                bytes.CopyTo(span);
                writer.Advance(byteCount);
                return AttachJsonBody(request, writer);
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Serialize the object to JSON and set as body.
        /// Uses the registered JSON serializer (see <see cref="JsonSerializer.Default"/>:
        /// LiteJson built in, the <c>JsonUtility</c>-backed serializer with TurboHTTP.Complete).
        /// Writes into a pooled buffer; intermediate allocations depend on the serializer:
        /// LiteJson bridges via its string path (one string + one temp byte[] — .NET Standard 2.1
        /// IL2CPP constraint). System.Text.Json writes directly with zero intermediate allocation.
        /// </summary>
        /// <remarks>
        /// <para><b>IL2CPP Note:</b> LiteJson is AOT-safe but only supports primitives,
        /// dictionaries, and lists. For complex types, either:</para>
        /// <list type="bullet">
        /// <item>Register a Newtonsoft serializer at startup</item>
        /// <item>Use <see cref="WithJsonBody(UHttpRequest, string)"/> with pre-serialized JSON</item>
        /// </list>
        /// </remarks>
        public static UHttpRequest WithJsonBody<T>(this UHttpRequest request, T value)
        {
            ValidateRequest(request);
            var writer = new PooledArrayBufferWriter();
            try
            {
                JsonSerializer.Default.Serialize(value, writer);
                return AttachJsonBody(request, writer);
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Serialize the object to JSON using a specific serializer.
        /// Writes into a pooled buffer; intermediate allocations depend on the serializer
        /// (see <see cref="WithJsonBody{T}(UHttpRequest, T)"/> remarks).
        /// </summary>
        /// <param name="request">The request.</param>
        /// <param name="value">Object to serialize.</param>
        /// <param name="serializer">Serializer to use (overrides default).</param>
        public static UHttpRequest WithJsonBody<T>(this UHttpRequest request, T value, IJsonSerializer serializer)
        {
            ValidateRequest(request);
            if (serializer == null) throw new ArgumentNullException(nameof(serializer));
            var writer = new PooledArrayBufferWriter();
            try
            {
                serializer.Serialize(value, writer);
                return AttachJsonBody(request, writer);
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }

#if TURBOHTTP_USE_SYSTEM_TEXT_JSON
        /// <summary>
        /// Serialize using System.Text.Json with custom options.
        /// Only available when TURBOHTTP_USE_SYSTEM_TEXT_JSON is defined in the project's scripting
        /// defines (the org.nuget.system.text.json package's versionDefines entry enables only the
        /// TurboHTTP.JSON.SystemTextJson adapter, not this overload).
        /// </summary>
        /// <remarks>
        /// Compiled in CI by the shadow build's editor-opt-in variant. To use System.Text.Json for every
        /// JSON call instead, register <c>TurboHTTP.JSON.SystemTextJson.SystemTextJsonSerializer</c>
        /// with <see cref="JsonSerializer.SetDefault"/>.
        /// </remarks>
        public static UHttpRequest WithJsonBody<T>(this UHttpRequest request, T value, System.Text.Json.JsonSerializerOptions options)
        {
            ValidateRequest(request);
            var writer = new PooledArrayBufferWriter();
            try
            {
                // System.Text.Json natively supports IBufferWriter<byte> (Utf8JsonWriter). A Utf8JsonWriter
                // takes indentation and escaping from its own options, not the serializer's, so they are
                // copied over or WriteIndented and Encoder would be ignored (#1036).
                using var jsonWriter = new System.Text.Json.Utf8JsonWriter(writer, new System.Text.Json.JsonWriterOptions
                {
                    Encoder = options?.Encoder,
                    Indented = options?.WriteIndented ?? false,
                    MaxDepth = options?.MaxDepth ?? 0,
                });
                System.Text.Json.JsonSerializer.Serialize(jsonWriter, value, options);
                jsonWriter.Flush();
                return AttachJsonBody(request, writer);
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }
#endif

        // Checked before serialising (#1035) so a null or disposed request costs no pooled buffer.
        private static void ValidateRequest(UHttpRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            request.ThrowIfDisposed();
        }

        // Transfers the writer's buffer to the request exactly once (#1035). WithLeasedBody can fail
        // before it stores the body only through its disposed check (the length always fits the
        // owner), so that ObjectDisposedException returns the detached owner to the pool here. Any
        // other failure comes after the request stored the body (disposing its previous body), and
        // so does a WithHeader failure: the request owns the buffer then and must be the only one
        // to return it, or a pooled array could be returned while the request still sends from it.
        private static UHttpRequest AttachJsonBody(UHttpRequest request, PooledArrayBufferWriter writer)
        {
            var owner = writer.DetachAsOwner();
            try
            {
                request.WithLeasedBody(owner, owner.Memory.Length);
            }
            catch (ObjectDisposedException)
            {
                owner.Dispose();
                throw;
            }

            return request.WithHeader("Content-Type", ContentTypes.Json);
        }
    }
}
