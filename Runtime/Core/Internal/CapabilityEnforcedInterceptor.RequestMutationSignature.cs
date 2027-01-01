using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace TurboHTTP.Core.Internal
{
    internal sealed partial class CapabilityEnforcedInterceptor
    {
        // The body is compared by reference and length; its bytes are never read (#542, #546). Bytes overwritten
        // in place are therefore not noticed, which is accepted for a guard against accidents.
        private readonly struct RequestMutationSignature
        {
            public readonly HttpMethod Method;
            public readonly Uri Uri;
            public readonly UHttpRequestBody Content;
            public readonly long? ContentLength;
            public readonly TimeSpan Timeout;
            public readonly int HeaderCount;
            public readonly int HeaderHash;
            public readonly int MetadataCount;
            public readonly int MetadataHash;

            private RequestMutationSignature(UHttpRequest request)
            {
                Method = request.Method;
                Uri = request.Uri;
                Content = request.Content;
                ContentLength = request.Content?.Length;
                Timeout = request.Timeout;
                HeaderCount = request.Headers?.Count ?? 0;
                HeaderHash = ComputeHeadersHash(request.Headers);
                MetadataCount = request.MetadataView?.Count ?? 0;
                MetadataHash = ComputeMetadataHash(request.MetadataView);
            }

            public static RequestMutationSignature Capture(UHttpRequest request)
            {
                return request != null
                    ? new RequestMutationSignature(request)
                    : default;
            }

            public static int ComputeHash(UHttpRequest request)
            {
                return Capture(request).ComputeHash();
            }

            public bool Equals(RequestMutationSignature other)
            {
                return Method == other.Method &&
                       Equals(Uri, other.Uri) &&
                       ReferenceEquals(Content, other.Content) &&
                       ContentLength == other.ContentLength &&
                       Timeout == other.Timeout &&
                       HeaderCount == other.HeaderCount &&
                       HeaderHash == other.HeaderHash &&
                       MetadataCount == other.MetadataCount &&
                       MetadataHash == other.MetadataHash;
            }

            public int ComputeHash()
            {
                unchecked
                {
                    var hash = 17;
                    hash = (hash * 31) ^ (int)Method;
                    hash = (hash * 31) ^ (Uri?.GetHashCode() ?? 0);
                    hash = (hash * 31) ^ (Content != null ? RuntimeHelpers.GetHashCode(Content) : 0);
                    hash = (hash * 31) ^ ContentLength.GetHashCode();
                    hash = (hash * 31) ^ Timeout.GetHashCode();
                    hash = (hash * 31) ^ HeaderCount;
                    hash = (hash * 31) ^ HeaderHash;
                    hash = (hash * 31) ^ MetadataCount;
                    hash = (hash * 31) ^ MetadataHash;
                    return hash;
                }
            }

            private static int ComputeMetadataHash(IReadOnlyDictionary<string, object> metadata)
            {
                if (metadata == null || metadata.Count == 0)
                    return 0;

                unchecked
                {
                    var hash = 17;
                    foreach (var pair in metadata)
                    {
                        hash = (hash * 31) ^ (pair.Key?.GetHashCode() ?? 0);
                        hash = (hash * 31) ^ (pair.Value?.GetHashCode() ?? 0);
                    }

                    return hash;
                }
            }
        }
    }
}
