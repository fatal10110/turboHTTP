using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using TurboHTTP.Observability;

namespace TurboHTTP.Editor
{
    // Texts the window draws, built once instead of on every OnGUI event (#1010, #1011). OnGUI runs for each
    // Layout, Repaint, mouse and key event, and a captured body can be megabytes. Main thread only.
    public partial class HttpMonitorWindow
    {
        /// <summary>
        /// Longest text given to one text area. IMGUI draws about 16k characters per control (one mesh of at
        /// most 65535 vertices, four per character), so a longer text costs memory and is never shown.
        /// </summary>
        internal const int MaxDisplayedChars = 16000;

        /// <summary>Longest body part of the Raw tab, so a long request body does not hide the response.</summary>
        internal const int MaxRawBodyChars = 6000;

        private readonly ConditionalWeakTable<HttpMonitorEvent, RequestRowLabels> _rowLabelsByEvent =
            new ConditionalWeakTable<HttpMonitorEvent, RequestRowLabels>();

        private DetailsCache _details;

        /// <summary>A text as drawn: at most <see cref="MaxDisplayedChars"/> characters, with its notice line.</summary>
        internal sealed class DisplayText
        {
            public DisplayText(string text, bool isCapped)
            {
                Text = text;
                IsCapped = isCapped;
                Notice = isCapped
                    ? "Shortened for display. The copy button copies the captured text, redacted like an export."
                    : "All captured text is shown.";
            }

            public string Text { get; }
            public bool IsCapped { get; }
            public string Notice { get; }
        }

        /// <summary>Texts of one request list row.</summary>
        internal sealed class RequestRowLabels
        {
            public RequestRowLabels(string url, string status, string time)
            {
                Url = url;
                Status = status;
                Time = time;
            }

            public string Url { get; }
            public string Status { get; }
            public string Time { get; }
        }

        /// <summary>Texts of the selected event; each one is built when its tab is first drawn.</summary>
        private sealed class DetailsCache
        {
            public DetailsCache(HttpMonitorEvent evt, bool masked, RedactionPolicy policy)
            {
                Event = evt;
                Masked = masked;
                Policy = policy;
            }

            public HttpMonitorEvent Event { get; }
            public bool Masked { get; }
            public RedactionPolicy Policy { get; }

            public DisplayText RequestBody;
            public DisplayText ResponseBody;
            public DisplayText Raw;
            public KeyValuePair<string, string>[] RequestHeaders;
            public KeyValuePair<string, string>[] ResponseHeaders;
        }

        internal HttpMonitorEvent SelectedEvent
        {
            get => _selectedEvent;
            set => _selectedEvent = value;
        }

        internal bool MaskConfidentialHeaders
        {
            get => _maskConfidentialHeaders;
            set => _maskConfidentialHeaders = value;
        }

        internal int SelectedTab
        {
            get => _selectedTab;
            set => _selectedTab = value;
        }

        internal bool HasCachedRawText => _details?.Raw != null;

        internal bool HasCachedResponseBody => _details?.ResponseBody != null;

        internal IReadOnlyList<RequestRowLabels> FilteredRowLabels => _filteredRowLabels;

        /// <summary>Raw tab text of the selected event as displayed; empty when nothing is selected.</summary>
        internal string GetRawText()
        {
            if (_selectedEvent == null)
            {
                ClearDetailsCache();
                return string.Empty;
            }

            return GetRawDisplay().Text;
        }

        // The members below need a selected event.

        internal DisplayText GetRequestBodyDisplay()
        {
            var details = GetDetails();
            if (details.RequestBody == null)
            {
                var text = details.Event.GetRequestBodyPreview(MaxDisplayedChars, out var isCapped);
                details.RequestBody = new DisplayText(text, isCapped);
            }

            return details.RequestBody;
        }

        internal DisplayText GetResponseBodyDisplay()
        {
            var details = GetDetails();
            if (details.ResponseBody == null)
            {
                var text = details.Event.GetResponseBodyPreview(MaxDisplayedChars, out var isCapped);
                details.ResponseBody = new DisplayText(text, isCapped);
            }

            return details.ResponseBody;
        }

        internal DisplayText GetRawDisplay()
        {
            var details = GetDetails();
            return details.Raw ??= BuildRawDisplay(details);
        }

        internal KeyValuePair<string, string>[] GetRequestHeaderRows()
        {
            var details = GetDetails();
            return details.RequestHeaders ??= BuildHeaderRows(details.Event.RequestHeaders, DisplayHeaderPolicy(details));
        }

        internal KeyValuePair<string, string>[] GetResponseHeaderRows()
        {
            var details = GetDetails();
            return details.ResponseHeaders ??= BuildHeaderRows(details.Event.ResponseHeaders, DisplayHeaderPolicy(details));
        }

        // Clipboard text leaves the window, so it is redacted like an export: by the export policy whatever the
        // mask toggle, and with sensitive body fields replaced whatever the capture policy was (#1009, #1058).
        // Built on click and not cached.

        internal string GetFullRequestBodyForCopy()
        {
            return _selectedEvent.GetRedactedRequestBodyAsString();
        }

        internal string GetFullResponseBodyForCopy()
        {
            return _selectedEvent.GetRedactedResponseBodyAsString();
        }

