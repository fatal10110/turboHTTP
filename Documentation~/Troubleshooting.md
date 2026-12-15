# Troubleshooting Guide

Common issues and solutions for TurboHTTP.

## Common Issues

### Request Timeout

**Symptom:** Requests fail with `UHttpErrorType.Timeout`.

**Solutions:**
1.  **Increase Timeout:** `.WithTimeout(TimeSpan.FromSeconds(60))`
2.  **Network Check:** Verify device connectivity.
3.  **DNS Issues:** If DNS is slow, raise `UHttpClientOptions.ConnectionPool.DnsTimeoutMs` (and `ConnectTimeout`).
4.  **Mobile:** Mobile networks can be high latency; default timeout increases on mobile (45s), but you may need more.

### SSL/TLS Handshake Failures

**Symptom:** `UHttpErrorType.CertificateError` (the certificate was rejected), or a non-retryable `UHttpErrorType.Unknown` whose message names the TLS failure (for example a protocol version or cipher suite the server and client do not share, or a fatal TLS alert). `InvalidRequest` with a TLS message means the selected TLS backend is not in the build (for example `TlsBackend.BouncyCastle` without the BouncyCastle module).

**Solutions:**
1.  **HTTPS vs HTTP:** Ensure you aren't trying to speak HTTPS to an HTTP port (or vice versa).
2.  **Date/Time:** Check if the device clock is correct.
3.  **Cert Validity:** Verify the server certificate is valid and not expired.
4.  **Intermediates:** Ensure the server sends the full certificate chain.
5.  **iOS/Android:** Check if the OS trusts the specific CA signing the cert.

### JSON Deserialization Errors

**Symptom:** Exception when calling `.AsJson<T>()`.

**Solutions:**
1.  **DTO shape:** The default serializer is Unity's `JsonUtility`: mark the class `[Serializable]` and use public fields whose names match the JSON keys exactly. Properties (`{ get; set; }`), dictionary fields and anonymous types are not serialized.
2.  **Top-level arrays:** Deserialize a JSON array into `T[]`, not `List<T>`.
3.  **Other shapes:** Use `Dictionary<string, object>`, or register a full serializer with `JsonSerializer.SetDefault(...)` (see [JSON serializers](APIReference.md#json-serializers)).
4.  **Structure:** Verify the JSON response matches your class structure.
5.  **IL2CPP:** Ensure your DTO class isn't being stripped (see [Platform Notes](PlatformNotes.md)).

### "Cannot access a disposed object" on the second Play

With Enter Play Mode set to skip domain reload (the default for new projects from Unity 6.6), static fields keep their values between Play sessions, and TurboHTTP disposes the previous session's default transport when a new session starts.

A `UHttpClient` that uses the shared default transport (no `UHttpClientOptions.Transport`, and default `TlsBackend`, `ConnectionPool`, `Http2` and `Streaming` options) sends each request through the current default, so a client kept in a static field keeps working in the next session.

A client with its own transport keeps that transport, and the connections it opened, for its lifetime: one created with `UHttpClientOptions.Transport`, or with a non-default `TlsBackend`, `ConnectionPool`, `Http2` or `Streaming` option (the client then creates and owns a dedicated transport). TurboHTTP does not replace or dispose it between sessions, and if your code disposes it, the kept client fails with "Cannot access a disposed object". Create such clients once per session and dispose them when the next one starts:

```csharp
using System;
using TurboHTTP.Core;
using UnityEngine;

public static class Api
{
    private static UHttpClient _client;

    public static UHttpClient Client => _client ??= CreateClient();

    private static UHttpClient CreateClient()
    {
        var options = new UHttpClientOptions();
        options.ConnectionPool.ConnectionIdleTimeout = TimeSpan.FromMinutes(5);
        return new UHttpClient(options);
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetClient()
    {
        _client?.Dispose();
        _client = null;
    }
}
```

## Platform-Specific

### iOS

*   **"Cleartext ... is not permitted"**: You are trying to use `http://`, `ws://` or an `http://` proxy. Use HTTPS/WSS, or set `AllowCleartext = true` (ATS keys in Info.plist do not apply to TurboHTTP's raw sockets; see PlatformNotes, "Cleartext traffic").
*   **Background Timeout**: iOS apps have very limited execution time in background (~30s). Requests may be cut off. Background networking is experimental and needs the `TURBOHTTP_BACKGROUND_NETWORKING` define (PlatformNotes).

### Android

*   **"Cleartext ... is not permitted"**: Set `AllowCleartext = true` and permit the host in AndroidManifest.xml (`usesCleartextTraffic`) or the network security config (see PlatformNotes, "Cleartext traffic").
*   **Permission Denied**: Missing `android.permission.INTERNET`.

## Tools

### HTTP Monitor Window
If the HTTP Monitor (Window > TurboHTTP > HTTP Monitor) is empty:
1.  Ensure **Enable HTTP Monitor** is checked in Preferences -> TurboHTTP.
2.  Create your `UHttpClient` in `Awake` or `Start`, not in a field initializer or constructor of a `MonoBehaviour`. The client decides whether to install the monitor interceptor when it is constructed, and it can only do that while `Application.isPlaying` is true. A client built outside play mode (edit-mode scripts, editor tools or windows, edit-mode tests) is never monitored for the same reason. Unity can construct a component outside play mode and during deserialization, so a client built there is created without the monitor interceptor and the requests you watch are sent by a different, unmonitored client.

### Logging
Enable detailed logging to debug issues:

<!-- snippet: with UHttpClientOptions options = new UHttpClientOptions(); -->
```csharp
using TurboHTTP.Observability;

options.Interceptors.Insert(0, new LoggingInterceptor(Debug.Log, LoggingInterceptor.LogLevel.Detailed, logHeaders: true));
```

Sensitive header values are redacted by default, but logged bodies (`logBody: true`) are not redacted. See [Modules and manual registration](Modules/ModulesAndRegistration.md#http-monitor) for the HTTP Monitor settings.

### Library warnings on devices
Failures TurboHTTP swallows on purpose (background cache stores, dispose-time errors) appear as
`[TurboHTTP]` warnings in the Unity console and device logs. Route them elsewhere with
`TurboHttpDiagnostics.SetSink(...)` (see Modules/Core.md, "Diagnostics").
