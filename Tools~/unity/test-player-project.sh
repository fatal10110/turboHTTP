# shellcheck shell=bash
# The throwaway Unity project of a test-player build, shared by build-ios-test-player.sh (#99) and
# build-linux-test-player.sh (#1524). Sourced, not run, after wsl-interop.sh. The caller sets repo, unity,
# integration (0 or 1) and unitask (0, git or local; unitask-project.sh, sourced here).
# The caller's variables, and wsl-interop.sh's wsl_localappdata and unity_code:
# shellcheck disable=SC2154

# shellcheck source=Tools~/unity/unitask-project.sh
. "$repo/Tools~/unity/unitask-project.sh"

# Succeeds when the editor in $unity has the playback engine folder $1 (a platform build support module).
# Windows and Linux: <Editor>/Data/PlaybackEngines; macOS Hub: <version>/PlaybackEngines next to Unity.app
# (<version>/Unity.app/Contents/MacOS/Unity), or Unity.app/Contents/PlaybackEngines.
test_player_engine() {
  local d
  for d in "$(dirname "$unity")/Data/PlaybackEngines" "$(dirname "$unity")/../PlaybackEngines" "$(dirname "$unity")/../../../PlaybackEngines"; do
    if [ -d "$d/$1" ]; then return 0; fi
  done
  return 1
}

# A path as the editor takes it: a Windows path for a Unity.exe driven from WSL (win=1).
topath() { if [ "$win" = 1 ]; then wslpath -m "$1"; else printf '%s\n' "$1"; fi; }

# Sets win and cache for the editor in $unity and creates the cache ($1 = script name).
test_player_host() {
  win=0
  case "$unity" in
    *.exe|*.EXE)
      if command -v wslpath >/dev/null 2>&1; then win=1; fi ;;
  esac

  if [ "$win" = 1 ]; then
    # An interop outage is retried with a back-off, then exit 5; a bad answer exits 2 (wsl-interop.sh, #355).
    wsl_resolve_localappdata "$1"
    cache="$wsl_localappdata/turbohttp"
  else
    cache="${XDG_CACHE_HOME:-$HOME/.cache}/turbohttp"
  fi
  mkdir -p "$cache"
}

