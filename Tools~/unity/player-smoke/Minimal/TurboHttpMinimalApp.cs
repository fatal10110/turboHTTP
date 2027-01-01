// The minimal app of Tools~/unity/build-player.sh --minimal: the player whose linker output
// Tools~/unity/linker_types.py reports on (#863 #872 #1008 #1046 #1060 #1136). The script copies it into the
// throwaway project's Assets/TurboHttpSmoke/Minimal/ instead of the smoke, so it compiles into Assembly-CSharp.
// It uses only what those criteria name, and every other reference changes what the report measures:
// one GET through MetricsInterceptor (#1060) to a loopback server in this process, and one request built
// with WithJsonBody(string) (#1046). It opens no WebSocket and decodes no image or audio.
// At startup it logs "TURBOHTTP_SMOKE PASS minimal ..." or "TURBOHTTP_SMOKE FAIL ..." and quits (0/1).
// With TURBOHTTP_NO_BOOTSTRAP (--no-bootstrap) it makes the two registrations such a project makes itself.
using System;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Observability;
#if TURBOHTTP_NO_BOOTSTRAP
using TurboHTTP.Transport;
#if UNITY_ANDROID || UNITY_EDITOR
using TurboHTTP.Unity.Mobile.Android;
#endif
#endif
using UnityEngine;
using UnityEngine.Scripting;

public sealed class TurboHttpMinimalApp : MonoBehaviour
{
    private const string Marker = "TURBOHTTP_SMOKE";
    private const string LoopbackHost = "127.0.0.1";

#if TURBOHTTP_NO_BOOTSTRAP
    private const string Bootstrap = "off";

    [Preserve]
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void Register()
    {
        RawSocketTransport.EnsureRegistered();
#if UNITY_ANDROID || UNITY_EDITOR
        AndroidCleartextTrafficPolicy.EnsureRegistered();
#endif
    }
#else
    private const string Bootstrap = "on";
#endif

    private string _result;

    [Preserve]
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Run()
    {
        if (Application.isEditor)
            return;

        Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
        var host = new GameObject("TurboHttpMinimalApp");
        DontDestroyOnLoad(host);
        host.AddComponent<TurboHttpMinimalApp>();
    }

    private IEnumerator Start()
    {
        var run = SendAsync();
        while (!run.IsCompleted)
            yield return null;

        var passed = run.Status == TaskStatus.RanToCompletion;
        var failure = run.Exception?.GetBaseException();
        Debug.Log(passed
            ? Marker + " PASS minimal bootstrap=" + Bootstrap + " " + _result
            : Marker + " FAIL minimal bootstrap=" + Bootstrap + " " + failure?.GetType().Name + ": " + failure?.Message);
        Application.Quit(passed ? 0 : 1);
    }

    private async Task SendAsync()
    {
        // Android refuses cleartext by default from API 28: permit the loopback server only, as
        // TurboHttpSuspendRow does.
        var platformPolicy = CleartextTrafficPolicy.PlatformPolicy;
        if (!CleartextTrafficPolicy.IsPermitted(LoopbackHost, true))
            CleartextTrafficPolicy.PlatformPolicy = host => host == LoopbackHost || platformPolicy(host);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var served = AnswerOneRequestAsync(listener);
            var url = "http://" + LoopbackHost + ":" + ((IPEndPoint)listener.LocalEndpoint).Port + "/";
            var metrics = new MetricsInterceptor();
            using var client = new UHttpClient(new UHttpClientOptions
            {
                AllowCleartext = true,
                Interceptors = { metrics },
            });

            // Not sent: a GET carries no content (RFC 9110 Section 9.3.1). The call is what links the method.
            using (client.Post(url).WithJsonBody("{\"minimal\":true}"))
            {
            }

            using var response = await client.Get(url).WithTimeout(TimeSpan.FromSeconds(30)).SendBufferedAsync();
            response.EnsureSuccessStatusCode();
            await served;
            _result = "status=" + (int)response.StatusCode + " requests=" + metrics.Metrics.TotalRequests;
        }
        finally
        {
            listener.Stop();
        }
    }

    // One HTTP/1.1 exchange: reads the request's header section (bounded by the buffer), answers 200.
    private static async Task AnswerOneRequestAsync(TcpListener listener)
    {
        using var peer = await listener.AcceptTcpClientAsync();
        var stream = peer.GetStream();
        var head = new byte[8192];
        var length = 0;
        while (Encoding.ASCII.GetString(head, 0, length).IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
        {
            var read = await stream.ReadAsync(head, length, head.Length - length);
            if (read == 0)
                throw new InvalidOperationException("the request ended before its header section");

            length += read;
        }

        var answer = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        await stream.WriteAsync(answer, 0, answer.Length);
    }
}
