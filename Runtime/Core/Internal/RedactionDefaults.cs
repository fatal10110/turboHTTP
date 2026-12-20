using System;
using System.Collections.Generic;
using System.Text;

namespace TurboHTTP.Core.Internal
{
    /// <summary>
    /// The redaction placeholder and the default sensitive body-field and query-parameter names shared by
    /// Observability (HTTP Monitor body capture), JSON (error-body copies) and Testing (recordings), so every
    /// module redacts the same names (#1082). Header names live in <see cref="SensitiveHeaders"/>. Field and
    /// parameter names match format-insensitively through <see cref="NormalizeFieldName"/>: case and the
    /// separators <c>_</c>, <c>-</c>, <c>.</c> and spaces are ignored, so <c>access_token</c>,
    /// <c>accessToken</c> and <c>Access-Token</c> are one name.
    /// </summary>
    /// <remarks>
    /// The arrays are written once by the static initializer and only read afterwards, so they are safe to read
    /// from any thread. Callers that expose a list copy it; never mutate these arrays.
    /// </remarks>
    internal static class RedactionDefaults
    {
        /// <summary>The value that replaces a redacted header, query value, body field or whole body.</summary>
        internal const string Placeholder = "[REDACTED]";

        /// <summary>
        /// Default sensitive JSON body field names (also form fields). OAuth 2.0 / OIDC names: RFC 6749
        /// sections 4.1.3, 4.3.2, 5.1 and 6, RFC 7636 section 4.5, OIDC <c>id_token</c>.
        /// </summary>
        internal static readonly string[] JsonFieldNames =
        {
            "password",
            "token",
            "access_token",
            "refresh_token",
            "id_token",
            "client_secret",
            "code",
            "code_verifier",
            "authorization",
            "apiKey",
            "secret",
            "cookie"
        };

        /// <summary>Default sensitive URL query parameter names (also form fields).</summary>
        internal static readonly string[] QueryParameterNames =
        {
            "api_key",
            "apikey",
            "key",
            "token",
            "access_token",
            "refresh_token",
            "id_token",
            "client_secret",
            "code",
            "code_verifier",
            "signature",
            "sig",
            "auth",
            "password",
            // Pre-signed URL credentials (AWS SigV4, Google Cloud Storage V4).
            "X-Amz-Signature",
            "X-Amz-Credential",
            "X-Amz-Security-Token",
            "X-Goog-Signature",
            "X-Goog-Credential"
        };

        /// <summary>
        /// Returns <paramref name="name"/> lowercased (invariant) without <c>_</c>, <c>-</c>, <c>.</c> and spaces;
        /// <c>null</c> or empty gives an empty string.
        /// </summary>
        internal static string NormalizeFieldName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            var builder = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (c == '_' || c == '-' || c == '.' || c == ' ')
                    continue;
                builder.Append(char.ToLowerInvariant(c));
            }

            return builder.ToString();
        }

        /// <summary>
        /// Returns a new ordinal set holding the normalized names of <paramref name="first"/> and, when not
        /// <c>null</c>, <paramref name="second"/>.
        /// </summary>
        internal static HashSet<string> BuildNormalizedSet(string[] first, string[] second = null)
        {
            if (first == null)
                throw new ArgumentNullException(nameof(first));

            var set = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < first.Length; i++)
                set.Add(NormalizeFieldName(first[i]));
            if (second != null)
            {
                for (int i = 0; i < second.Length; i++)
                    set.Add(NormalizeFieldName(second[i]));
            }

            return set;
        }
    }
}
