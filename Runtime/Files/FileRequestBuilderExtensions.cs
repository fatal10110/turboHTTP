using System;
using TurboHTTP.Core;

namespace TurboHTTP.Files
{
    /// <summary>
    /// Fluent <see cref="UHttpRequest"/> extensions of the Files module for file and multipart
    /// request bodies.
    /// </summary>
    public static class FileRequestBuilderExtensions
    {
        /// <summary>
        /// Sets the request body to the file at <paramref name="path"/>, streamed from disk as a
        /// <see cref="FileRequestBody"/>. The request owns the body. No <c>Content-Type</c> is set.
        /// Note: mutates the request in place.
        /// </summary>
        /// <param name="request">The request to modify.</param>
        /// <param name="path">Path of the file to send; it must exist.</param>
        /// <param name="bufferSize">Read buffer size of the file stream, in bytes.</param>
        /// <returns>The same request, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or white space.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not positive.</exception>
        /// <exception cref="System.IO.FileNotFoundException">The file does not exist.</exception>
        /// <exception cref="System.IO.IOException">The file cannot be opened.</exception>
        /// <exception cref="UnauthorizedAccessException">The file may not be read.</exception>
        public static UHttpRequest WithFileBody(
            this UHttpRequest request,
            string path,
            int bufferSize = 32768)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            return request.WithContentInternal(new FileRequestBody(path, bufferSize));
        }

        /// <summary>
        /// Sets the request body to the multipart/form-data content of <paramref name="builder"/>
        /// and its <c>Content-Type</c> (with the boundary), exactly like
        /// <see cref="MultipartFormDataBuilder.ApplyTo"/>: a body with a file from disk, or larger than
        /// 1 MiB, is streamed with a known <c>Content-Length</c>; any other body is built into a pooled buffer
        /// that the request owns and returns when it is disposed. Note: mutates the request in place.
        /// </summary>
        /// <param name="request">The request to modify.</param>
        /// <param name="builder">The multipart content to send.</param>
        /// <returns>The same request, for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="request"/> or
        /// <paramref name="builder"/> is null.</exception>
        /// <exception cref="ObjectDisposedException"><paramref name="request"/> is disposed; no body
        /// is built.</exception>
        /// <exception cref="InvalidOperationException">The boundary was supplied by the caller and
        /// occurs as a delimiter in a part's content; the request is left unchanged.</exception>
        /// <exception cref="System.IO.IOException">A file from disk cannot be opened; the request is left
        /// unchanged.</exception>
        public static UHttpRequest WithMultipartBody(
            this UHttpRequest request,
            MultipartFormDataBuilder builder)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            if (builder == null)
                throw new ArgumentNullException(nameof(builder));

            return builder.ApplyToRequest(request);
        }
    }
}
