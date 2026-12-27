#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)


using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.SecureProtocol.Org.BouncyCastle.Security;
using TurboHTTP.SecureProtocol.Org.BouncyCastle.Tls;
using TurboHTTP.SecureProtocol.Org.BouncyCastle.Tls.Crypto.Impl.BC;
using TurboHTTP.Transport.Internal;
using TurboHTTP.Transport.Tls;
using UnityEngine.Scripting;

namespace TurboHTTP.Transport.BouncyCastle
{
    /// <summary>
    /// TLS provider using BouncyCastle pure C# implementation.
    /// Pure managed code, so it needs no platform TLS or ALPN support and compiles for IL2CPP/AOT.
    /// Certificate validation uses the platform verifier: Linux has none (every certificate would be
    /// rejected, so <see cref="TlsProviderSelector"/> refuses this backend there, #934), and the macOS,
    /// iOS and Android verifiers are not device-validated (iOS IL2CPP stalls: #447).
    /// </summary>
    [Preserve]  // Registered with TlsProviderSelector by BouncyCastleModuleRegistration at startup
    internal sealed class BouncyCastleTlsProvider : ITlsProvider, IBuiltInTlsProvider
    {
        public static readonly BouncyCastleTlsProvider Instance = new();

        private readonly int _handshakeTimeoutMillis;

        public string ProviderName => "BouncyCastle";

        /// <inheritdoc />
        public TlsBackend Backend => TlsBackend.BouncyCastle;

        private BouncyCastleTlsProvider()
            : this(TurboTlsClient.DefaultHandshakeTimeoutMillis)
        {
        }

        /// <summary>
        /// A provider with a non-default handshake bound. Production code uses <see cref="Instance"/>;
        /// tests reach this constructor by reflection (the test assembly does not reference this one).
        /// </summary>
        [Preserve]
        internal BouncyCastleTlsProvider(int handshakeTimeoutMillis)
        {
            if (handshakeTimeoutMillis <= 0)
                throw new ArgumentOutOfRangeException(nameof(handshakeTimeoutMillis));
            _handshakeTimeoutMillis = handshakeTimeoutMillis;
        }

        public bool IsAlpnSupported() => true;  // Always supported

        /// <summary>
        /// Wrap a raw TCP stream with TLS using BouncyCastle.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The handshake and all later I/O use the inner stream's async API through
        /// <see cref="BouncyCastleTlsStream"/> (BouncyCastle in non-blocking mode), so no thread
        /// blocks on socket I/O whatever the inner stream is (NetworkStream, SAEA or poll/select).
        /// The returned stream is full duplex: a pending read never delays a write.
        /// </para>
        /// <para>
        /// Cancellation disposes <paramref name="innerStream"/>, which normally fails any pending
        /// I/O, and surfaces as <see cref="OperationCanceledException"/>. The dispose runs after the
        /// abandon race, never inside a token callback: a socket stream's Dispose
        /// may wait for in-flight completions, and the thread that calls
        /// <see cref="CancellationTokenSource.Cancel()"/> (often the main thread) must not run it (#905). On any failure, including
        /// the argument checks, the inner stream is disposed (ITlsProvider ownership rule, #933). The call does not wait for the handshake to notice the dispose: Mono
        /// and IL2CPP may never end a pending read after its stream was disposed (#344), so the
        /// handshake is raced against the token and the deadline and abandoned when either fires.
        /// The abandoned handshake keeps running on the disposed stream until its pending I/O ends;
        /// its outcome is observed and discarded, and the stream is never handed to the caller.
        /// </para>
        /// <para>
        /// The whole handshake is bounded by the provider's handshake deadline
        /// (<see cref="TurboTlsClient.DefaultHandshakeTimeoutMillis"/>, 30 s by default, #142): at the deadline the handshake is abandoned the same way, so a
        /// peer that never answers or trickles records cannot hold the connection, and the failure
        /// surfaces as a retryable <see cref="IOException"/> whose inner exception is a
        /// <see cref="TimeoutException"/>. BouncyCastle checks its own handshake timeout only in
        /// blocking mode, which this provider does not use. The deadline is independent of the
        /// connect timeout (which ends when the socket is connected) and of the request timeout
        /// (<paramref name="ct"/>), which still applies: the effective bound is the smaller one.
        /// Certificate evaluation runs inside the handshake, on a verifier thread and never on a pool
        /// thread (#923). A cancel or deadline during it abandons the handshake at once like any other;
        /// the evaluation goes on until its own bound (no revocation check, no network fetch, the platform
        /// verifier call limited by <c>PlatformVerifierLimits</c>, #33, #248) and its verdict is discarded.
        /// </para>
        /// <para>
        /// A fatal TLS alert (sent or received) that reports a certificate, negotiation or protocol
        /// verdict throws <see cref="TlsHandshakeException"/> (not retryable) whose category the alert
        /// decides (<see cref="ClassifyAlert"/>) and whose message carries the reason the sender gave
        /// (#906); transient alerts such as internal_error and transport failures throw
        /// <see cref="IOException"/>.
        /// </para>
        /// </remarks>
        public async Task<TlsResult> WrapAsync(
            Stream innerStream,
            string host,
            string[] alpnProtocols,
            CancellationToken ct)
        {
            try
            {
                return await WrapCoreAsync(innerStream, host, alpnProtocols, ct).ConfigureAwait(false);
            }
            catch when (innerStream != null)
            {
                // Ownership rule: every failure disposes the inner stream; the paths below that already
                // did are unaffected (Dispose is idempotent).
                DisposeStream(innerStream);
                throw;
            }
        }

