using System;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Transport.Internal
{
    internal static class ExpectContinueHelper
    {
        internal static bool ShouldAwaitExpectContinue(UHttpRequest request)
        {
            return request != null &&
                HasExpectContinueHeader(request.Headers) &&
                HasRequestBody(request.Content);
        }

        internal static bool HasRequestBody(UHttpRequestBody content)
        {
            if (content == null)
                return false;

            if (content.TrailerProvider != null)
                return true;

            if (content.TryGetBufferedData(out var buffered))
                return !buffered.IsEmpty;

            return !content.Length.HasValue || content.Length.Value > 0;
        }

        internal static bool TryGetKnownRequestBodyLength(UHttpRequestBody content, out long length)
        {
            length = 0;
            if (content == null)
                return false;

            if (content.TryGetBufferedData(out var buffered))
            {
                length = buffered.Length;
                return true;
            }

            if (!content.Length.HasValue)
                return false;

            length = content.Length.Value;
            return true;
        }

        internal static bool HasExpectContinueHeader(HttpHeaders headers)
        {
            if (headers == null || !headers.Contains("Expect"))
                return false;

            return HttpFieldList.ContainsToken(headers.GetValues("Expect"), "100-continue");
        }

        /// <summary>
        /// True when the request carries the 100-continue expectation and no other one: every
        /// member of every <c>Expect</c> field line is <c>100-continue</c> (RFC 9110 Section 10.1.1).
        /// A 417 to a request with another expectation may be about that one, so only this shape is
        /// repeated without <c>Expect</c>.
        /// </summary>
        internal static bool HasOnlyExpectContinueExpectation(HttpHeaders headers)
        {
            if (headers == null || !headers.Contains("Expect"))
                return false;

            bool sawContinue = false;
            var members = new HttpFieldListTokenizer(headers.GetValues("Expect"));
            while (members.MoveNext())
            {
                if (!members.Current.Equals("100-continue".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return false;
                sawContinue = true;
            }

            return sawContinue;
        }

        /// <summary>
        /// True when a member of the field list <paramref name="value"/> equals
        /// <paramref name="token"/>, ASCII case-insensitively (<see cref="HttpFieldList.ContainsToken(string, string)"/>).
        /// </summary>
        internal static bool HeaderValueContainsToken(string value, string token)
        {
            return HttpFieldList.ContainsToken(value, token);
        }
    }
}