        internal string GetFullRawTextForCopy()
        {
            var evt = _selectedEvent;
            var policy = ResolveExportPolicy(MonitorInterceptor.RedactionPolicy);
            return BuildRawText(
                evt,
                policy.RedactUrl(evt.Url),
                BuildHeaderRows(evt.RequestHeaders, policy),
                evt.GetRedactedRequestBodyAsString(),
                BuildHeaderRows(evt.ResponseHeaders, policy),
                evt.GetRedactedResponseBodyAsString(),
                policy.RedactText(evt.Error));
        }

        private DetailsCache GetDetails()
        {
            var policy = MonitorInterceptor.RedactionPolicy;
            if (_details == null
                || !ReferenceEquals(_details.Event, _selectedEvent)
                || _details.Masked != _maskConfidentialHeaders
                || !ReferenceEquals(_details.Policy, policy))
            {
                _details = new DetailsCache(_selectedEvent, _maskConfidentialHeaders, policy);
            }

            return _details;
        }

        private void ClearDetailsCache()
        {
            _details = null;
        }

        // Masked display uses the same policy as Export: the active capture policy plus the default sensitive
        // headers (#1009). Null: header values as captured.
        private static RedactionPolicy DisplayHeaderPolicy(DetailsCache details)
        {
            return details.Masked ? ResolveExportPolicy(details.Policy) : null;
        }

        private DisplayText BuildRawDisplay(DetailsCache details)
        {
            var evt = details.Event;
            var text = BuildRawText(
                evt,
                evt.Url,
                GetRequestHeaderRows(),
                CapRawBody(evt.GetRequestBodyPreview(MaxRawBodyChars, out var requestCapped), requestCapped),
                GetResponseHeaderRows(),
                CapRawBody(evt.GetResponseBodyPreview(MaxRawBodyChars, out var responseCapped), responseCapped),
                evt.Error);
            text = HttpMonitorEvent.CapText(text, MaxDisplayedChars, out var textCapped);
            return new DisplayText(text, requestCapped || responseCapped || textCapped);
        }

        private static string CapRawBody(string body, bool isCapped)
        {
            return isCapped ? body + "\n<Display limit: rest of the body not shown>" : body;
        }

        private static string BuildRawText(
            HttpMonitorEvent evt,
            string url,
            KeyValuePair<string, string>[] requestHeaders,
            string requestBody,
            KeyValuePair<string, string>[] responseHeaders,
            string responseBody,
            string error)
        {
            var raw = new StringBuilder(4096);

            // Request line (approximate HTTP/1.1 wire format)
            raw.Append(evt.Method);
            raw.Append(' ');
            url ??= "/";
            if (Uri.TryCreate(url, UriKind.Absolute, out var parsed))
                raw.Append(parsed.PathAndQuery);
            else
                raw.Append(url);
            raw.AppendLine(" HTTP/1.1");

            // Host header
            if (parsed != null)
            {
                raw.Append("Host: ");
                raw.AppendLine(parsed.Authority);
            }

            AppendRawHeaders(raw, requestHeaders);
            raw.AppendLine();
            if (!string.IsNullOrEmpty(requestBody))
            {
                raw.AppendLine(requestBody);
            }
            raw.AppendLine();

            // Response status line
            raw.Append("HTTP/1.1 ");
            raw.Append(evt.StatusCode);
            raw.Append(' ');
            raw.AppendLine(evt.StatusText);
            AppendRawHeaders(raw, responseHeaders);
            raw.AppendLine();
            if (!string.IsNullOrEmpty(responseBody))
            {
                raw.AppendLine(responseBody);
            }

            if (!string.IsNullOrEmpty(error))
            {
                raw.AppendLine();
                raw.AppendLine("--- Error ---");
                raw.AppendLine(error);
            }

            return raw.ToString();
        }

        private static void AppendRawHeaders(StringBuilder builder, KeyValuePair<string, string>[] headers)
        {
            for (int i = 0; i < headers.Length; i++)
            {
                builder.Append(headers[i].Key);
                builder.Append(": ");
                builder.AppendLine(headers[i].Value);
            }
        }

        private static KeyValuePair<string, string>[] BuildHeaderRows(
            IReadOnlyDictionary<string, string> headers,
            RedactionPolicy policy)
        {
            if (headers == null || headers.Count == 0)
            {
                return Array.Empty<KeyValuePair<string, string>>();
            }

            var rows = new List<KeyValuePair<string, string>>(headers.Count);
            foreach (var pair in GetSortedHeaders(headers))
            {
                var value = pair.Value ?? string.Empty;
                rows.Add(new KeyValuePair<string, string>(
                    pair.Key,
                    policy != null ? policy.RedactHeaderValue(pair.Key, value) : value));
            }

            return rows.ToArray();
        }

        // Looked up per event when the filtered cache is rebuilt: events are immutable, so a rebuild during a
        // capture burst (up to 10 per second over the whole history) formats only the new rows.
        private static RequestRowLabels CreateRowLabels(HttpMonitorEvent evt)
        {
            var url = evt.Url ?? string.Empty;
            return new RequestRowLabels(
                url.Length > 72 ? url.Substring(0, 69) + "..." : url,
                evt.StatusCode > 0 ? evt.StatusCode.ToString(CultureInfo.InvariantCulture) : "-",
                $"{evt.ElapsedTime.TotalMilliseconds:F0}ms");
        }
    }
}
