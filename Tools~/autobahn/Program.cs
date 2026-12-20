// Autobahn testsuite client harness (#217): drives TurboHTTP's WebSocketClient against the
// `wstest -m fuzzingserver` reference server. For every case the server serves, the harness opens
// /runCase, echoes each message back with the same type until the server closes, and finally asks the
// server to write its report (/updateReports). With --results <file> it also writes the server's case
// count and each case's id and harness outcome (completed, timeout, handshake-failed) as JSON, so
// check_report.py can fail on a case missing from the report or one the harness never completed (#900).
// Pass/fail is decided by check_report.py, not here. Run through run.sh (README.md).
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.WebSocket;
using TurboHTTP.WebSocket.Transport;

namespace TurboHTTP.Tools.Autobahn
{
    internal static class Program
    {
        // Case 9.1.6/9.2.6 send 16 MiB messages; 9.3.1/9.4.1 send 4 MiB in 64-byte fragments (65536).
        private const int MaxMessageBytes = 16 * 1024 * 1024;
        private const int MaxFragments = 70000;

        private static async Task<int> Main(string[] args)
        {
            string server = "ws://127.0.0.1:9001";
            string agent = "TurboHTTP";
            string resultsPath = null;
            // Above the fuzzing server's own per-case limit (480 s for the 128 KiB 12.x/13.x cases).
            int caseTimeoutSeconds = 600;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--server" when i + 1 < args.Length: server = args[++i].TrimEnd('/'); break;
                    case "--agent" when i + 1 < args.Length: agent = args[++i]; break;
                    case "--results" when i + 1 < args.Length: resultsPath = args[++i]; break;
                    case "--case-timeout" when i + 1 < args.Length:
                        caseTimeoutSeconds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    default:
                        Console.Error.WriteLine("usage: TurboHTTP.Autobahn [--server ws://host:9001] [--agent name] [--case-timeout s] [--results file.json]");
                        return 2;
                }
            }

            // No Unity bootstrap runs in a plain .NET process, so the raw-socket transport registers here.
            RawSocketWebSocketTransport.EnsureRegistered();

            int count = await GetCaseCountAsync(new Uri(server + "/getCaseCount")).ConfigureAwait(false);
            Console.WriteLine("autobahn: " + count + " case(s) on " + server + ", agent " + agent);

            string agentArg = Uri.EscapeDataString(agent);
            int timedOut = 0, handshakeFailed = 0;
            var cases = new CaseResult[count];
            for (int n = 1; n <= count; n++)
            {
                string number = n.ToString(CultureInfo.InvariantCulture);
                string id = await GetCaseIdAsync(new Uri(server + "/getCaseInfo?case=" + number)).ConfigureAwait(false);
                var uri = new Uri(server + "/runCase?case=" + number + "&agent=" + agentArg);
                var watch = Stopwatch.StartNew();
                string detail = await RunCaseAsync(uri, TimeSpan.FromSeconds(caseTimeoutSeconds)).ConfigureAwait(false);
                string outcome = Classify(detail);
                if (outcome == "timeout")
                    timedOut++;
                else if (outcome == "handshake-failed")
                    handshakeFailed++;
                cases[n - 1] = new CaseResult(n, id, outcome, detail, watch.ElapsedMilliseconds);
                Console.WriteLine("autobahn: case " + n + "/" + count + " " + (id ?? "?") + " " + detail + " (" + watch.ElapsedMilliseconds + " ms)");
            }

            // Written before the report request, so a failed /updateReports still leaves the per-case outcomes.
            if (resultsPath != null)
                WriteResults(resultsPath, agent, count, cases);