# Syncs this package to $3, creates the test project $2 when missing, points it at that copy, sets the defines of
# build target group $4 and writes the player's results callback. $1 = script name, $5 = the log of -createProject.
test_player_project() {
  local script="$1" proj="$2" pkg="$3" group="$4" create_log="$5" optional_define
  rsync -a --delete --exclude='.git/' --exclude='.build/' --exclude='.tools/' --exclude='Library/' \
    --exclude='Temp/' --exclude='Logs/' --exclude='.DS_Store' --exclude='.claude/' --exclude='Tools~/' \
    "$repo/" "$pkg/"

  if [ ! -d "$proj/ProjectSettings" ]; then
    wsl_unity_launch "$script" "$create_log" \
      "$unity" -batchmode -nographics -quit -createProject "$(topath "$proj")" -logFile "$(topath "$create_log")"
    [ "$unity_code" = 0 ] || { echo "$script: creating $proj failed (Unity exit $unity_code); see $create_log" >&2; exit 2; }
  fi
  python3 - "$proj/Packages/manifest.json" "$(topath "$pkg")" <<'PY'
import json, sys
path, pkg = sys.argv[1], sys.argv[2]
m = json.load(open(path))
m.setdefault("dependencies", {})["com.turbohttp.complete"] = "file:" + pkg
m["dependencies"].setdefault("com.unity.test-framework", "1.1.33")
m["testables"] = sorted(set(m.get("testables", [])) | {"com.turbohttp.complete"})
json.dump(m, open(path, "w"), indent=2)
PY
  unitask_install "$script" "$unitask" "$proj/Packages/manifest.json"
  # TURBOHTTP_BOUNCYCASTLE for the build target group ($group in ProjectSettings) so the TLS suites compile;
  # TURBOHTTP_INTEGRATION_TESTS only for --integration runs (#263).
  optional_define=""
  if [ "$integration" = 1 ]; then optional_define=TURBOHTTP_INTEGRATION_TESTS; fi
  python3 - "$proj/ProjectSettings/ProjectSettings.asset" TURBOHTTP_BOUNCYCASTLE "$optional_define" "$group" "$script" <<'PY'
import re, sys
path, always, optional, group, script = sys.argv[1:6]
managed = {"TURBOHTTP_BOUNCYCASTLE", "TURBOHTTP_INTEGRATION_TESTS"}
wanted = {always} | ({optional} if optional else set())
text = open(path, encoding="utf-8").read()
m = re.search(r"^  scriptingDefineSymbols:(.*)\n((?:    .*\n)*)", text, re.M)
if not m:
    print(script + ": no scriptingDefineSymbols in " + path, file=sys.stderr)
    sys.exit(2)
entries = [] if m.group(1).strip() == "{}" else m.group(2).splitlines()
for i, line in enumerate(entries):
    key, _, value = line.strip().partition(":")
    if key == group:
        symbols = [s for s in value.strip().split(";") if s and s not in managed]
        entries[i] = "    " + group + ": " + ";".join(symbols + sorted(wanted))
        break
else:
    entries.append("    " + group + ": " + ";".join(sorted(wanted)))
block = "  scriptingDefineSymbols:\n" + "".join(e + "\n" for e in entries)
new = text[:m.start()] + block + text[m.end():]
if new != text:
    open(path, "w", encoding="utf-8").write(new)
PY

  mkdir -p "$proj/Assets/DeviceResults"
  cat > "$proj/Assets/DeviceResults/TurboHttp.DeviceResults.asmdef" <<'JSON'
{
    "name": "TurboHttp.DeviceResults",
    "references": ["UnityEngine.TestRunner"],
    "overrideReferences": true,
    "precompiledReferences": ["nunit.framework.dll"],
    "defineConstraints": ["UNITY_INCLUDE_TESTS"],
    "autoReferenced": false
}
JSON
  cat > "$proj/Assets/DeviceResults/TurboHttpDeviceResults.cs" <<'CS'
// Written by Tools~/unity/test-player-project.sh. The player runs without an editor connection: this
// callback logs every test start (TURBOHTTP_DEVICE_TEST) and failure with its message and stack
// (TURBOHTTP_DEVICE_FAIL), rewrites Application.persistentDataPath/results.xml after every fixture
// (partial="true") so a hang still leaves results, flags a test running longer than HangSeconds
// (TURBOHTTP_DEVICE_HANG, from a watchdog thread: a hung test blocks the main thread), writes the full
// NUnit XML when the run ends and quits the player.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using System.Threading;
using NUnit.Framework.Interfaces;
using UnityEngine;
using UnityEngine.TestRunner;
using Debug = UnityEngine.Debug;

[assembly: TestRunCallback(typeof(TurboHttpDeviceResults))]

public class TurboHttpDeviceResults : ITestRunCallback
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void UseAppCacheAsTemp()
    {
        Environment.SetEnvironmentVariable("TMPDIR", Application.temporaryCachePath);
        Log("TURBOHTTP_DEVICE_RUN tmp=" + Path.GetTempPath());
    }

    public const string FileName = "results.xml";
    const int HangSeconds = 180;
    const int StackLines = 8;

    // _gate owns every field below: the main thread runs the callbacks, the watchdog timer reads them.
    readonly object _gate = new object();
    readonly StringBuilder _leaves = new StringBuilder();
    readonly Stopwatch _clock = new Stopwatch();
    string _path;
    int _total, _passed, _failed, _skipped, _inconclusive;
    string _current;
    TimeSpan _currentStart;
    bool _hangReported, _finished;
    static Timer s_Watchdog;

    static void Log(string message) => Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", message);

    public void RunStarted(ITest testsToRun)
    {
        lock (_gate)
        {
            _path = Path.Combine(Application.persistentDataPath, FileName);
            _clock.Restart();
        }
        if (File.Exists(_path)) File.Delete(_path);
        // A device that auto-locks mid-run backgrounds the player, and iOS then kills it (signal 9).
        Screen.sleepTimeout = SleepTimeout.NeverSleep;
        Log("TURBOHTTP_DEVICE_RUN started tests=" + testsToRun.TestCaseCount + " unity=" + Application.unityVersion
            + " incrementalGc=" + UnityEngine.Scripting.GarbageCollector.isIncremental);
        s_Watchdog = new Timer(_ => CheckHang(), null, 15000, 15000);
    }

    public void TestStarted(ITest test)
    {
        if (test.IsSuite) return;
        lock (_gate)
        {
            _current = test.FullName;
            _currentStart = _clock.Elapsed;
            _hangReported = false;
        }
        Log("TURBOHTTP_DEVICE_TEST " + test.FullName);
    }

    public void TestFinished(ITestResult result)
    {
        if (!result.Test.IsSuite)
        {
            lock (_gate)
            {
                _current = null;
                _total++;
                switch (result.ResultState.Status)
                {
                    case TestStatus.Passed: _passed++; break;
                    case TestStatus.Failed: _failed++; break;
                    case TestStatus.Skipped: _skipped++; break;
                    default: _inconclusive++; break;
                }
                _leaves.Append(result.ToXml(true).OuterXml).Append('\n');
            }
            if (result.ResultState.Status == TestStatus.Failed)
                Log("TURBOHTTP_DEVICE_FAIL " + result.FullName + " (" + result.ResultState + ", "
                    + result.Duration.ToString("0.###", CultureInfo.InvariantCulture) + "s)\n  message: "
                    + Indent(result.Message, 20) + "\n  stack: " + Indent(result.StackTrace, StackLines));
            return;
        }
        // A fixture is the suite with a type and no method (namespaces have neither, parameterized tests a method).
        if (result.Test.TypeInfo != null && result.Test.Method == null)
            lock (_gate) WritePartial(null);
    }

    public void RunFinished(ITestResult result)
    {
        lock (_gate) _finished = true;
        s_Watchdog?.Dispose();
        int total = result.PassCount + result.FailCount + result.SkipCount + result.InconclusiveCount;
        double duration = _clock.Elapsed.TotalSeconds;
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<test-run id=\"2\" testcasecount=\"" + total
            + "\" result=\"" + result.ResultState.Status + "\" total=\"" + total + "\" passed=\"" + result.PassCount
            + "\" failed=\"" + result.FailCount + "\" inconclusive=\"" + result.InconclusiveCount + "\" skipped=\""
            + result.SkipCount + "\" duration=\"" + duration.ToString(CultureInfo.InvariantCulture) + "\">\n"
            + result.ToXml(true).OuterXml + "\n</test-run>\n";
        lock (_gate) WriteAtomic(xml);
        Log("TURBOHTTP_DEVICE_RUN finished total=" + total + " passed=" + result.PassCount + " failed="
            + result.FailCount + " skipped=" + result.SkipCount + " path=" + _path);
        Application.Quit(result.FailCount == 0 ? 0 : 1);
    }

    void CheckHang()
    {
        try
        {
            lock (_gate)
            {
                if (_finished || _current == null || _hangReported) return;
                var running = _clock.Elapsed - _currentStart;
                if (running.TotalSeconds < HangSeconds) return;
                _hangReported = true;
                WritePartial(_current);
                Log("TURBOHTTP_DEVICE_HANG " + _current + " running=" + (int)running.TotalSeconds
                    + "s; partial results written to " + _path);
            }
        }
        catch (Exception e)
        {
            Log("TURBOHTTP_DEVICE_HANG watchdog error: " + e.Message);
        }
    }

    // Caller holds _gate.
    void WritePartial(string hung)
    {
        var xml = new StringBuilder(_leaves.Length + 512)
            .Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<test-run id=\"2\" partial=\"true\" testcasecount=\"")
            .Append(_total).Append("\" total=\"").Append(_total).Append("\" passed=\"").Append(_passed)
            .Append("\" failed=\"").Append(_failed).Append("\" inconclusive=\"").Append(_inconclusive)
            .Append("\" skipped=\"").Append(_skipped).Append("\" duration=\"")
            .Append(_clock.Elapsed.TotalSeconds.ToString(CultureInfo.InvariantCulture)).Append('"');
        if (hung != null) xml.Append(" hung=\"").Append(SecurityElement.Escape(hung)).Append('"');
        xml.Append(">\n<test-suite type=\"Partial\" name=\"partial\" fullname=\"partial\" total=\"").Append(_total)
            .Append("\" passed=\"").Append(_passed).Append("\" failed=\"").Append(_failed).Append("\">\n")
            .Append(_leaves).Append("</test-suite>\n</test-run>\n");
        WriteAtomic(xml.ToString());
    }

    // Caller holds _gate.
    void WriteAtomic(string xml)
    {
        try
        {
            File.WriteAllText(_path + ".tmp", xml);
            if (File.Exists(_path)) File.Delete(_path);
            File.Move(_path + ".tmp", _path);
        }
        catch (Exception e)
        {
            Log("TURBOHTTP_DEVICE_RUN cannot write " + _path + ": " + e.Message);
        }
    }

    static string Indent(string text, int maxLines)
    {
        if (string.IsNullOrEmpty(text)) return "(none)";
        var lines = text.Replace("\r", "").TrimEnd('\n').Split('\n');
        var sb = new StringBuilder();
        for (int i = 0; i < lines.Length && i < maxLines; i++)
        {
            if (i > 0) sb.Append("\n    ");
            sb.Append(lines[i]);
        }
        if (lines.Length > maxLines) sb.Append("\n    ... (").Append(lines.Length - maxLines).Append(" more lines)");
        return sb.ToString();
    }
}
CS
}
