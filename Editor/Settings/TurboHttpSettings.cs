using TurboHTTP.Observability;
using UnityEditor;
using UnityEngine;

namespace TurboHTTP.Editor
{
    /// <summary>
    /// Unity Editor preferences for TurboHTTP monitor tooling.
    /// </summary>
    [InitializeOnLoad]
    public static class TurboHttpSettings
    {
        private const string EnableMonitorKey = "TurboHTTP_EnableMonitor";
        private const string HistoryCapacityKey = "TurboHTTP_HistoryCapacity";
        private const string MaxCaptureSizeMbKey = "TurboHTTP_MaxCaptureSizeMb";
        private const string BinaryPreviewKbKey = "TurboHTTP_BinaryPreviewKb";
        private const string MaskConfidentialHeadersKey = "TurboHTTP_MaskConfidentialHeaders";
        private const string RedactCapturedSecretsKey = "TurboHTTP_RedactCapturedSecrets";
        private const string CaptureWhileClosedKey = "TurboHTTP_CaptureWhileMonitorClosed";
        private const string IncludeBodiesInExportKey = "TurboHTTP_MonitorExportIncludesBodies";
        private const string MaxTotalCaptureMbKey = "TurboHTTP_MaxTotalCaptureMb";

        private const int DefaultHistoryCapacity = 1000;
        private const int DefaultMaxCaptureSizeMb = 5;
        private const int DefaultBinaryPreviewKb = 64;
        private const bool DefaultMaskConfidentialHeaders = true;
        private const bool DefaultRedactCapturedSecrets = true;
        private const bool DefaultCaptureWhileClosed = false;
        private const bool DefaultIncludeBodiesInExport = false;
        private const int DefaultMaxTotalCaptureMb = 32;
        private const int MinMaxTotalCaptureMb = 1;
        private const int MaxMaxTotalCaptureMb = 1024;

        private const int MinHistoryCapacity = 10;
        private const int MaxHistoryCapacity = 10000;
        private const int MinMaxCaptureSizeMb = 1;
        private const int MaxMaxCaptureSizeMb = 50;
        private const int MinBinaryPreviewKb = 1;
        private const int MaxBinaryPreviewKb = 1024;

        /// <summary>
        /// Capture requests in the HTTP Monitor (<see cref="MonitorInterceptor.CaptureEnabled"/>).
        /// Default <c>true</c>.
        /// Setting it writes the preference and applies it to the running monitor at once.
        /// </summary>
        public static bool EnableMonitor
        {
            get => EditorPrefs.GetBool(EnableMonitorKey, true);
            set
            {
                EditorPrefs.SetBool(EnableMonitorKey, value);
                ApplyMonitorPreferences();
            }
        }

        /// <summary>
        /// Number of captured requests the HTTP Monitor keeps (<see cref="MonitorInterceptor.HistoryCapacity"/>),
        /// clamped to 10-10000. Default 1000.
        /// Setting it writes the preference and applies it to the running monitor at once.
        /// </summary>
        public static int HistoryCapacity
        {
            get => Mathf.Clamp(
                EditorPrefs.GetInt(HistoryCapacityKey, DefaultHistoryCapacity),
                MinHistoryCapacity,
                MaxHistoryCapacity);
            set
            {
                EditorPrefs.SetInt(HistoryCapacityKey, Mathf.Clamp(value, MinHistoryCapacity, MaxHistoryCapacity));
                ApplyMonitorPreferences();
            }
        }

        /// <summary>
        /// Bytes of each request or response body the HTTP Monitor captures, in MB (longer bodies are
        /// truncated; <see cref="MonitorInterceptor.MaxCaptureSizeBytes"/>), clamped to 1-50. Default 5.
        /// Setting it writes the preference and applies it to the running monitor at once.
        /// </summary>
        public static int MaxCaptureSizeMb
        {
            get => Mathf.Clamp(
                EditorPrefs.GetInt(MaxCaptureSizeMbKey, DefaultMaxCaptureSizeMb),
                MinMaxCaptureSizeMb,
                MaxMaxCaptureSizeMb);
            set
            {
                EditorPrefs.SetInt(MaxCaptureSizeMbKey, Mathf.Clamp(value, MinMaxCaptureSizeMb, MaxMaxCaptureSizeMb));
                ApplyMonitorPreferences();
            }
        }