        private async Task<TlsResult> WrapCoreAsync(
            Stream innerStream,
            string host,
            string[] alpnProtocols,
            CancellationToken ct)
        {
            if (innerStream == null)
                throw new ArgumentNullException(nameof(innerStream));
            if (string.IsNullOrEmpty(host))
                throw new ArgumentNullException(nameof(host));

            ct.ThrowIfCancellationRequested();

            // On cancellation or at the deadline the abandon race below ends the wait, and the catch
            // disposes the inner stream, which fails a pending read/write inside the handshake. No
            // token callback disposes it (#905): a callback runs on the thread that calls Cancel()
            // (the caller's, often the main thread, or the deadline timer), and a socket stream's
            // Dispose may block there waiting for in-flight completions (SAEA, poll/select). The race's
            // signal completes asynchronously, so the catch never runs inside Cancel().
            using var deadline = new CancellationTokenSource();
            // Fires on either; the catch below tells them apart (caller cancel first).
            using var abandon = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

            var secureStream = new BouncyCastleTlsStream(innerStream);
            TlsResult result;
            try
            {
                deadline.CancelAfter(_handshakeTimeoutMillis);

                // Start on a pool thread: Connect() generates key shares (CPU work) before the
                // first await, and the caller may be a thread that must not run it.
                Task<TlsResult> handshake = Task.Run(
                    () => HandshakeAsync(secureStream, host, alpnProtocols),
                    CancellationToken.None);

                // The dispose in the catch may never end the pending read on Mono and IL2CPP (#344):
                // do not wait for the handshake to notice it. An abandoned handshake is observed (a
                // late fault never goes unobserved), its result, if any, is discarded, and the inner
                // stream is disposed again (idempotent) once it ends.
                result = await AbandonableTask.WaitAsync(handshake, abandon.Token, innerStream)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ct.IsCancellationRequested || deadline.IsCancellationRequested)
            {
                // One clause: under IL2CPP an exception thrown by an earlier clause of a filtered try is
                // caught by a later one, which turned a caller cancel into a timeout (#320).
                // The first dispose on the cancel and deadline paths: it fails the abandoned
                // handshake's pending I/O (WrapAsync's catch and the abandoned handshake's observer
                // repeat it; Dispose is idempotent). Through the TLS stream, so its pooled buffers are
                // released even when the abandoned handshake never ends (#909).
                secureStream.Abort();
                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException("TLS handshake was canceled.", ct);

                throw CreateHandshakeTimeout(ex);
            }

            if (ct.IsCancellationRequested)
            {
                // Canceled after the handshake finished: the caller gave up, so the result is
                // discarded (disposing it disposes the inner stream).
                result.SecureStream.Dispose();
                throw new OperationCanceledException("TLS handshake was canceled.", ct);
            }

            if (deadline.IsCancellationRequested)
            {
                // Same race with the deadline.
                result.SecureStream.Dispose();
                throw CreateHandshakeTimeout(null);
            }

            return result;
        }

