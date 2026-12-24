# Testing Module

The `TurboHTTP.Testing` module provides mocking and record/replay tools for tests that need no network. It is opt-in: reference the `TurboHTTP.Testing` assembly from your test assembly (it is not auto-referenced).

## MockTransport

`MockTransport` answers requests from memory. Queue responses with `EnqueueResponse`, `EnqueueJsonResponse` or `EnqueueError`, or give it a handler; inspect what the client sent with `LastRequest`, `CapturedRequests` and `RequestCount`.

The mocks run the request through the same client as a real transport, but they are not a wire: there is no HTTP framing, so no HEAD, 204 or 304 body suppression and no request validation; responses are delivered buffered; and a one-shot (non-seekable) stream request body is not read by `MockTransport`. `RecordReplayTransport` in Replay mode delivers recorded entries without waiting, so only the caller's token applies there. Test timeouts and cancellation against the real transport when they matter.

**Deadlines and cancellation.** `MockTransport` honours `request.Timeout`: a deadline that expires during a queued delay, a custom handler, a body read or before delivery is reported as `UHttpException` with `UHttpErrorType.Timeout`. A cancelled token (already cancelled, or cancelled before the response is delivered) surfaces as `OperationCanceledException`, and a dispatch that was cancelled before it started is not counted in `RequestCount`.

**Capture retention.** `CapturedRequests` keeps the last `CaptureCapacity` requests (default 256; the oldest is dropped). `CaptureRequests = false` keeps none and leaves `LastRequest` unchanged. `ClearCapturedRequests()` empties the list.

**Captured bodies.** A buffered body is captured whole. A replayable stream, factory or file body is read for the capture, up to `MaxCapturedBodyBytes` (default 1 MiB). An incomplete capture carries `Metadata[MockTransport.CapturedBodyMetadataKey]` with the value `MockBodyCapture.Truncated`, or `MockBodyCapture.NotCaptured` for a one-shot stream or an unreadable body.

<!-- snippet: with System.Net.HttpStatusCode created = System.Net.HttpStatusCode.Created; -->
```csharp
using TurboHTTP.JSON;
using TurboHTTP.Testing;

var transport = new MockTransport();
transport.EnqueueJsonResponse(new MyDto { id = 1, name = "Alice" });
transport.EnqueueResponse(System.Net.HttpStatusCode.ServiceUnavailable);

using var client = new UHttpClient(new UHttpClientOptions { Transport = transport });

using var first = await client.Get("https://api.example.com/users/1").SendBufferedAsync();
MyDto dto = first.AsJson<MyDto>(); // [Serializable] DTO, see APIReference.md#json-serializers

using var second = await client.Get("https://api.example.com/users/1").SendBufferedAsync();
// second.StatusCode == 503: error statuses are normal responses.
```

## Mock server

`MockHttpServer` matches requests by method and path and produces responses with `MockResponseBuilder`. `CreateTransport()` returns the `IHttpTransport` to give to the client.

<!-- snippet: with System.Net.HttpStatusCode ok = System.Net.HttpStatusCode.OK; -->
```csharp
using TurboHTTP.Testing;

var server = new MockHttpServer();

server.When(TurboHTTP.Core.HttpMethod.POST, "/login")
    .Respond(r => r.Status(System.Net.HttpStatusCode.OK)
        .Json(new System.Collections.Generic.Dictionary<string, object> { ["token"] = "mock_token" }));

server.When(TurboHTTP.Core.HttpMethod.GET, "/data")
    .Respond(r => r.Status(System.Net.HttpStatusCode.InternalServerError));

var options = new UHttpClientOptions { Transport = server.CreateTransport() };
using var client = new UHttpClient(options);

using var response = await client.Post("https://api.example.com/login").SendBufferedAsync();
server.AssertReceived("/login", 1);
```

