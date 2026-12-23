using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Files
{
    /// <summary>
    /// A multipart/form-data body streamed part by part with a known length. Each read session opens the
    /// files again, so retries and redirects can resend it. A detached clone shares the snapshot: it has
    /// the same length and fails like the original when a file has changed size since.
    /// </summary>
    internal sealed class MultipartRequestBody : UHttpRequestBody
    {
        private readonly MultipartContent _content;

        internal MultipartRequestBody(MultipartContent content)
        {
            _content = content;
        }

        // The closing delimiter is always there.
        public override bool IsEmpty => false;

        public override long? Length => _content.Length;

        public override RequestBodyReplayability Replayability => RequestBodyReplayability.Replayable;

        public override bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
        {
            data = default;
            return false;
        }

        internal override ValueTask<RequestBodyReadSession> OpenReadSessionCoreAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return new ValueTask<RequestBodyReadSession>(
                CreateReadSession(_content.OpenRead(asynchronous: true), _content.Length));
        }

        internal override UHttpRequestBody CloneDetachedCore() => new MultipartRequestBody(_content);
    }
}
