using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;
using TurboHTTP.JSON.Lite;

namespace TurboHTTP.JSON
{
    /// <summary>
    /// Builds the bounded, redacted body copy the JSON helpers put on the <see cref="UHttpException"/>
    /// they throw for a non-2xx response (<see cref="UHttpError.ResponseBody"/>, #1227).
    /// </summary>
    /// <remarks>
    /// Redaction follows the HTTP Monitor's body policy (<c>MonitorBodyRedaction</c> in
    /// TurboHTTP.Observability, which this module may not reference): a JSON field or a form field whose
    /// name matches a default credential name (ignoring case and the separators <c>_</c>, <c>-</c>,
    /// <c>.</c> and spaces) has its whole value replaced by <see cref="Placeholder"/>; text keeps its
    /// content but every embedded URL has its query values and user-info redacted. Fails closed: a body
    /// that is larger than <see cref="MaxRedactedInputBytes"/>, is not strict UTF-8, still carries a
    /// content coding, is declared JSON or form but does not parse, nests deeper than the JSON reader's
    /// limit, or has any other media type becomes <see cref="Placeholder"/> as a whole. The result is
    /// cut to <see cref="MaxResponseBodyChars"/> characters. Pure functions, safe on any thread.
    /// </remarks>
    internal static class JsonErrorBody
    {
        /// <summary>Most characters of redacted body text kept on the error (before the truncation marker).</summary>
        internal const int MaxResponseBodyChars = 4096;

        /// <summary>Largest body that is decoded and redacted; a larger one becomes <see cref="Placeholder"/>.</summary>
        internal const int MaxRedactedInputBytes = 64 * 1024;

        internal const string Placeholder = UrlRedaction.Placeholder;

        internal const string TruncationMarker = "...[truncated]";

        // Same list as MonitorBodyRedaction.DefaultJsonFieldNames (a test pins the parity).
        internal static readonly string[] DefaultJsonFieldNames =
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

        // Same list as MonitorBodyRedaction.DefaultQueryParameterNames (a test pins the parity).
        internal static readonly string[] DefaultQueryParameterNames =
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
            "X-Amz-Signature",
            "X-Amz-Credential",
            "X-Amz-Security-Token",
            "X-Goog-Signature",
            "X-Goog-Credential"
        };

        private static readonly HashSet<string> NormalizedJsonFields = BuildNormalizedSet(DefaultJsonFieldNames, null);

        private static readonly HashSet<string> NormalizedFormFields =
            BuildNormalizedSet(DefaultJsonFieldNames, DefaultQueryParameterNames);

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private enum BodyKind
        {
            Json,
            Form,
            Text,
            Other
        }

        /// <summary>
        /// Throws the <see cref="UHttpException"/> the JSON helpers report for <paramref name="response"/>
        /// when it is not a success: its transport error unchanged, or an <see cref="UHttpErrorType.HttpError"/>
        /// with the message of <see cref="UHttpResponse.EnsureSuccessStatusCode"/> plus the redacted body copy.
        /// </summary>
        internal static void EnsureSuccessStatusCode(UHttpResponse response)
        {
            if (response.IsError || response.IsSuccessStatusCode)
            {
                response.EnsureSuccessStatusCode();
                return;
            }

            var message = $"HTTP request failed with status {(int)response.StatusCode} {response.StatusCode}";
            throw new UHttpException(new UHttpError(
                UHttpErrorType.HttpError,
                message,
                response.StatusCode,
                CreateRedactedCopy(response.Body, response.Headers)));
        }

        /// <summary>
        /// The bounded, redacted text of <paramref name="body"/>, or null when it is empty.
        /// </summary>
        internal static string CreateRedactedCopy(ReadOnlySequence<byte> body, HttpHeaders headers)
        {
            if (body.IsEmpty)
                return null;

            return Truncate(Redact(body, headers));
        }

        private static string Redact(ReadOnlySequence<byte> body, HttpHeaders headers)
        {
            if (body.Length > MaxRedactedInputBytes)
                return Placeholder;

            if (HasContentCoding(headers))
                return Placeholder;

            string text;
            try
            {
                text = StrictUtf8.GetString(body.ToArray());
            }
            catch (ArgumentException)
            {
                // DecoderFallbackException: not UTF-8, so not text this copy can redact.
                return Placeholder;
            }

            switch (Classify(headers, text))
            {
                case BodyKind.Json:
                    return RedactJson(text);
                case BodyKind.Form:
                    return RedactForm(text);
                case BodyKind.Text:
                    // A text or XML label on a JSON-shaped body: sniff toward redaction.
                    return LooksLikeJson(text)
                        ? RedactJson(text)
                        : UrlRedaction.RedactUrlsInText(text, Placeholder);
                default:
                    return Placeholder;
            }
        }