`Json(...)` serializes with the registered JSON serializer: anonymous types are not supported, so use a `Dictionary<string, object>` or a `[Serializable]` class with public fields (see [JSON serializers](../APIReference.md#json-serializers)).

Further route options: `Times(n)`, `Priority(n)`, `WithHeader`, `WithQuery`, `WithBody`, `WithJsonBody<T>` predicates (only malformed or mismatched JSON counts as "no match": a missing JSON module, a `T` the serializer does not support or a predicate that throws fails the request instead of silently not matching), `RespondSequence(...)` for a scripted series of responses, and `Delay(...)` on the response builder. `GetHistory()` lists the requests that arrived.

A route is published when `Respond` or `RespondSequence` is called; a `When(...)` without one matches nothing. Body predicates (`WithBody`, `WithJsonBody`), handlers (`MockRequestContext.Body`) and the history see stream, factory and one-shot bodies up to `MaxRequestBodyBytes` (default 1 MiB), and `MockRequestContext.IsBodyTruncated` reports a longer body. A one-shot stream body is consumed by the server's read.

## Record / Replay

`RecordReplayTransport` wraps a real transport. In `Record` mode it forwards requests and saves the traffic to a file; in `Replay` mode it answers from that file and never touches the network, which makes tests deterministic. `Passthrough` forwards without recording. Sensitive headers, query parameters, JSON fields and `multipart/form-data` form fields are redacted in the recording by default (`RecordReplayRedactionPolicy`).

<!-- snippet: with string path = "Assets/Tests/Recordings/FetchUser.json"; -->
```csharp
using TurboHTTP.Testing;
using TurboHTTP.Transport;

var transport = new RecordReplayTransport(new RawSocketTransport(), new RecordReplayTransportOptions
{
    Mode = RecordReplayMode.Replay,          // RecordReplayMode.Record the first time
    RecordingPath = path,
    MismatchPolicy = RecordReplayMismatchPolicy.Strict
});

// DisposeTransport = true: the client disposes the transport (and its inner RawSocketTransport)
// when it is disposed. Without it you own the transport and must dispose it yourself.
using var client = new UHttpClient(new UHttpClientOptions { Transport = transport, DisposeTransport = true });
using var response = await client.Get("https://api.example.com/user/1").SendBufferedAsync();

transport.SaveRecordings(); // in Record mode; also done when the transport is disposed (AutoFlushOnDispose), here by the client's Dispose
```

`RecordReplayMismatchPolicy.Warn` and `Relaxed` fall back to the inner transport for an unmatched request. Without an inner transport there is nothing to fall back to: the request fails as under `Strict`, after a log line.

What a recording holds:

- **Compressed bodies.** Below `DecompressionInterceptor` the recorder sees the encoded bytes, of requests as well as responses. A JSON, form or multipart body sent with `Content-Encoding: gzip`, `x-gzip` or `deflate` is decoded (bounded by `MaxRecordBytes`), redacted and stored decoded. A response is then stored without `Content-Encoding`, with `Content-Length` set to the stored length; a request keeps its `Content-Encoding` and `Content-Length` headers as sent, next to the decoded body. A JSON, form or multipart response with any other coding (`br`, `zstd`, ...) cannot be redacted, so the recording fails and `SaveRecordings` throws: drop that coding from `Accept-Encoding` while recording. A coded request body that cannot be decoded or parsed does not fail: it is stored as the redaction placeholder and is not compared (see below). A coded body without a `Content-Type` is decoded to be checked, under the same rules. A JSON, form, multipart or untyped response whose coding is cut, or fails its checksum (CRC32 or ISIZE for `gzip`, Adler-32 for a zlib-wrapped `deflate`), fails the recording like an unsupported coding; a failed exchange whose coding is cut is still recorded with its error. A cut request body is not checked like that: it is recorded as the part that the platform decodes, where that can be parsed. Other bodies are stored as received, coding included. The `Content-Length` of a response is rewritten whenever redaction changes its body.
- **Request matching.** The request-body part of the match key is an HMAC of the *redacted* body (decoded first when it was coded), so requests that differ only in redacted fields (a password, a token) match the same recording. The HMAC key is stored in the file so Replay can recompute keys; it hides nothing from someone holding the file. For the same reason, an `Authorization` or `Cookie` header opted into `MatchHeaderNames` is stored as an HMAC that a guess can be tested against: opt in only high-entropy values. A URL-valued match header (`Referer`, for example) enters the key redacted, as it is stored. The whole body is hashed. A replayable stream, file or factory body is hashed through a read session. Some bodies are not compared (`body-not-compared` in the key, in a log line and in the mismatch message), so such requests match whatever body they send: a non-replayable stream; a JSON, form or multipart body backed by a stream (without a `Content-Type`: one that is coded, starts like JSON, or is a form with a sensitive field); a coded JSON, form or multipart body that cannot be decoded or parsed; a body whose `Content-Type` names several media types, one of them redactable; a body without a media type that starts like JSON but cannot be parsed; and a form without a media type, with a sensitive field, that is not UTF-8. An uncoded body with one JSON, form or multipart type that cannot be parsed is compared by the placeholder instead, so all such bodies share a key. Replay needs the same `MaxRecordBytes` as Record for coded request bodies. Recordings written before this change (schema version 1, raw-body keys) still replay.
- **Redaction rules.** The default sensitive headers are the same as for logging and the HTTP Monitor: the exact default names plus every header whose name contains `auth`, `token`, `secret`, `session`, `signature` or `password`, or ends in `-key`. Set `RecordReplayRedactionPolicy.MatchSensitiveHeaderPatterns = false` to record headers that only the pattern matches (they stay redacted when listed in `HeaderNames`); an explicit `HeaderNames` list passed to the constructor keeps exact-name matching. Query parameter, JSON and form field names match ignoring case and the separators `_`, `-`, `.` and space, so `access-token` and `accessToken` match `access_token`. Form fields in a `multipart/form-data` body are redacted by name too; a multipart body that cannot be parsed is stored as `[REDACTED]`. The stored request URL has no fragment, and neither does a URL-valued header (for example `Location`). A query component without a key (`?SIGNEDTOKEN`) is stored, and matched, as the placeholder. A `RecordReplayRedactionPolicy` is copied when the transport is constructed, so changing it later has no effect, and a null `RedactedValue` falls back to `[REDACTED]`. A body is redacted according to its `Content-Type`. One without a media type that starts like a JSON object or array is treated as JSON. One that is a form with a sensitive field is redacted as a form: text (no control byte except tab, CR and LF) that does not start with `{`, `[` or `<`, whose first name holds no whitespace, and in which one of the `&`-separated pairs has a `=` and a sensitive name. Any other body without a media type is stored as it is. A body whose `Content-Type` names several media types, one of them redactable, is stored as `[REDACTED]`. `Content-Digest`, `Repr-Digest`, `Digest` and `Content-MD5` are dropped when the stored body is not the one that was sent, or when the recorder has not read the whole body and its type may need redaction. The response of a failed exchange (the transport reported an error; a 4xx or 5xx response is not one) keeps none of these headers, whatever its media type.
- **Upgrading.** A recording made before these rules may hold raw multipart form fields or unredacted query values such as `access-token`, and it no longer matches strictly because the match key is computed from the redacted request. Record such a recording again; the old file also still contains the secrets. A recording whose match headers list a header that the pattern now redacts must be recorded again as well. Record again too for request bodies over 1 MiB, for stream, file or factory request bodies, and for URLs with a key-less query component: their match keys are computed differently now. A JSON request or response body in which a repeated name replaces a member that holds a sensitive field was stored as received, secret included, when nothing else in it was redacted: record such a recording again too. The body is now stored without the replaced member, so a recording (schema version 2) with such a request body no longer matches strictly.
- **Upgrading: untyped bodies, coded request bodies and header secrets.** Schema version 1 files keep replaying; only the mismatch message changed: it shows `[REDACTED]` where it showed a raw header value or body hash. A file without the stored HMAC key (`KeySalt`) still matches a raw sensitive header value, and no longer shows it. A version 2 file no longer matches under `Strict` (`Relaxed` still finds it by method and URL) for a request with any of these:
  - an uncoded JSON body without a media type that held a redacted field;
  - a JSON-shaped body without a media type that cannot be parsed, or a body with several media types, one of them redactable;
  - a coded JSON, form or multipart body;
  - a coded body without a media type that is JSON or cannot be decoded, or a stream-backed body without a media type that is coded or JSON;
  - with a custom policy that has query names but no JSON names, a coded body without a media type that is stream-backed or cannot be decoded, whatever it holds;
  - a form without a media type that holds a sensitive field, in memory (coded or not) or backed by a stream;
  - a match header you opted in that is URL-valued and holds something redactable, or that is a digest of a body which redaction or decoding changes (or of a stream-backed body that is not read and may need redaction).

  Record these again and delete the old file: except for coded bodies with a type, it may still hold the secret itself. So may a recording with a response that is such a form without a media type: it was stored as received, so record it again too.
- **Size.** `MaxRecordBytes` (default 16 MB) limits each response; a larger one fails the request and the recording. It also limits the decoded size of a coded request body: above it the request is not compared and is recorded as the placeholder, without failing. `MaxTotalRecordBytes` (off by default) limits the stored request and response body bytes of the whole recording, counted after decoding and redaction: an exchange that does not fit fails its request, is not recorded, and makes `SaveRecordings` throw without writing a file. A save goes through a temporary file next to the recording, so a failed save keeps the previous one (the directory must allow new files, and a recording path that is a symbolic link is replaced, not written through). Replay loads any file Record wrote, including one above the 16 MiB limit that `LiteJsonSerializer` applies to network JSON.
- **JSON.** Recording files are written and read with the built-in `LiteJsonSerializer`, whatever `JsonSerializer.SetDefault` installed.

Use these tools in an NUnit test assembly (`TurboHTTP.Testing` referenced); the recording path is relative to the project.