        private static void DisposeStream(object state)
        {
            try { ((Stream)state).Dispose(); } catch { }
        }

        private Exception CreateHandshakeTimeout(Exception inner)
        {
            string message = $"TLS handshake timed out after {_handshakeTimeoutMillis} ms.";
            return new IOException(message, new TimeoutException(message, inner));
        }

        private async Task<TlsResult> HandshakeAsync(
            BouncyCastleTlsStream secureStream,
            string host,
            string[] alpnProtocols)
        {
            var crypto = new BcTlsCrypto(HandshakeRandom.GetReseeded());
            var client = new TurboTlsClient(crypto, host, alpnProtocols ?? Array.Empty<string>());

            try
            {
                // Cancellation and the deadline work through the abandon race in WrapCoreAsync,
                // whose catch disposes the inner stream; no token is passed down, so a cancel
                // never leaves a half-written record.
                await secureStream.HandshakeAsync(client).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The stream already disposed the inner stream.
                var mapped = MapHandshakeFailure(ex);
                if (mapped == null)
                    throw;
                throw mapped;
            }

            return new TlsResult(
                secureStream: secureStream,
                negotiatedAlpn: client.NegotiatedAlpn,
                tlsVersion: client.NegotiatedVersion ?? "Unknown",
                cipherSuite: client.NegotiatedCipherSuite,
                providerName: ProviderName);
        }

        /// <summary>
        /// The one generator every handshake shares (#909). Safe to share: a <see cref="SecureRandom"/> created
        /// this way is a DigestRandomGenerator, which locks every seed and output call. A nested type, so it is
        /// created by the first handshake and not when the provider is registered at startup.
        /// </summary>
        private static class HandshakeRandom
        {
            // 256 bits.
            private const int SeedBytes = 32;

            private static readonly SecureRandom Shared = new SecureRandom();

            /// <summary>
            /// The generator with fresh operating-system entropy mixed in, which only adds to its state. Each
            /// handshake used to seed its own generator; this keeps a disclosed state from predicting the keys
            /// of later handshakes.
            /// </summary>
            internal static SecureRandom GetReseeded()
            {
                Shared.SetSeed(Shared.GenerateSeed(SeedBytes));
                return Shared;
            }
        }

        /// <summary>
        /// Classifies a handshake failure. Returns null when <paramref name="ex"/> is already the
        /// right exception (a transport <see cref="IOException"/>).
        /// </summary>
        internal static Exception MapHandshakeFailure(Exception ex)
        {
            switch (ex)
            {
                case TlsFatalAlertReceived received:
                    return MapFatalAlert(received.AlertDescription, "received from", ex);
                case TlsFatalAlert sent:
                    return MapFatalAlert(sent.AlertDescription, "sent to", ex);
                case IOException _:
                    return null;
                default:
                    return new IOException("TLS handshake failed", ex);
            }
        }

        private static Exception MapFatalAlert(short alertDescription, string direction, Exception ex)
        {
            string message =
                $"TLS handshake failed: fatal alert {AlertDescription.GetText(alertDescription)} {direction} the server";
            // The reason this client gave for an alert it sent (host-name mismatch, untrusted chain,
            // "unsupported on Linux") belongs in the message the caller sees, not only in the cause.
            string detail = AlertDetail(alertDescription, ex);
            if (detail != null)
                message += ": " + detail;

            var category = ClassifyAlert(alertDescription);
            return category.HasValue
                ? new TlsHandshakeException(category.Value, message, ex)
                : new IOException(message, ex);
        }