        // Every Content-Encoding value counts (several header lines or a comma list); anything but
        // identity means the bytes are still coded and cannot be redacted.
        private static bool HasContentCoding(HttpHeaders headers)
        {
            var values = headers?.GetValues("Content-Encoding");
            if (values == null)
                return false;

            for (int i = 0; i < values.Count; i++)
            {
                var codings = values[i]?.Split(',');
                if (codings == null)
                    continue;

                for (int j = 0; j < codings.Length; j++)
                {
                    var coding = codings[j].Trim();
                    if (coding.Length != 0 && !string.Equals(coding, "identity", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        // Mirrors MonitorBodyRedaction.Classify: every Content-Type value is read (several header lines
        // or a comma list); more than one media type is ambiguous and fails closed.
        private static BodyKind Classify(HttpHeaders headers, string text)
        {
            var values = headers?.GetValues("Content-Type");
            string mediaType = null;
            var mediaTypes = 0;
            if (values != null)
            {
                for (int i = 0; i < values.Count; i++)
                {
                    var parts = values[i]?.Split(',');
                    if (parts == null)
                        continue;

                    for (int j = 0; j < parts.Length; j++)
                    {
                        var part = parts[j];
                        var semicolon = part.IndexOf(';');
                        var candidate = (semicolon >= 0 ? part.Substring(0, semicolon) : part).Trim();
                        if (candidate.Length == 0 || candidate.IndexOf('/') < 0)
                            continue; // empty, or a parameter value that contained a comma

                        mediaTypes++;
                        mediaType = candidate;
                    }
                }
            }

            if (mediaTypes == 0)
                return LooksLikeJson(text) ? BodyKind.Json : BodyKind.Text;

            if (mediaTypes > 1)
                return BodyKind.Other;

            if (string.Equals(mediaType, ContentTypes.Json, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mediaType, "text/json", StringComparison.OrdinalIgnoreCase) ||
                mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            {
                return BodyKind.Json;
            }

            if (string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                return BodyKind.Form;

            if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mediaType, "application/xml", StringComparison.OrdinalIgnoreCase) ||
                mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase))
            {
                return BodyKind.Text;
            }

            return BodyKind.Other;
        }

        private static bool LooksLikeJson(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '﻿')
                    continue;

                return c == '{' || c == '[';
            }

            return false;
        }

        private static string RedactJson(string text)
        {
            try
            {
                var root = new JsonReader(text).Parse();
                return new JsonWriter().Write(RedactJsonValue(root));
            }
            catch (Exception ex) when (ex is JsonParseException || ex is JsonSerializationException ||
                                       ex is NotSupportedException)
            {
                return Placeholder;
            }
        }

        private static object RedactJsonValue(object value)
        {
            if (value is Dictionary<string, object> obj)
            {
                var redacted = new Dictionary<string, object>(obj.Count, StringComparer.Ordinal);
                foreach (var kvp in obj)
                {
                    redacted[kvp.Key] = IsSensitive(kvp.Key, NormalizedJsonFields)
                        ? Placeholder
                        : RedactJsonValue(kvp.Value);
                }

                return redacted;
            }

            if (value is List<object> list)
            {
                for (int i = 0; i < list.Count; i++)
                    list[i] = RedactJsonValue(list[i]);
                return list;
            }

            return value;
        }

        private static string RedactForm(string text)
        {
            var builder = new StringBuilder(text.Length);
            var start = 0;
            while (start <= text.Length)
            {
                var end = text.IndexOf('&', start);
                if (end < 0)
                    end = text.Length;

                var pair = text.Substring(start, end - start);
                var equals = pair.IndexOf('=');
                if (equals < 0)
                {
                    builder.Append(pair);
                }
                else
                {
                    string name;
                    try
                    {
                        name = Uri.UnescapeDataString(pair.Substring(0, equals).Replace('+', ' '));
                    }
                    catch (UriFormatException)
                    {
                        return Placeholder;
                    }

                    builder.Append(pair, 0, equals + 1);
                    builder.Append(IsSensitive(name, NormalizedFormFields) ? Placeholder : pair.Substring(equals + 1));
                }

                if (end < text.Length)
                    builder.Append('&');
                start = end + 1;
            }

            return builder.ToString();
        }

        private static string Truncate(string text)
        {
            if (text == null || text.Length <= MaxResponseBodyChars)
                return text;

            var cut = MaxResponseBodyChars;
            if (char.IsHighSurrogate(text[cut - 1]))
                cut--;

            return text.Substring(0, cut) + TruncationMarker;
        }

        private static bool IsSensitive(string name, HashSet<string> normalizedNames)
        {
            return !string.IsNullOrWhiteSpace(name) && normalizedNames.Contains(NormalizeFieldName(name));
        }

        private static HashSet<string> BuildNormalizedSet(string[] first, string[] second)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in first)
                set.Add(NormalizeFieldName(name));
            if (second != null)
            {
                foreach (var name in second)
                    set.Add(NormalizeFieldName(name));
            }

            return set;
        }

        private static string NormalizeFieldName(string name)
        {
            var builder = new StringBuilder(name.Length);
            foreach (var c in name)
            {
                if (c == '_' || c == '-' || c == '.' || c == ' ')
                    continue;
                builder.Append(char.ToLowerInvariant(c));
            }

            return builder.ToString();
        }
    }
}
