using System;
using System.Collections.Generic;
using TurboHTTP.Observability;
using UnityEditor;
using UnityEngine;

namespace TurboHTTP.Editor
{
    public partial class HttpMonitorWindow
    {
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
                        var inRange = i < _filteredCache.Count;
                        DrawRequestRow(inRange ? _filteredCache[i] : null, inRange ? _filteredRowLabels[i] : null);
                    }

                    GUILayout.Space((_requestListCount - _requestListLast) * RequestRowHeight);
                }
                EditorGUILayout.EndScrollView();
            }
            EditorGUILayout.EndVertical();
        }

        private void DrawRequestRow(HttpMonitorEvent evt, RequestRowLabels labels)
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

            GUI.Label(new Rect(x, rowRect.y, urlWidth, rowRect.height), labels.Url);
            x += urlWidth;

            GUI.color = GetStatusColor(evt.StatusCode);
            GUI.Label(new Rect(x, rowRect.y, statusWidth, rowRect.height), labels.Status);
            GUI.color = originalColor;
            x += statusWidth;

            GUI.Label(new Rect(x, rowRect.y, timeWidth, rowRect.height), labels.Time);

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
                ClearDetailsCache();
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
            DrawHeaders(GetRequestHeaderRows());

            if (!_selectedEvent.RequestBody.IsEmpty)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Body", EditorStyles.boldLabel);
                var body = GetRequestBodyDisplay();
                if (DrawDisplayNotice(body, "Copy full body"))
                {
                    EditorGUIUtility.systemCopyBuffer = GetFullRequestBodyForCopy();
                }

                EditorGUILayout.TextArea(body.Text, GUILayout.MinHeight(120f));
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
            DrawHeaders(GetResponseHeaderRows());

            if (!_selectedEvent.ResponseBody.IsEmpty)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Body", EditorStyles.boldLabel);
                var body = GetResponseBodyDisplay();
                if (DrawDisplayNotice(body, "Copy full body"))
                {
                    EditorGUIUtility.systemCopyBuffer = GetFullResponseBodyForCopy();
                }

                EditorGUILayout.TextArea(body.Text, GUILayout.MinHeight(180f));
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
            var raw = GetRawDisplay();
            if (DrawDisplayNotice(raw, "Copy full text"))
            {
                EditorGUIUtility.systemCopyBuffer = GetFullRawTextForCopy();
            }

            EditorGUILayout.TextArea(raw.Text, GUILayout.ExpandHeight(true));
        }

        // Always the same two controls, capped or not, so Layout and Repaint create the same entries.
        private static bool DrawDisplayNotice(DisplayText display, string copyLabel)
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label(display.Notice, EditorStyles.miniLabel);
            GUILayout.FlexibleSpace();
            var copy = GUILayout.Button(copyLabel, GUILayout.Width(110f));
            EditorGUILayout.EndHorizontal();
            return copy;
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

        private static void DrawHeaders(KeyValuePair<string, string>[] headers)
        {
            if (headers.Length == 0)
            {
                EditorGUILayout.LabelField("<none>");
                return;
            }

            for (int i = 0; i < headers.Length; i++)
            {
                EditorGUILayout.LabelField(headers[i].Key, headers[i].Value);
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
