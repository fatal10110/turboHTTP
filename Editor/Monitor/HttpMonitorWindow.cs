#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using TurboHTTP.Observability;
using UnityEditor;
using UnityEngine;

namespace TurboHTTP.Editor
{
    /// <summary>
    /// Editor window for browsing captured HTTP monitor events.
    /// </summary>
    public partial class HttpMonitorWindow : EditorWindow
    {
        private const double MinRepaintIntervalSeconds = 0.1d;

        private const float RequestRowHeight = 22f;

        /// <summary>
        /// Initial state of the "Mask Confidential Headers" toggle: when on, displayed header values are
        /// masked with the export policy (the active <see cref="MonitorInterceptor.RedactionPolicy"/> plus the
        /// default sensitive headers and URL query values), which matters when capture-time redaction is
        /// off. JSON exports are always masked, whatever the toggle.
        /// </summary>
        public static bool DefaultMaskConfidentialHeaders { get; set; }

        private readonly List<HttpMonitorEvent> _historyCache = new List<HttpMonitorEvent>(1024);
        private readonly List<HttpMonitorEvent> _filteredCache = new List<HttpMonitorEvent>(1024);

        // Row texts of _filteredCache, index for index; filled only by BuildFilteredCacheIfNeeded (#1011).
        private readonly List<RequestRowLabels> _filteredRowLabels = new List<RequestRowLabels>(1024);
        private readonly string[] _tabNames = { "Request", "Response", "Timeline", "Raw" };

        private Vector2 _requestListScroll;

        // Visible row window of the request list, computed on the Layout pass only (see DrawRequestList).
        private int _requestListFirst;
        private int _requestListLast;
        private int _requestListCount;
        private Vector2 _detailsScroll;
        private HttpMonitorEvent _selectedEvent;
        private string _filterUrl = string.Empty;
        private string _filterMethod = string.Empty;
        private string _filterStatus = string.Empty;
        private bool _maskConfidentialHeaders;
        private bool _historyDirty = true;
        private bool _filterDirty = true;
        private int _selectedTab;
        private int _pendingUiRefresh;
        private bool _deferredRepaintScheduled;
        private double _lastRepaintTime;
        private IDisposable _captureViewer;

        [MenuItem("Window/TurboHTTP/HTTP Monitor")]
        public static void ShowWindow()
        {
            var window = GetWindow<HttpMonitorWindow>("HTTP Monitor");
            window.minSize = new Vector2(900f, 420f);
        }

        private void OnEnable()
        {
            _maskConfidentialHeaders = DefaultMaskConfidentialHeaders;
            // Capture runs only while a Monitor window is open (unless "Capture While Closed" is set).
            _captureViewer?.Dispose();
            _captureViewer = MonitorInterceptor.AttachViewer();
            MonitorInterceptor.OnRequestCaptured += OnRequestCaptured;
            // Captures arrive on pool threads; the main-thread pump picks them up (#1013).
            EditorApplication.update -= PumpPendingCapture;
            EditorApplication.update += PumpPendingCapture;
            _historyDirty = true;
            _filterDirty = true;
            RefreshHistoryCacheIfDirty();
        }

        private void OnDisable()
        {
            MonitorInterceptor.OnRequestCaptured -= OnRequestCaptured;
            EditorApplication.update -= PumpPendingCapture;
            _captureViewer?.Dispose();
            _captureViewer = null;
            EditorApplication.update -= DeferredRepaint;
            _deferredRepaintScheduled = false;
            Interlocked.Exchange(ref _pendingUiRefresh, 0);
        }

        // Runs on the capturing thread (usually a pool thread). It only sets a flag: EditorApplication
        // delegates are plain static fields that are not safe to change off the main thread (#1013).
        private void OnRequestCaptured(HttpMonitorEvent _)
        {
            Interlocked.Exchange(ref _pendingUiRefresh, 1);
        }

