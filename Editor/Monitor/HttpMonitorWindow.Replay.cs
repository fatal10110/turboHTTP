#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Observability;
using UnityEditor;
using UnityEngine;

namespace TurboHTTP.Editor
{
    public partial class HttpMonitorWindow
    {
        private static readonly HashSet<string> ReplaySkippedHeaders = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "Host",
            "Content-Length",
            "Transfer-Encoding",
            "Connection",
            "Proxy-Connection"
        };

        private async void ReplayEvent(HttpMonitorEvent evt)
        {
            try
            {
                await ReplayEventAsync(evt);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[TurboHTTP] Replay failed with unhandled exception: {ex}");
            }
        }

        private async Task ReplayEventAsync(HttpMonitorEvent evt)
        {
            if (!TryBuildReplayRequest(evt, out var request, out var warning, out var error))
            {
                Debug.LogError($"[TurboHTTP] Replay failed: {error}");
                return;
            }

            if (!string.IsNullOrEmpty(warning)
                && !EditorUtility.DisplayDialog(
                    "Replay HTTP Request",
                    warning + "\n\nContinue with replay?",
                    "Replay",
                    "Cancel"))
            {
                return;
            }

            try
            {
                using var client = new UHttpClient();
                using var response = await client.SendBufferedAsync(request);
                Debug.Log(
                    $"[TurboHTTP] Replay completed: {(int)response.StatusCode} {response.StatusCode} " +
                    $"for {request.Method} {request.Uri}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[TurboHTTP] Replay failed: {ex.Message}");
            }
        }

        internal static bool TryBuildReplayRequest(
            HttpMonitorEvent evt,
            out UHttpRequest request,
            out string warning,
            out string error)
        {
            request = null;
            warning = string.Empty;
            error = string.Empty;

            if (evt == null)
            {
                error = "No monitor event is selected.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(evt.Url)
                || !Uri.TryCreate(evt.Url, UriKind.Absolute, out var uri))
            {
                error = "Captured URL is missing or invalid.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(evt.Method)
                || !Enum.TryParse(evt.Method, ignoreCase: true, out HttpMethod method))
            {
                error = $"Unsupported HTTP method '{evt.Method ?? string.Empty}'.";
                return false;
            }

            var headers = new HttpHeaders();
            bool skippedTransportHeaders = false;
            bool skippedRedactedHeaders = false;
            if (evt.RequestHeaders != null)
            {
                foreach (var pair in evt.RequestHeaders)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key))
                    {
                        continue;
                    }

                    if (ReplaySkippedHeaders.Contains(pair.Key))
                    {
                        skippedTransportHeaders = true;
                        continue;
                    }

                    // Captured with redaction: never send the placeholder as a credential (a whole value, or a
                    // redacted URL inside Referer and the other URL-valued headers).
                    if (pair.Value != null
                        && pair.Value.IndexOf(RedactionPolicy.RedactedValue, StringComparison.Ordinal) >= 0)
                    {
                        skippedRedactedHeaders = true;
                        continue;
                    }

                    headers.Set(pair.Key, pair.Value ?? string.Empty);
                }
            }

            var body = evt.RequestBody.IsEmpty ? null : evt.RequestBody.ToArray();
            request = new UHttpRequest(method, uri, headers, body);

            warning = BuildReplayWarning(
                evt,
                skippedTransportHeaders,
                skippedRedactedHeaders,
                body == null || body.Length == 0,
                IsRedactedBody(body, evt.IsRequestBodyBinary));
            return true;
        }

        // #1058: capture-time body redaction writes the placeholder into sensitive JSON/form fields (form
        // values percent-encoded) or replaces the whole body with it when it fails closed.
        private static readonly string EncodedRedactedValue = Uri.EscapeDataString(RedactionPolicy.RedactedValue);

        private static bool IsRedactedBody(byte[] body, bool isBinary)
        {
            if (body == null || body.Length == 0 || isBinary)
                return false;

            var text = Encoding.UTF8.GetString(body);
            return text.IndexOf(RedactionPolicy.RedactedValue, StringComparison.Ordinal) >= 0
                || text.IndexOf(EncodedRedactedValue, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string BuildReplayWarning(
            HttpMonitorEvent evt,
            bool skippedTransportHeaders,
            bool skippedRedactedHeaders,
            bool bodyIsEmpty,
            bool bodyIsRedacted)
        {
            var warning = new StringBuilder();

            if (skippedRedactedHeaders
                || bodyIsRedacted
                || (evt.Url != null && evt.Url.IndexOf(RedactionPolicy.RedactedValue, StringComparison.Ordinal) >= 0))
            {
                AppendReplayWarning(
                    warning,
                    "This request was captured with redaction: redacted header values are omitted, and redacted " +
                    "URL values and request body fields are sent as the placeholder. Turn off \"Redact Captured " +
                    "Secrets\" in Preferences > TurboHTTP to capture replayable requests.");
            }

            if (evt.Method == "POST" || evt.Method == "PATCH" || evt.Method == "DELETE")
            {
                AppendReplayWarning(
                    warning,
                    $"{evt.Method} is not idempotent. Replaying may cause side effects (duplicate creation, data modification).");
            }

            if (evt.IsRequestBodyTruncated)
            {
                AppendReplayWarning(
                    warning,
                    "Captured request body is truncated. Replay will send only captured preview bytes.");
            }

            if (evt.IsRequestBodyBinary)
            {
                AppendReplayWarning(
                    warning,
                    "Captured request body is binary. Replay sends captured bytes exactly as stored.");
            }

            if (skippedTransportHeaders)
            {
                AppendReplayWarning(
                    warning,
                    "Transport-managed headers (for example Host/Content-Length) are omitted and regenerated.");
            }

            if (bodyIsEmpty && evt.OriginalRequestBodySize > 0)
            {
                AppendReplayWarning(
                    warning,
                    "Captured request body is empty even though original request had a body.");
            }

            return warning.ToString();
        }

        private static void AppendReplayWarning(StringBuilder builder, string line)
        {
            if (builder.Length > 0)
            {
                builder.Append('\n');
            }

            builder.Append("- ");
            builder.Append(line);
        }
    }
}
