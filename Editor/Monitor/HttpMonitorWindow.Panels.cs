using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TurboHTTP.Observability;
using UnityEditor;
using UnityEngine;

namespace TurboHTTP.Editor
{
    public partial class HttpMonitorWindow
    {
        // Raw tab text cache, keyed by the event, the mask toggle and the capture policy (#1010).
        private string _rawText;
        private HttpMonitorEvent _rawTextEvent;
        private bool _rawTextMasked;
        private RedactionPolicy _rawTextPolicy;

        internal HttpMonitorEvent SelectedEvent
        {
            get => _selectedEvent;
            set => _selectedEvent = value;
        }

        internal bool HasCachedRawText => _rawText != null;

        internal bool MaskConfidentialHeaders
        {
            get => _maskConfidentialHeaders;
            set => _maskConfidentialHeaders = value;
        }

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            {
                if (GUILayout.Button("Clear", EditorStyles.toolbarButton, GUILayout.Width(64f)))
                {
                    MonitorInterceptor.ClearHistory();
                    _selectedEvent = null;
                    _historyDirty = true;
                    _filterDirty = true;
                }

                GUILayout.Space(6f);
                var newMaskValue = GUILayout.Toggle(
                    _maskConfidentialHeaders,
                    MaskToggleContent,
                    EditorStyles.toolbarButton,
                    GUILayout.Width(180f));
                if (newMaskValue != _maskConfidentialHeaders)
                {
                    _maskConfidentialHeaders = newMaskValue;
                }

                GUILayout.Space(8f);
                GUILayout.Label("URL", GUILayout.Width(24f));
                var newFilterUrl = GUILayout.TextField(_filterUrl, EditorStyles.toolbarTextField, GUILayout.Width(230f));
                if (!string.Equals(newFilterUrl, _filterUrl, StringComparison.Ordinal))
                {
                    _filterUrl = newFilterUrl;
                    _filterDirty = true;
                }

                GUILayout.Space(4f);
                GUILayout.Label("Method", GUILayout.Width(46f));
                var newFilterMethod = GUILayout.TextField(_filterMethod, EditorStyles.toolbarTextField, GUILayout.Width(74f));
                if (!string.Equals(newFilterMethod, _filterMethod, StringComparison.Ordinal))
                {
                    _filterMethod = newFilterMethod;
                    _filterDirty = true;
                }

                GUILayout.Space(4f);
                GUILayout.Label("Status", GUILayout.Width(40f));
                var newFilterStatus = GUILayout.TextField(_filterStatus, EditorStyles.toolbarTextField, GUILayout.Width(56f));
                if (!string.Equals(newFilterStatus, _filterStatus, StringComparison.Ordinal))
                {
                    _filterStatus = newFilterStatus;
                    _filterDirty = true;
                }

                GUILayout.FlexibleSpace();
                GUILayout.Label(
                    $"Shown {_filteredCache.Count}/{_historyCache.Count}",
                    EditorStyles.miniLabel,
                    GUILayout.Width(120f));
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawRequestList()
        {
            var listWidth = Mathf.Max(340f, position.width * 0.42f);

            EditorGUILayout.BeginVertical(GUILayout.Width(listWidth));
            {
                EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
                GUILayout.Label("Method", GUILayout.Width(62f));
                GUILayout.Label("URL", GUILayout.ExpandWidth(true));
                GUILayout.Label("Status", GUILayout.Width(48f));
                GUILayout.Label("Time", GUILayout.Width(54f));
                EditorGUILayout.EndHorizontal();

                _requestListScroll = EditorGUILayout.BeginScrollView(_requestListScroll);
                {
                    // Virtualized: only rows inside the viewport are drawn; spacers stand in for the rest,
                    // so a full history (thousands of entries) costs O(visible rows) per repaint.
                    // The row window is computed on the Layout pass only and reused by the events after it:
                    // a scrollbar drag moves the scroll position inside MouseDrag, and a recomputed window
                    // would emit a different number of layout entries than Layout created. Both spacers are
                    // always emitted (height 0 allowed) for the same reason.
                    if (Event.current.type == EventType.Layout)
                    {
                        _requestListCount = _filteredCache.Count;
                        _requestListFirst = Mathf.Clamp(
                            Mathf.FloorToInt(_requestListScroll.y / RequestRowHeight), 0, _requestListCount);
                        var visible = Mathf.CeilToInt(Mathf.Max(position.height, RequestRowHeight) / RequestRowHeight) + 2;
                        _requestListLast = Mathf.Min(_requestListCount, _requestListFirst + visible);
                    }

                    GUILayout.Space(_requestListFirst * RequestRowHeight);

                    for (int i = _requestListFirst; i < _requestListLast; i++)
                    {
                        // The cache may shrink between Layout and Repaint; a null row keeps the entry count.
                        DrawRequestRow(i < _filteredCache.Count ? _filteredCache[i] : null);
                    }

                    GUILayout.Space((_requestListCount - _requestListLast) * RequestRowHeight);
                }
                EditorGUILayout.EndScrollView();
            }
            EditorGUILayout.EndVertical();
        }

        private void DrawRequestRow(HttpMonitorEvent evt)
        {
            // Fixed-height rect (no style margins) so the virtualized row stride is exact.
            var rowRect = GUILayoutUtility.GetRect(0f, RequestRowHeight, GUILayout.ExpandWidth(true));
            if (evt == null)
            {
                return;
            }

            var isSelected = _selectedEvent != null
                && string.Equals(_selectedEvent.Id, evt.Id, StringComparison.Ordinal);
            var originalBg = GUI.backgroundColor;
            if (isSelected)
            {
                GUI.backgroundColor = new Color(0.25f, 0.45f, 0.75f, 0.45f);
            }

            GUI.Box(rowRect, GUIContent.none);
            GUI.backgroundColor = originalBg;

            const float methodWidth = 62f;
            const float statusWidth = 48f;
            const float timeWidth = 54f;
            var x = rowRect.x + 4f;
            var urlWidth = Mathf.Max(0f, rowRect.width - methodWidth - statusWidth - timeWidth - 8f);

            var originalColor = GUI.color;
            GUI.color = GetMethodColor(evt.Method);
            GUI.Label(new Rect(x, rowRect.y, methodWidth, rowRect.height), evt.Method ?? string.Empty);
            GUI.color = originalColor;
            x += methodWidth;

            var url = evt.Url ?? string.Empty;
            var urlLabel = url.Length > 72 ? url.Substring(0, 69) + "..." : url;
            GUI.Label(new Rect(x, rowRect.y, urlWidth, rowRect.height), urlLabel);
            x += urlWidth;

            GUI.color = GetStatusColor(evt.StatusCode);
            GUI.Label(
                new Rect(x, rowRect.y, statusWidth, rowRect.height),
                evt.StatusCode > 0
                    ? evt.StatusCode.ToString(CultureInfo.InvariantCulture)
                    : "-");
            GUI.color = originalColor;
            x += statusWidth;

            GUI.Label(
                new Rect(x, rowRect.y, timeWidth, rowRect.height),
                $"{evt.ElapsedTime.TotalMilliseconds:F0}ms");

            if (Event.current.type == EventType.MouseDown && rowRect.Contains(Event.current.mousePosition))
            {
                _selectedEvent = evt;
                _selectedTab = 0;
                Event.current.Use();
                Repaint();
            }
        }

        private void DrawDetailsPanel()
        {
            // Every path closes the group it opened (#1010): an early return used to skip EndVertical when
            // nothing was selected, leaving OnGUI's horizontal group unbalanced.
            EditorGUILayout.BeginVertical();
            if (_selectedEvent == null)
            {
                ClearRawTextCache();
                EditorGUILayout.HelpBox("Select a request to view details.", MessageType.Info);
            }
            else
            {
                DrawSelectedEventDetails();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSelectedEventDetails()
        {
            _selectedTab = GUILayout.Toolbar(_selectedTab, _tabNames);

            _detailsScroll = EditorGUILayout.BeginScrollView(_detailsScroll);
            {
                switch (_selectedTab)
                {
                    case 0:
                        DrawRequestTab();
                        break;
                    case 1:
                        DrawResponseTab();
                        break;
                    case 2:
                        DrawTimelineTab();
                        break;
                    case 3:
                        DrawRawTab();
                        break;
                }
            }
            EditorGUILayout.EndScrollView();

            EditorGUILayout.BeginHorizontal();
            {
                if (GUILayout.Button("Copy URL", GUILayout.Width(100f)))
                {
                    EditorGUIUtility.systemCopyBuffer = _selectedEvent.Url ?? string.Empty;
                }

                if (GUILayout.Button("Replay", GUILayout.Width(100f)))
                {
                    ReplayEvent(_selectedEvent);
                }

                if (GUILayout.Button("Export", GUILayout.Width(100f)))
                {
                    ExportEvent(_selectedEvent);
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawRequestTab()
        {
            EditorGUILayout.LabelField("Request", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            EditorGUILayout.LabelField("Method", _selectedEvent.Method ?? string.Empty);
            EditorGUILayout.LabelField("URL", _selectedEvent.Url ?? string.Empty);
            DrawBodyMeta(
                _selectedEvent.OriginalRequestBodySize,
                _selectedEvent.RequestBody.Length,
                _selectedEvent.IsRequestBodyTruncated,
                _selectedEvent.IsRequestBodyBinary);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Headers", EditorStyles.boldLabel);
            DrawHeaders(_selectedEvent.RequestHeaders);

            if (!_selectedEvent.RequestBody.IsEmpty)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Body", EditorStyles.boldLabel);
                EditorGUILayout.TextArea(_selectedEvent.GetRequestBodyAsString(), GUILayout.MinHeight(120f));
            }
        }

        private void DrawResponseTab()
        {
            EditorGUILayout.LabelField("Response", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            var statusLabel = _selectedEvent.StatusCode > 0
                ? $"{_selectedEvent.StatusCode} {_selectedEvent.StatusText}"
                : "No response";
            EditorGUILayout.LabelField("Status", statusLabel);
            EditorGUILayout.LabelField("Elapsed", $"{_selectedEvent.ElapsedTime.TotalMilliseconds:F2}ms");
            EditorGUILayout.LabelField("Failure Kind", _selectedEvent.FailureKind.ToString());
            if (_selectedEvent.ErrorType.HasValue)
            {
                EditorGUILayout.LabelField("Error Type", _selectedEvent.ErrorType.Value.ToString());
            }

            DrawBodyMeta(
                _selectedEvent.OriginalResponseBodySize,
                _selectedEvent.ResponseBody.Length,
                _selectedEvent.IsResponseBodyTruncated,
                _selectedEvent.IsResponseBodyBinary);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Headers", EditorStyles.boldLabel);
            DrawHeaders(_selectedEvent.ResponseHeaders);

            if (!_selectedEvent.ResponseBody.IsEmpty)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Body", EditorStyles.boldLabel);
                EditorGUILayout.TextArea(_selectedEvent.GetResponseBodyAsString(), GUILayout.MinHeight(180f));
            }

            if (!string.IsNullOrEmpty(_selectedEvent.Error))
            {
                EditorGUILayout.Space();
                EditorGUILayout.HelpBox(_selectedEvent.Error, MessageType.Error);
            }
        }

        private void DrawTimelineTab()
        {
            EditorGUILayout.LabelField("Timeline", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            var timeline = _selectedEvent.Timeline;
            if (timeline == null || timeline.Count == 0)
            {
                EditorGUILayout.LabelField("<none>");
            }
            else
            {
                for (int i = 0; i < timeline.Count; i++)
                {
                    var evt = timeline[i];
                    if (evt == null)
                    {
                        continue;
                    }

                    EditorGUILayout.LabelField(
                        $"{evt.Timestamp.TotalMilliseconds,8:F2} ms   {evt.Name}");

                    if (evt.Data == null || evt.Data.Count == 0)
                    {
                        continue;
                    }

                    EditorGUI.indentLevel++;
                    foreach (var pair in evt.Data)
                    {
                        EditorGUILayout.LabelField(pair.Key, pair.Value);
                    }
                    EditorGUI.indentLevel--;
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Total", $"{_selectedEvent.ElapsedTime.TotalMilliseconds:F2}ms");
        }

        private void DrawRawTab()
        {
            EditorGUILayout.TextArea(GetRawText(), GUILayout.ExpandHeight(true));
        }

        /// <summary>
        /// Raw tab text of the selected event, built once per selection (and mask setting or capture policy)
        /// instead of on every OnGUI event (#1010).
        /// </summary>
        internal string GetRawText()
        {
            var evt = _selectedEvent;
            if (evt == null)
            {
                ClearRawTextCache();
                return string.Empty;
            }

            var policy = MonitorInterceptor.RedactionPolicy;
            if (_rawText == null
                || !ReferenceEquals(_rawTextEvent, evt)
                || _rawTextMasked != _maskConfidentialHeaders
                || !ReferenceEquals(_rawTextPolicy, policy))
            {
                _rawText = BuildRawText(evt);
                _rawTextEvent = evt;
                _rawTextMasked = _maskConfidentialHeaders;
                _rawTextPolicy = policy;
            }

            return _rawText;
        }

        private void ClearRawTextCache()
        {
            _rawText = null;
            _rawTextEvent = null;
            _rawTextPolicy = null;
        }

        private string BuildRawText(HttpMonitorEvent selectedEvent)
        {
            var raw = new StringBuilder(4096);

            // Request line (approximate HTTP/1.1 wire format)
            raw.Append(selectedEvent.Method);
            raw.Append(' ');
            var url = selectedEvent.Url ?? "/";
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

            AppendRawHeaders(raw, selectedEvent.RequestHeaders);
            raw.AppendLine();
            var requestBody = selectedEvent.GetRequestBodyAsString();
            if (!string.IsNullOrEmpty(requestBody))
            {
                raw.AppendLine(requestBody);
            }
            raw.AppendLine();

            // Response status line
            raw.Append("HTTP/1.1 ");
            raw.Append(selectedEvent.StatusCode);
            raw.Append(' ');
            raw.AppendLine(selectedEvent.StatusText);
            AppendRawHeaders(raw, selectedEvent.ResponseHeaders);
            raw.AppendLine();
            var responseBody = selectedEvent.GetResponseBodyAsString();
            if (!string.IsNullOrEmpty(responseBody))
            {
                raw.AppendLine(responseBody);
            }

            if (!string.IsNullOrEmpty(selectedEvent.Error))
            {
                raw.AppendLine();
                raw.AppendLine("--- Error ---");
                raw.AppendLine(selectedEvent.Error);
            }

            return raw.ToString();
        }

        private void AppendRawHeaders(StringBuilder builder, IReadOnlyDictionary<string, string> headers)
        {
            if (headers == null || headers.Count == 0)
            {
                return;
            }

            foreach (var pair in GetSortedHeaders(headers))
            {
                builder.Append(pair.Key);
                builder.Append(": ");
                builder.AppendLine(FormatHeaderValue(pair.Key, pair.Value));
            }
        }

        private void DrawBodyMeta(
            int originalSize,
            int capturedSize,
            bool truncated,
            bool binary)
        {
            var label = $"{capturedSize}/{Math.Max(0, originalSize)} bytes";
            if (binary)
            {
                label += " (binary)";
            }

            if (truncated)
            {
                label += " - preview/truncated";
            }

            EditorGUILayout.LabelField("Captured", label);
        }

        private void DrawHeaders(IReadOnlyDictionary<string, string> headers)
        {
            if (headers == null || headers.Count == 0)
            {
                EditorGUILayout.LabelField("<none>");
                return;
            }

            foreach (var pair in GetSortedHeaders(headers))
            {
                EditorGUILayout.LabelField(pair.Key, FormatHeaderValue(pair.Key, pair.Value));
            }
        }

        private static IEnumerable<KeyValuePair<string, string>> GetSortedHeaders(
            IReadOnlyDictionary<string, string> headers)
        {
            var entries = new List<KeyValuePair<string, string>>(headers.Count);
            foreach (var pair in headers)
            {
                entries.Add(pair);
            }

            entries.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            return entries;
        }

        private static readonly GUIContent MaskToggleContent = new GUIContent(
            "Mask Confidential Headers",
            "Mask displayed header values with the export policy (active redaction policy plus the default " +
            "sensitive headers and URL query values). Exports are always masked.");

        private string FormatHeaderValue(string key, string value)
        {
            // Same policy as Export: the active capture policy plus the default sensitive headers (#1009).
            return _maskConfidentialHeaders
                ? ResolveExportPolicy(MonitorInterceptor.RedactionPolicy).RedactHeaderValue(key, value ?? string.Empty)
                : value ?? string.Empty;
        }

        private static Color GetMethodColor(string method)
        {
            switch (method)
            {
                case "GET":
                    return new Color(0.3f, 0.75f, 0.35f);
                case "POST":
                    return new Color(0.3f, 0.55f, 0.9f);
                case "PUT":
                    return new Color(0.9f, 0.75f, 0.2f);
                case "DELETE":
                    return new Color(0.9f, 0.3f, 0.3f);
                default:
                    return Color.white;
            }
        }

        private static Color GetStatusColor(int statusCode)
        {
            if (statusCode >= 200 && statusCode < 300)
            {
                return new Color(0.3f, 0.8f, 0.35f);
            }

            if (statusCode >= 300 && statusCode < 400)
            {
                return new Color(0.35f, 0.72f, 0.92f);
            }

            if (statusCode >= 400 && statusCode < 500)
            {
                return new Color(0.95f, 0.74f, 0.2f);
            }

            if (statusCode >= 500)
            {
                return new Color(0.92f, 0.35f, 0.3f);
            }

            return Color.white;
        }
    }
}