            await RunControlSessionAsync(new Uri(server + "/updateReports?agent=" + agentArg)).ConfigureAwait(false);
            Console.WriteLine("autobahn: report updated"
                + (timedOut > 0 ? "; " + timedOut + " case(s) hit the harness timeout" : "")
                + (handshakeFailed > 0 ? "; " + handshakeFailed + " case(s) failed the handshake" : ""));
            return 0;
        }

        private readonly struct CaseResult
        {
            public readonly int Number;
            public readonly string Id;
            public readonly string Outcome;
            public readonly string Detail;
            public readonly long Milliseconds;

            public CaseResult(int number, string id, string outcome, string detail, long milliseconds)
            {
                Number = number;
                Id = id;
                Outcome = outcome;
                Detail = detail;
                Milliseconds = milliseconds;
            }
        }

        // check_report.py fails on any outcome but "completed" unless expectations.json lists it for the case.
        private static string Classify(string detail)
        {
            if (detail.StartsWith("timeout", StringComparison.Ordinal))
                return "timeout";
            if (detail.StartsWith("handshake-failed", StringComparison.Ordinal))
                return "handshake-failed";
            return "completed";
        }

        private static void WriteResults(string path, string agent, int count, CaseResult[] cases)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(dir);
            using var stream = File.Create(path);
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            json.WriteString("agent", agent);
            json.WriteNumber("caseCount", count);
            json.WriteStartArray("cases");
            foreach (CaseResult c in cases)
            {
                json.WriteStartObject();
                json.WriteNumber("case", c.Number);
                if (c.Id != null)
                    json.WriteString("id", c.Id);
                else
                    json.WriteNull("id");
                json.WriteString("outcome", c.Outcome);
                json.WriteString("detail", c.Detail);
                json.WriteNumber("ms", c.Milliseconds);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        // The case id ("1.1.1") the expectations are keyed by; null when the server does not answer.
        private static async Task<string> GetCaseIdAsync(Uri uri)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                using var client = new WebSocketClient();
                await client.ConnectAsync(uri, CreateOptions(), cts.Token).ConfigureAwait(false);
                using var message = await client.ReceiveAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(message.Text);
                return doc.RootElement.GetProperty("id").GetString();
            }
            catch (Exception ex)
            {
                // Any failure leaves the id unknown; check_report.py fails such a case.
                Console.WriteLine("autobahn: getCaseInfo failed: " + Describe(ex));
                return null;
            }
        }

        private static WebSocketConnectionOptions CreateOptions()
        {
            var options = new WebSocketConnectionOptions
            {
                AllowCleartext = true, // the fuzzing server is ws:// on loopback
                MaxMessageSize = MaxMessageBytes,
                MaxFrameSize = MaxMessageBytes,
                MaxFragmentCount = MaxFragments,
                ReceiveQueueMaxBytes = 2 * MaxMessageBytes,
                PingInterval = TimeSpan.Zero, // no unsolicited pings inside a case's frame sequence
                HandshakeTimeout = TimeSpan.FromSeconds(60), // the server may still be finishing the last case
            };

            // After MaxMessageSize: the deflate extension captures the decompressed-size bound here.
            return options.WithCompression();
        }

        private static async Task<string> RunCaseAsync(Uri uri, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            using var client = new WebSocketClient();
            try
            {
                await client.ConnectAsync(uri, CreateOptions(), cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return "timeout";
            }
            catch (Exception ex)
            {
                // A handshake the client refuses (e.g. a declined permessage-deflate parameter) ends here;
                // the server records the case from what it saw on the wire.
                return "handshake-failed: " + Describe(ex);
            }

            int echoed = 0;
            while (true)
            {
                WebSocketMessage message;
                try
                {
                    message = await client.ReceiveAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return "timeout after " + echoed + " message(s)";
                }
                catch (WebSocketException ex)
                {
                    return "closed after " + echoed + " message(s): " + Describe(ex);
                }

                using (message)
                {
                    try
                    {
                        if (message.IsText)
                            await client.SendAsync(message.Text, cts.Token).ConfigureAwait(false);
                        else
                            await client.SendAsync(message.Data, cts.Token).ConfigureAwait(false);
                        echoed++;
                    }
                    catch (OperationCanceledException)
                    {
                        return "timeout after " + echoed + " message(s)";
                    }
                    catch (Exception ex) when (ex is WebSocketException || ex is InvalidOperationException)
                    {
                        // The peer closed between receive and echo (close frames follow data in some cases).
                        return "closed during echo after " + echoed + " message(s): " + Describe(ex);
                    }
                }
            }
        }

        private static async Task<int> GetCaseCountAsync(Uri uri)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var client = new WebSocketClient();
            await client.ConnectAsync(uri, CreateOptions(), cts.Token).ConfigureAwait(false);
            using var message = await client.ReceiveAsync(cts.Token).ConfigureAwait(false);
            return int.Parse(message.Text, CultureInfo.InvariantCulture);
        }

        private static async Task RunControlSessionAsync(Uri uri)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var client = new WebSocketClient();
            await client.ConnectAsync(uri, CreateOptions(), cts.Token).ConfigureAwait(false);
            try
            {
                // The server closes once the report is written; drain until then.
                while (true)
                {
                    using var message = await client.ReceiveAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch (WebSocketException)
            {
            }
        }

        private static string Describe(Exception ex)
        {
            if (ex is WebSocketException ws)
                return ws.Error + (ws.CloseCode.HasValue ? " close=" + (int)ws.CloseCode.Value : "");
            return ex.GetType().Name + ": " + ex.Message;
        }
    }
}