        /// <summary>
        /// Main-thread pump (<see cref="EditorApplication.update"/>, subscribed in <c>OnEnable</c>): refreshes the
        /// window once per editor tick when captures arrived since the last tick.
        /// </summary>
        internal void PumpPendingCapture()
        {
            if (this == null)
            {
                EditorApplication.update -= PumpPendingCapture;
                return;
            }

            // Cheap read on idle ticks; the exchange claims the pending refresh.
            if (Volatile.Read(ref _pendingUiRefresh) == 0 || Interlocked.Exchange(ref _pendingUiRefresh, 0) == 0)
            {
                return;
            }

            _historyDirty = true;
            _filterDirty = true;
            ScheduleThrottledRepaint();
        }

        internal bool HasPendingUiRefresh => Volatile.Read(ref _pendingUiRefresh) != 0;

        internal bool IsHistoryDirty => _historyDirty;

        private void ScheduleThrottledRepaint()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now - _lastRepaintTime >= MinRepaintIntervalSeconds)
            {
                _lastRepaintTime = now;
                Repaint();
                return;
            }

            if (_deferredRepaintScheduled)
            {
                return;
            }

            _deferredRepaintScheduled = true;
            EditorApplication.update += DeferredRepaint;
        }

        private void DeferredRepaint()
        {
            if (this == null)
            {
                EditorApplication.update -= DeferredRepaint;
                _deferredRepaintScheduled = false;
                return;
            }

            var now = EditorApplication.timeSinceStartup;
            if (now - _lastRepaintTime < MinRepaintIntervalSeconds)
            {
                return;
            }

            EditorApplication.update -= DeferredRepaint;
            _deferredRepaintScheduled = false;
            _lastRepaintTime = now;
            Repaint();
        }

        private void OnGUI()
        {
            RefreshHistoryCacheIfDirty();
            BuildFilteredCacheIfNeeded();

            DrawToolbar();

            EditorGUILayout.BeginHorizontal();
            DrawRequestList();
            DrawDetailsPanel();
            EditorGUILayout.EndHorizontal();
        }

        internal void RefreshHistoryCacheIfDirty()
        {
            if (!_historyDirty)
            {
                return;
            }

            MonitorInterceptor.GetHistorySnapshot(_historyCache);
            _historyDirty = false;
            _filterDirty = true;

            if (_selectedEvent != null && !ContainsById(_historyCache, _selectedEvent.Id))
            {
                _selectedEvent = null;
            }
        }

        private static bool ContainsById(List<HttpMonitorEvent> events, string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }

            for (int i = 0; i < events.Count; i++)
            {
                var evt = events[i];
                if (evt != null && string.Equals(evt.Id, id, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        internal void BuildFilteredCacheIfNeeded()
        {
            if (!_filterDirty)
            {
                return;
            }

            _filteredCache.Clear();
            _filteredRowLabels.Clear();
            ConditionalWeakTable<HttpMonitorEvent, RequestRowLabels>.CreateValueCallback createLabels = CreateRowLabels;
            for (int i = _historyCache.Count - 1; i >= 0; i--)
            {
                var evt = _historyCache[i];
                if (MatchesFilter(evt))
                {
                    _filteredCache.Add(evt);
                    _filteredRowLabels.Add(_rowLabelsByEvent.GetValue(evt, createLabels));
                }
            }

            _filterDirty = false;
        }

        private bool MatchesFilter(HttpMonitorEvent evt)
        {
            if (evt == null)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_filterUrl)
                && (evt.Url == null
                    || evt.Url.IndexOf(_filterUrl, StringComparison.OrdinalIgnoreCase) < 0))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_filterMethod)
                && (evt.Method == null
                    || evt.Method.IndexOf(_filterMethod, StringComparison.OrdinalIgnoreCase) < 0))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_filterStatus))
            {
                var statusValue = evt.StatusCode.ToString(CultureInfo.InvariantCulture);
                if (statusValue.IndexOf(_filterStatus, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