        /// <summary>
        /// Bytes of a binary body the HTTP Monitor keeps for its preview, in KB
        /// (<see cref="MonitorInterceptor.BinaryPreviewBytes"/>), clamped to 1-1024. Default 64.
        /// Setting it writes the preference and applies it to the running monitor at once.
        /// </summary>
        public static int BinaryPreviewKb
        {
            get => Mathf.Clamp(
                EditorPrefs.GetInt(BinaryPreviewKbKey, DefaultBinaryPreviewKb),
                MinBinaryPreviewKb,
                MaxBinaryPreviewKb);
            set
            {
                EditorPrefs.SetInt(BinaryPreviewKbKey, Mathf.Clamp(value, MinBinaryPreviewKb, MaxBinaryPreviewKb));
                ApplyMonitorPreferences();
            }
        }

        /// <summary>
        /// Default of the HTTP Monitor's "Mask Confidential Headers" toggle: the window masks displayed
        /// header values with the export policy (the active <see cref="MonitorInterceptor.RedactionPolicy"/>
        /// plus <see cref="RedactionPolicy.DefaultSensitiveHeaderNames"/> and URL query values), which matters
        /// when "Redact Captured Secrets" is off. JSON exports are always masked. Default <c>true</c>.
        /// Setting it writes the preference and applies it to the running monitor at once.
        /// </summary>
        public static bool MaskConfidentialHeaders
        {
            get => EditorPrefs.GetBool(MaskConfidentialHeadersKey, DefaultMaskConfidentialHeaders);
            set
            {
                EditorPrefs.SetBool(MaskConfidentialHeadersKey, value);
                ApplyMonitorPreferences();
            }
        }

        /// <summary>
        /// Redact secrets (sensitive header values, URL query values and user-info, sensitive JSON and form
        /// body fields) when the Monitor captures a request. Default <c>true</c>; turning it off stores raw
        /// credentials in memory. Applied only while the active policy is <see cref="RedactionPolicy.Default"/>
        /// or <see cref="RedactionPolicy.None"/>: a custom policy installed by application code is kept.
        /// Setting it writes the preference and applies it to the running monitor at once.
        /// </summary>
        public static bool RedactCapturedSecrets
        {
            get => EditorPrefs.GetBool(RedactCapturedSecretsKey, DefaultRedactCapturedSecrets);
            set
            {
                EditorPrefs.SetBool(RedactCapturedSecretsKey, value);
                ApplyMonitorPreferences();
            }
        }

        /// <summary>
        /// Capture requests while no HTTP Monitor window is open
        /// (<see cref="MonitorInterceptor.CaptureWithoutViewer"/>). Default <c>false</c>.
        /// Setting it writes the preference and applies it to the running monitor at once.
        /// </summary>
        public static bool CaptureWhileMonitorClosed
        {
            get => EditorPrefs.GetBool(CaptureWhileClosedKey, DefaultCaptureWhileClosed);
            set
            {
                EditorPrefs.SetBool(CaptureWhileClosedKey, value);
                ApplyMonitorPreferences();
            }
        }

        /// <summary>
        /// Total bytes the capture history may hold, in MB (oldest entries are evicted;
        /// <see cref="MonitorInterceptor.MaxTotalCaptureBytes"/>), clamped to 1-1024. Default 32.
        /// Setting it writes the preference and applies it to the running monitor at once.
        /// </summary>
        public static int MaxTotalCaptureMb
        {
            get => Mathf.Clamp(
                EditorPrefs.GetInt(MaxTotalCaptureMbKey, DefaultMaxTotalCaptureMb),
                MinMaxTotalCaptureMb,
                MaxMaxTotalCaptureMb);
            set
            {
                EditorPrefs.SetInt(
                    MaxTotalCaptureMbKey,
                    Mathf.Clamp(value, MinMaxTotalCaptureMb, MaxMaxTotalCaptureMb));
                ApplyMonitorPreferences();
            }
        }

        /// <summary>
        /// Write captured request and response bodies into HTTP Monitor JSON exports. Default <c>false</c>:
        /// sensitive JSON and form fields are redacted (#1058), but other body text (XML, plain text) is
        /// written as captured, so exports omit bodies unless opted in.
        /// </summary>
        internal static bool IncludeBodiesInExport
        {
            get => EditorPrefs.GetBool(IncludeBodiesInExportKey, DefaultIncludeBodiesInExport);
            set => EditorPrefs.SetBool(IncludeBodiesInExportKey, value);
        }