        /// <summary>
        /// The detail text of a fatal alert: BouncyCastle formats a <see cref="TlsFatalAlert"/>
        /// message as "description(code); detail". Null when the alert carries none (an alert
        /// received from the server never does).
        /// </summary>
        internal static string AlertDetail(short alertDescription, Exception alert)
        {
            string text = alert?.Message;
            string prefix = AlertDescription.GetText(alertDescription) + "; ";
            if (text == null || text.Length <= prefix.Length || !text.StartsWith(prefix, StringComparison.Ordinal))
                return null;
            return text.Substring(prefix.Length);
        }

        /// <summary>
        /// The category of a non-transient alert (#906), null for a transient one
        /// (<see cref="IsNonTransientAlert"/>). Certificate: the alerts RFC 8446 section 6.2 and
        /// RFC 5246 section 7.2.2 define for a certificate (or its status) that was missing, rejected,
        /// expired, revoked, unknown or untrusted, and access_denied (the peer's identity was refused);
        /// every verdict of <c>TurboTlsAuthentication</c> is one of them. Every other non-transient
        /// alert is a negotiation failure: version, cipher suite, extension, ALPN, PSK, message
        /// format and handshake cryptography (decrypt_error).
        /// </summary>
        internal static TlsFailureCategory? ClassifyAlert(short alertDescription)
        {
            if (!IsNonTransientAlert(alertDescription))
                return null;

            switch (alertDescription)
            {
                case AlertDescription.no_certificate:
                case AlertDescription.bad_certificate:
                case AlertDescription.unsupported_certificate:
                case AlertDescription.certificate_revoked:
                case AlertDescription.certificate_expired:
                case AlertDescription.certificate_unknown:
                case AlertDescription.unknown_ca:
                case AlertDescription.access_denied:
                case AlertDescription.certificate_unobtainable:
                case AlertDescription.bad_certificate_status_response:
                case AlertDescription.bad_certificate_hash_value:
                case AlertDescription.certificate_required:
                    return TlsFailureCategory.Certificate;
                default:
                    return TlsFailureCategory.Negotiation;
            }
        }

        /// <summary>
        /// True for alerts that report a certificate, negotiation or protocol verdict
        /// (RFC 8446 section 6.2, RFC 5246 section 7.2.2): repeating the same handshake gets the
        /// same answer. Record-layer corruption, internal_error, user_canceled and unknown codes
        /// stay transient network errors.
        /// </summary>
        internal static bool IsNonTransientAlert(short alertDescription)
        {
            switch (alertDescription)
            {
                case AlertDescription.unexpected_message:
                case AlertDescription.handshake_failure:
                case AlertDescription.no_certificate:
                case AlertDescription.bad_certificate:
                case AlertDescription.unsupported_certificate:
                case AlertDescription.certificate_revoked:
                case AlertDescription.certificate_expired:
                case AlertDescription.certificate_unknown:
                case AlertDescription.illegal_parameter:
                case AlertDescription.unknown_ca:
                case AlertDescription.access_denied:
                case AlertDescription.decode_error:
                case AlertDescription.decrypt_error:
                case AlertDescription.export_restriction:
                case AlertDescription.protocol_version:
                case AlertDescription.insufficient_security:
                case AlertDescription.inappropriate_fallback:
                case AlertDescription.missing_extension:
                case AlertDescription.unsupported_extension:
                case AlertDescription.certificate_unobtainable:
                case AlertDescription.unrecognized_name:
                case AlertDescription.bad_certificate_status_response:
                case AlertDescription.bad_certificate_hash_value:
                case AlertDescription.unknown_psk_identity:
                case AlertDescription.certificate_required:
                case AlertDescription.no_application_protocol:
                    return true;
                default:
                    return false;
            }
        }
    }
}