        static TurboHttpSettings()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            ApplyMonitorPreferences();
        }

        // Preference values last written to the MonitorInterceptor statics (#1014). The statics have one
        // owner at a time: these preferences are applied on load (domain reload) and whenever one of them
        // changes (each public setter applies at once, #1012); a value application code set afterwards (for
        // example in a BeforeSceneLoad initializer) is left alone until that preference changes. Editor main
        // thread only.
        private static bool _preferencesApplied;
        private static bool _appliedEnableMonitor;
        private static int _appliedHistoryCapacity;
        private static int _appliedMaxCaptureSizeMb;
        private static int _appliedBinaryPreviewKb;
        private static int _appliedMaxTotalCaptureMb;
        private static bool _appliedCaptureWhileClosed;
        private static bool _appliedRedactCapturedSecrets;
        private static bool _appliedMaskConfidentialHeaders;

        internal static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.EnteredPlayMode
                && state != PlayModeStateChange.EnteredEditMode)
            {
                return;
            }

            ApplyMonitorPreferences();
        }

        /// <summary>
        /// Writes each monitor preference to its <see cref="MonitorInterceptor"/> static on the first call
        /// after a domain reload and afterwards only when that preference changed, so a value application
        /// code installed survives play-mode transitions (#1014). "Redact Captured Secrets" switches only
        /// between <see cref="RedactionPolicy.Default"/> and <see cref="RedactionPolicy.None"/>: it never
        /// replaces a custom policy application code installed.
        /// </summary>
        internal static void ApplyMonitorPreferences()
        {
            var all = !_preferencesApplied;

            var enableMonitor = EnableMonitor;
            if (all || enableMonitor != _appliedEnableMonitor)
            {
                MonitorInterceptor.CaptureEnabled = enableMonitor;
                _appliedEnableMonitor = enableMonitor;
            }

            var historyCapacity = HistoryCapacity;
            if (all || historyCapacity != _appliedHistoryCapacity)
            {
                MonitorInterceptor.HistoryCapacity = historyCapacity;
                _appliedHistoryCapacity = historyCapacity;
            }

            var maxCaptureSizeMb = MaxCaptureSizeMb;
            if (all || maxCaptureSizeMb != _appliedMaxCaptureSizeMb)
            {
                MonitorInterceptor.MaxCaptureSizeBytes = maxCaptureSizeMb * 1024 * 1024;
                _appliedMaxCaptureSizeMb = maxCaptureSizeMb;
            }

            var binaryPreviewKb = BinaryPreviewKb;
            if (all || binaryPreviewKb != _appliedBinaryPreviewKb)
            {
                MonitorInterceptor.BinaryPreviewBytes = binaryPreviewKb * 1024;
                _appliedBinaryPreviewKb = binaryPreviewKb;
            }

            var maxTotalCaptureMb = MaxTotalCaptureMb;
            if (all || maxTotalCaptureMb != _appliedMaxTotalCaptureMb)
            {
                MonitorInterceptor.MaxTotalCaptureBytes = maxTotalCaptureMb * 1024L * 1024L;
                _appliedMaxTotalCaptureMb = maxTotalCaptureMb;
            }

            var captureWhileClosed = CaptureWhileMonitorClosed;
            if (all || captureWhileClosed != _appliedCaptureWhileClosed)
            {
                MonitorInterceptor.CaptureWithoutViewer = captureWhileClosed;
                _appliedCaptureWhileClosed = captureWhileClosed;
            }

            var redactSecrets = RedactCapturedSecrets;
            if (all || redactSecrets != _appliedRedactCapturedSecrets)
            {
                if (!IsCustomRedactionPolicy(MonitorInterceptor.RedactionPolicy))
                {
                    MonitorInterceptor.RedactionPolicy = redactSecrets
                        ? RedactionPolicy.Default
                        : RedactionPolicy.None;
                }

                _appliedRedactCapturedSecrets = redactSecrets;
            }

            var maskHeaders = MaskConfidentialHeaders;
            if (all || maskHeaders != _appliedMaskConfidentialHeaders)
            {
                HttpMonitorWindow.DefaultMaskConfidentialHeaders = maskHeaders;
                _appliedMaskConfidentialHeaders = maskHeaders;
            }

            _preferencesApplied = true;
        }

        /// <summary>
        /// Whether <paramref name="policy"/> was installed by application code: anything but the two policies
        /// the "Redact Captured Secrets" preference writes.
        /// </summary>
        internal static bool IsCustomRedactionPolicy(RedactionPolicy policy)
        {
            return policy != null
                && !ReferenceEquals(policy, RedactionPolicy.Default)
                && !ReferenceEquals(policy, RedactionPolicy.None);
        }

        [SettingsProvider]
        public static SettingsProvider CreateSettingsProvider()
        {
            var provider = new SettingsProvider("Preferences/TurboHTTP", SettingsScope.User)
            {
                label = "TurboHTTP",
                guiHandler = _ =>
                {
                    EditorGUILayout.Space();
                    EditorGUILayout.LabelField("HTTP Monitor", EditorStyles.boldLabel);

                    EditorGUI.BeginChangeCheck();

                    var enableMonitor = EditorGUILayout.Toggle("Enable HTTP Monitor", EnableMonitor);
                    var historyCapacity = EditorGUILayout.IntField("History Capacity", HistoryCapacity);
                    var maxCaptureMb = EditorGUILayout.IntField("Max Capture Size (MB)", MaxCaptureSizeMb);
                    var binaryPreviewKb = EditorGUILayout.IntField("Binary Preview (KB)", BinaryPreviewKb);
                    var maxTotalCaptureMb = EditorGUILayout.IntField("Total Capture Budget (MB)", MaxTotalCaptureMb);
                    var redactSecrets = EditorGUILayout.Toggle("Redact Captured Secrets", RedactCapturedSecrets);
                    var captureWhileClosed = EditorGUILayout.Toggle(
                        "Capture While Monitor Closed",
                        CaptureWhileMonitorClosed);
                    var maskHeaders = EditorGUILayout.Toggle(
                        new GUIContent(
                            "Mask Confidential Headers (Default)",
                            "Mask header values in the Monitor window with the active redaction policy plus the " +
                            "default sensitive headers, even when \"Redact Captured Secrets\" is off. " +
                            "Exports are always masked."),
                        MaskConfidentialHeaders);
                    var includeBodiesInExport = EditorGUILayout.Toggle(
                        new GUIContent(
                            "Include Bodies In Export",
                            "Write captured request and response bodies into JSON exports. Sensitive JSON and " +
                            "form fields are redacted, but other body text is written as captured, so bodies " +
                            "are omitted by default."),
                        IncludeBodiesInExport);

                    if (EditorGUI.EndChangeCheck())
                    {
                        EnableMonitor = enableMonitor;
                        HistoryCapacity = historyCapacity;
                        MaxCaptureSizeMb = maxCaptureMb;
                        BinaryPreviewKb = binaryPreviewKb;
                        MaxTotalCaptureMb = maxTotalCaptureMb;
                        RedactCapturedSecrets = redactSecrets;
                        CaptureWhileMonitorClosed = captureWhileClosed;
                        MaskConfidentialHeaders = maskHeaders;
                        IncludeBodiesInExport = includeBodiesInExport;
                        ApplyMonitorPreferences();
                    }

                    if (IsCustomRedactionPolicy(MonitorInterceptor.RedactionPolicy))
                    {
                        EditorGUILayout.HelpBox(
                            "Application code installed a custom MonitorInterceptor.RedactionPolicy; " +
                            "\"Redact Captured Secrets\" does not replace it.",
                            MessageType.Info);
                    }

                    EditorGUILayout.HelpBox(
                        "UI settings are clamped to safe ranges: history 10-10000 entries, " +
                        "max capture 1-50 MB, binary preview 1-1024 KB, total budget 1-1024 MB. " +
                        "Capture runs only while the HTTP Monitor window is open unless " +
                        "\"Capture While Monitor Closed\" is set.",
                        MessageType.Info);

                    EditorGUILayout.Space();
                    if (GUILayout.Button("Open HTTP Monitor"))
                    {
                        HttpMonitorWindow.ShowWindow();
                    }
                },
                keywords = new System.Collections.Generic.HashSet<string>(new[]
                {
                    "TurboHTTP",
                    "HTTP",
                    "Monitor",
                    "Capture",
                    "History",
                    "Binary",
                    "Headers"
                })
            };

            return provider;
        }
    }
}
