#pragma warning disable UAL0010, UAL0013 // Unity 6.7 domain-reload analyzer (#1327)
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Tls
{
    /// <summary>
    /// TLS provider using System.Net.Security.SslStream.
    /// Calls the .NET Standard 2.1 ALPN API (<see cref="SslClientAuthenticationOptions"/>,
    /// <see cref="SslApplicationProtocol"/>) directly, without reflection (#303): the static call
    /// sites make IL2CPP generate <c>List&lt;SslApplicationProtocol&gt;</c> and keep the members.
    /// If building the options still fails on a runtime
    /// (missing AOT code or metadata), TLS works without ALPN (HTTP/1.1 fallback).
    /// Unity's runtimes (Editor and players) build the options but ignore them and cannot report
    /// a negotiated protocol (mono#12880), so they count as having no ALPN: HTTP/2 there needs the
    /// BouncyCastle provider.
    /// ALPN is a negotiation (RFC 7301): when the caller also offers "http/1.1", a runtime
    /// without ALPN performs a plain handshake and reports no negotiated protocol (HTTP/1.1).
    /// Only a request that cannot fall back to HTTP/1.1 (e.g. "h2" alone) fails without ALPN.
    /// The offered protocol versions depend on the runtime (<see cref="HandshakeProtocols"/>):
    /// TLS 1.2 and 1.3 on .NET (CoreCLR), the choice of the TLS stack on Unity's Mono and IL2CPP.
    /// Everywhere, a negotiated version below TLS 1.2 is rejected after the handshake.
    /// </summary>
    /// <remarks>
    /// TLS closure (#926): the returned stream is the SslStream itself, which reports a TCP close
    /// after a complete record as a 0-byte read whether or not close_notify arrived; only a close
    /// inside a record fails the read (recorded on .NET 8, SslStreamTruncationTests). So this backend
    /// cannot tell an HTTP/1.1 body delimited by connection close (RFC 9112 section 6.3, rule 8) from
    /// one truncated by an injected TCP FIN, and returns it as complete: such bodies are
    /// unverifiable here (RFC 9112 section 9.8, RFC 8446 section 6.1). Bodies framed by
    /// Content-Length or chunked coding are unaffected, since their framing detects the cut. The
    /// BouncyCastle backend requires close_notify and fails a truncated close-delimited body.
    /// </remarks>
    internal sealed class SslStreamTlsProvider : ITlsProvider, IBuiltInTlsProvider
    {
        private const string Http11Protocol = AlpnProtocols.Http11;

        // SslProtocols.Tls13 by value: the member is missing from older target profiles.
        private const SslProtocols Tls13 = (SslProtocols)0x3000;

        /// <summary>
        /// Protocol versions passed to every handshake, chosen once per process by
        /// <see cref="SelectHandshakeProtocols"/>. The TLS 1.2 floor is also enforced after the
        /// handshake by <see cref="EnsureMinimumTlsVersion"/>.
        /// </summary>
        internal static readonly SslProtocols HandshakeProtocols = DetectHandshakeProtocols();

        private static readonly string[] EmptyAlpnProtocols = Array.Empty<string>();
        public static readonly SslStreamTlsProvider Instance = new();

        // Test seam: a provider that behaves as if the runtime had no ALPN APIs.
        private readonly bool _alpnDisabled;

        // Bound of the whole handshake (#925), the same default as the BouncyCastle provider.
        private readonly int _handshakeTimeoutMillis = TlsHandshakeTimeout.DefaultMillis;

        private SslStreamTlsProvider() { }

        /// <summary>
        /// Test-only constructor. <paramref name="simulateNoAlpn"/> makes this instance behave as
        /// if the runtime exposed no SslStream ALPN APIs.
        /// </summary>
        internal SslStreamTlsProvider(bool simulateNoAlpn)
        {
            _alpnDisabled = simulateNoAlpn;
        }

        /// <summary>
        /// Test-only constructor: a provider whose handshake bound is
        /// <paramref name="handshakeTimeoutMillis"/> instead of
        /// <see cref="TlsHandshakeTimeout.DefaultMillis"/> (#925).
        /// </summary>
        internal SslStreamTlsProvider(int handshakeTimeoutMillis)
        {
            if (handshakeTimeoutMillis <= 0)
                throw new ArgumentOutOfRangeException(nameof(handshakeTimeoutMillis));
            _handshakeTimeoutMillis = handshakeTimeoutMillis;
        }

        // Test seam (#171, #172): replaces the authentication call (ALPN or plain) so a test can
        // drive a handshake that throws or never completes. Non-null also counts as ALPN support.
        private readonly Func<SslStream, CancellationToken, Task> _handshakeOverride;

        /// <summary>
        /// Test-only constructor. <paramref name="handshakeOverride"/> runs instead of the single
        /// <c>AuthenticateAsClientAsync</c> call: on the ALPN path unless
        /// <paramref name="simulateNoAlpn"/> selects the plain path. <paramref name="handshakeTimeoutMillis"/>
        /// is the handshake bound (#925).
        /// </summary>
        internal SslStreamTlsProvider(
            bool simulateNoAlpn,
            Func<SslStream, CancellationToken, Task> handshakeOverride,
            int handshakeTimeoutMillis = TlsHandshakeTimeout.DefaultMillis)
            : this(handshakeTimeoutMillis)
        {
            _alpnDisabled = simulateNoAlpn;
            _handshakeOverride = handshakeOverride ?? throw new ArgumentNullException(nameof(handshakeOverride));
        }

        public string ProviderName => "SslStream";

        /// <inheritdoc />
        public TlsBackend Backend => TlsBackend.SslStream;

        // Set once by the type initializer: true when this runtime can build the ALPN options
        // (the same builder every connection uses; false when it throws, #303) and can report the
        // negotiated protocol (false where reading it throws PlatformNotSupportedException).
        private static readonly bool _alpnSupported;

        // Cached so WrapAsync allocates no delegate per connection.
        private static readonly Func<string, string[], object> s_buildAlpnOptions = BuildAlpnOptionsObject;

        static SslStreamTlsProvider()
        {
            _alpnSupported = ProbeAlpnOptions() && ProbeNegotiatedProtocol();
        }

        // Part of the type initializer, so it must not throw: an unknown runtime gets None.
        private static SslProtocols DetectHandshakeProtocols()
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR
            // UnityTls, whatever class library the player is built with.
            return SslProtocols.None;
#else
            try
            {
                return SelectHandshakeProtocols(RuntimeInformation.FrameworkDescription);
            }
            catch (Exception)
            {
                return SslProtocols.None;
            }
#endif
        }

        /// <summary>
        /// The versions to offer on the runtime that <paramref name="frameworkDescription"/>
        /// (<see cref="RuntimeInformation.FrameworkDescription"/>) names.
        /// <para>
        /// .NET 5 and newer (".NET" plus a version): TLS 1.2 and 1.3. With
        /// <see cref="SslProtocols.None"/> the operating system decides, and Schannel may still
        /// offer TLS 1.1 (#1996), which a client must not negotiate (RFC 8996 section 5). An
        /// operating system without TLS 1.3 then offers TLS 1.2 only; the flag does not fail there.
        /// </para>
        /// <para>
        /// Everything else, Unity's Mono included: <see cref="SslProtocols.None"/>, because its TLS
        /// stack (UnityTls) may not know the TLS 1.3 flag. The stack picks the version, and only
        /// <see cref="EnsureMinimumTlsVersion"/> enforces the floor.
        /// </para>
        /// </summary>
        internal static SslProtocols SelectHandshakeProtocols(string frameworkDescription)
        {
            // .NET drops the version when its core library carries none. ".NET Framework", ".NET Core"
            // and ".NET Native" are older runtimes and have a letter where the version would be.
            const string prefix = ".NET ";
            bool isDotNet = string.Equals(frameworkDescription, ".NET", StringComparison.Ordinal) ||
                (frameworkDescription != null &&
                 frameworkDescription.Length > prefix.Length &&
                 frameworkDescription.StartsWith(prefix, StringComparison.Ordinal) &&
                 frameworkDescription[prefix.Length] >= '0' && frameworkDescription[prefix.Length] <= '9');
            return isDotNet ? SslProtocols.Tls12 | Tls13 : SslProtocols.None;
        }

        // A type initializer must never throw: any failure only means "no ALPN" (HTTP/1.1 fallback,
        // or PlatformNotSupportedException for an offer without http/1.1), never weaker TLS.
        private static bool ProbeAlpnOptions()
        {
            try
            {
                return BuildAlpnOptionsObject("localhost", AlpnProtocols.H2AndHttp11) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // A runtime that accepts the ALPN options but ignores them throws
        // PlatformNotSupportedException when the result is read (Unity's Mono class library,
        // mono#12880): the extension never reaches the wire, so it can never select h2. The read
        // happens on a stream that never handshakes, so the probe touches no socket. The inner
        // stream is a MemoryStream: .NET rejects Stream.Null as an SslStream inner stream
        // (ArgumentNullException), which would read as "no ALPN" on every runtime.
        private static bool ProbeNegotiatedProtocol()
        {
            try
            {
                using var probe = new SslStream(new MemoryStream());
                return ReportsNegotiatedProtocol(() => ReadNegotiatedProtocol(probe));
            }
            catch (Exception)
            {
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ReadNegotiatedProtocol(SslStream sslStream)
        {
            _ = sslStream.NegotiatedApplicationProtocol;
        }

        /// <summary>
        /// Whether a runtime reports the ALPN result, judged by one read of
        /// <c>NegotiatedApplicationProtocol</c> before any handshake: a value, or
        /// <see cref="InvalidOperationException"/> (not authenticated yet), means it does;
        /// <see cref="PlatformNotSupportedException"/> means it has no ALPN. Any other failure
        /// also counts as no ALPN (HTTP/1.1), never as weaker TLS.
        /// </summary>
        internal static bool ReportsNegotiatedProtocol(Action readNegotiatedProtocol)
        {
            try
            {
                readNegotiatedProtocol();
                return true;
            }
            catch (PlatformNotSupportedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public bool IsAlpnSupported() => (_alpnSupported || _handshakeOverride != null) && !_alpnDisabled;

        /// <summary>
        /// Performs the handshake. Ownership (ITlsProvider remarks, #933): every failure disposes
        /// <paramref name="innerStream"/>, including the argument and ALPN checks that run before the
        /// <see cref="SslStream"/> exists. Failures are classified (#906): a handshake that cannot
        /// succeed when repeated throws <see cref="TlsHandshakeException"/>, transport failures stay
        /// <see cref="IOException"/>, cancellation stays <see cref="OperationCanceledException"/>.
        /// The whole handshake is bounded by <see cref="TlsHandshakeTimeout.DefaultMillis"/> (#925),
        /// the BouncyCastle provider's bound, whatever the inner stream is (a socket or a CONNECT
        /// tunnel): at the deadline the handshake is abandoned, the SslStream and
        /// <paramref name="innerStream"/> are disposed, and the failure is a retryable
        /// <see cref="IOException"/> whose inner exception is a <see cref="TimeoutException"/>.
        /// A selected protocol the caller did not offer fails the handshake (RFC 7301 section 3.2,
        /// <see cref="EnsureOfferedProtocol"/>).
        /// Every handshake records the SslStream viability diagnostics here, whoever calls it (the
        /// pool, a CONNECT tunnel, the WebSocket transport, #935): a success marks SslStream viable, a
        /// platform-level failure (<see cref="TlsProviderSelector.IsPlatformTlsException"/>) marks it
        /// known broken until the next success. No outcome changes which provider is used.
        /// </summary>
        public async Task<TlsResult> WrapAsync(
            Stream innerStream,
            string host,
            string[] alpnProtocols,
            CancellationToken ct)
        {
            // One per handshake: records whether the certificate callback rejected the chain, the only
            // evidence that tells a certificate verdict from any other AuthenticationException.
            var certificateCheck = new CertificateCheck();
            TlsResult result;
            try
            {
                result = await WrapCoreAsync(innerStream, host, alpnProtocols, certificateCheck, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (innerStream != null)
                {
                    try { innerStream.Dispose(); } catch { }
                }

                var classified = ClassifyHandshakeFailure(ex, certificateCheck.RejectedErrors);
                TlsProviderSelector.RecordSslStreamHandshakeFailure(classified ?? ex);
                if (classified == null)
                    throw;
                throw classified;
            }

            TlsProviderSelector.MarkSslStreamViable();
            return result;
        }

        private async Task<TlsResult> WrapCoreAsync(
            Stream innerStream,
            string host,
            string[] alpnProtocols,
            CertificateCheck certificateCheck,
            CancellationToken ct)
        {
            if (innerStream == null)
                throw new ArgumentNullException(nameof(innerStream));
            if (string.IsNullOrEmpty(host))
                throw new ArgumentNullException(nameof(host));

            ct.ThrowIfCancellationRequested();

            // RFC 6066 section 3 (#142): A-label for IDN names, bare address for IP literals (the
            // platform omits SNI for an address). Also the name the certificate is matched against:
            // certificates carry A-labels (RFC 5280 section 7.2) and unbracketed addresses.
            host = TlsHostName.ToTargetHost(host);

            alpnProtocols ??= EmptyAlpnProtocols;
            bool alpnSupported = IsAlpnSupported();
            bool http11Offered = OffersProtocol(alpnProtocols, Http11Protocol);
            bool useAlpn = ShouldNegotiateAlpn(alpnProtocols, alpnSupported);

            // The ALPN decision is final before the SslStream exists (#171). Building the options
            // touches no socket, so a failure here (missing AOT code or metadata, #303) happens
            // before any byte reaches the wire: with http/1.1 offered the handshake runs without
            // ALPN (RFC 7301 section 3.1), otherwise the requested protocol cannot be negotiated.
            // Held as object so this method never names the options type itself.
            object alpnOptions = null;
            if (useAlpn && _handshakeOverride == null)
            {
                alpnOptions = ResolveAlpnOptions(s_buildAlpnOptions, host, alpnProtocols, http11Offered);
                useAlpn = alpnOptions != null;
            }

            using var deadline = new CancellationTokenSource();
            // Fires on either; the catch below tells them apart (caller cancel first).
            using var abandon = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

            var sslStream = new SslStream(
                innerStream,
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: certificateCheck.Callback);

            try
            {
                // Exactly one authentication call per SslStream (#171): whatever the handshake
                // throws (AuthenticationException, IOException, InvalidOperationException for a
                // stream-state error) propagates, and the catch below disposes the stream. A
                // second ClientHello on a used stream is not a TLS retry (RFC 8446, RFC 5246).
                //
                // The plain overload takes no CancellationToken, and a runtime may ignore the token
                // of the ALPN overload. AbandonableTask returns as soon as ct or the handshake
                // deadline fires and observes the abandoned handshake, which ends when the catch
                // below disposes the stream (#172). The deadline (#925) is the BouncyCastle
                // provider's bound: a peer that accepts TCP and never answers cannot hold the
                // connection for the whole request timeout.
                deadline.CancelAfter(_handshakeTimeoutMillis);
                Task authTask = StartAuthentication(sslStream, host, useAlpn, alpnOptions, abandon.Token);
                try
                {
                    await AbandonableTask.WaitAsync(authTask, abandon.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ct.IsCancellationRequested || deadline.IsCancellationRequested)
                {
                    // One clause (IL2CPP, #320). The caller's cancel wins over the deadline.
                    if (ct.IsCancellationRequested)
                        throw new OperationCanceledException("TLS handshake was canceled.", ex, ct);

                    throw TlsHandshakeTimeout.Create(_handshakeTimeoutMillis, ex);
                }

                // TLS 1.2 floor: where HandshakeProtocols is None the TLS stack chose the version.
                // Throws inside the try so the catch below disposes the SslStream.
                var negotiatedProtocol = sslStream.SslProtocol;
                EnsureMinimumTlsVersion(negotiatedProtocol);

                // RFC 6125 1.7.2: an IP host needs an iPAddress SAN. The platform check passed, but
                // some platforms also accept a dNSName spelling the address (#113).
                SubjectAltNameIpAddresses.EnsureIpLiteralIdentity(host, sslStream.RemoteCertificate);

                // Extract ALPN result
                string negotiatedAlpn = null;
                if (useAlpn)
                {
                    negotiatedAlpn = ExtractAlpnResult(sslStream);
                    EnsureOfferedProtocol(negotiatedAlpn, alpnProtocols);
                }

                // The raw SslStream: a missing close_notify is not detectable on it (#926, class remarks).
                return new TlsResult(
                    secureStream: sslStream,
                    negotiatedAlpn: negotiatedAlpn,
                    tlsVersion: FormatTlsVersion(negotiatedProtocol),
                    cipherSuite: null, // .NET Standard 2.1 exposes no negotiated suite (TlsResult.CipherSuite, #936)
                    providerName: ProviderName);
            }
            catch
            {
                sslStream.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Exception filter for building the ALPN options (#171, #303). These types can only come
        /// from a runtime that lacks the API, its metadata (stripping) or its AOT code (IL2CPP
        /// throws <see cref="ExecutionEngineException"/> or <see cref="NotSupportedException"/>
        /// for a generic instantiation it did not generate), before the handshake starts.
        /// <see cref="NotSupportedException"/> covers <see cref="PlatformNotSupportedException"/>.
        /// <see cref="InvalidOperationException"/> is deliberately absent: from
        /// <c>AuthenticateAsClientAsync</c> it is an SslStream state error (already authenticated,
        /// handshake in progress), never a missing ALPN capability, and it propagates.
        /// </summary>
        internal static bool IsAlpnSetupFailure(Exception ex)
        {
            // The options are built by a direct call (no reflection since #303), so a
            // TargetInvocationException cannot come from here and propagates like any other error.
            // MemberAccessException is the base of MissingMemberException/MissingFieldException/
            // MethodAccessException, which a direct call raises when stripping removed metadata.
            return ex is MemberAccessException
                || ex is TypeLoadException
                || ex is MissingMethodException
                || ex is NotSupportedException
                || ex is NotImplementedException
                || IsMissingAotCode(ex);
        }

        // ExecutionEngineException is obsolete in the target profile (the CLR no longer raises it),
        // but Mono AOT/IL2CPP still throw it for a generic instantiation with no generated code.
#pragma warning disable CS0618
        private static bool IsMissingAotCode(Exception ex) => ex is ExecutionEngineException;
#pragma warning restore CS0618

        /// <summary>
        /// Builds the ALPN options before the SslStream exists (#171). Returns null when the
        /// runtime cannot build them and the offer includes "http/1.1": the handshake then runs
        /// without ALPN (RFC 7301 section 3.1, no result means HTTP/1.1). Without "http/1.1" the
        /// requested protocol cannot be negotiated and <see cref="PlatformNotSupportedException"/>
        /// is thrown. Any other exception propagates.
        /// </summary>
        internal static object ResolveAlpnOptions(
            Func<string, string[], object> buildOptions,
            string host,
            string[] alpnProtocols,
            bool http11Offered)
        {
            try
            {
                return buildOptions(host, alpnProtocols);
            }
            catch (Exception ex) when (IsAlpnSetupFailure(ex))
            {
                if (!http11Offered)
                {
                    throw new PlatformNotSupportedException(
                        "SslStream ALPN negotiation failed on this runtime and the caller " +
                        "did not offer http/1.1, so the requested protocol cannot be negotiated.", ex);
                }

                return null;
            }
        }

        private Task StartAuthentication(
            SslStream sslStream,
            string host,
            bool useAlpn,
            object alpnOptions,
            CancellationToken ct)
        {
            if (_handshakeOverride != null)
                return _handshakeOverride(sslStream, ct);

            if (useAlpn)
                return StartAlpnAuthentication(sslStream, alpnOptions, ct);

            // checkCertificateRevocation: false — intentional design choice.
            // OCSP/CRL revocation checks are unreliable on mobile networks (servers
            // frequently unreachable) and add 50–200 ms per fresh handshake. The
            // BCL default for SslClientAuthenticationOptions is also false.
            return sslStream.AuthenticateAsClientAsync(
                host,
                clientCertificates: null,
                enabledSslProtocols: HandshakeProtocols,
                checkCertificateRevocation: false);
        }

        // Boundary for callers that hold the options as object (see WrapAsync).
        private static object BuildAlpnOptionsObject(string host, string[] alpnProtocols)
        {
            return BuildAlpnOptions(host, alpnProtocols);
        }

        /// <summary>
        /// Client options for an ALPN handshake: <paramref name="host"/> as target host, the
        /// versions of <see cref="HandshakeProtocols"/>, and one
        /// <see cref="SslApplicationProtocol"/> per offered protocol in offer order (RFC 7301
        /// section 3.1: the client lists, the server picks). Names other than "h2" and "http/1.1"
        /// are offered as their UTF-8 bytes (#927), as the BouncyCastle provider does; a name the
        /// runtime cannot encode (empty or longer than 255 bytes, RFC 7301 section 3.1) throws
        /// <see cref="ArgumentException"/> before any byte reaches the wire. A fresh list per
        /// call: the options are per connection and nothing mutable is shared between concurrent
        /// connects. An offer that contains "h2" sets
        /// <see cref="SslClientAuthenticationOptions.AllowRenegotiation"/> to false (RFC 9113
        /// section 9.2.1, #928).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static SslClientAuthenticationOptions BuildAlpnOptions(string host, string[] alpnProtocols)
        {
            // Static reference on purpose (#303): this call site makes IL2CPP generate
            // List<SslApplicationProtocol>..ctor/Add, which MakeGenericType could not guarantee.
            // NoInlining keeps a runtime failure (missing AOT code or type) inside this call,
            // where ResolveAlpnOptions turns it into the HTTP/1.1 fallback.
            var protocols = new List<SslApplicationProtocol>(alpnProtocols.Length);
            bool offersH2 = false;
            for (int i = 0; i < alpnProtocols.Length; i++)
            {
                string protocol = alpnProtocols[i];
                if (string.Equals(protocol, AlpnProtocols.H2, StringComparison.Ordinal))
                {
                    protocols.Add(SslApplicationProtocol.Http2);
                    offersH2 = true;
                }
                else if (string.Equals(protocol, Http11Protocol, StringComparison.Ordinal))
                    protocols.Add(SslApplicationProtocol.Http11);
                else
                    protocols.Add(new SslApplicationProtocol(protocol));
            }

            // Certificate validation stays with the SslStream constructor callback
            // (ValidateServerCertificate); the options set no callback of their own.
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = HandshakeProtocols,
                ApplicationProtocols = protocols
            };

            // RFC 9113 section 9.2.1 (#928): HTTP/2 over TLS 1.2 must not renegotiate. The server
            // picks the protocol after these options are fixed, so offering h2 is enough to refuse
            // renegotiation; an HTTP/1.1-only offer keeps the runtime default.
            if (offersH2)
                options.AllowRenegotiation = false;

            return options;
        }

        /// <summary>
        /// RFC 7301 section 3.2 (#917): the server selects one of the protocols the client offered,
        /// or none. A runtime that reports any other protocol fails the handshake with a
        /// non-retryable <see cref="TlsHandshakeException"/>
        /// (<see cref="TlsFailureCategory.Negotiation"/>) instead of routing the connection by a
        /// protocol the caller never asked for. Null (no selection) passes.
        /// </summary>
        internal static void EnsureOfferedProtocol(string negotiatedAlpn, string[] alpnProtocols)
        {
            if (negotiatedAlpn == null || OffersProtocol(alpnProtocols, negotiatedAlpn))
                return;

            throw new TlsHandshakeException(
                TlsFailureCategory.Negotiation,
                "TLS handshake failed: the server selected application protocol '" + negotiatedAlpn +
                "', which the client did not offer (RFC 7301 section 3.2).");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Task StartAlpnAuthentication(SslStream sslStream, object options, CancellationToken ct)
        {
            // checkCertificateRevocation: the options keep the default X509RevocationMode.NoCheck,
            // matching the plain overload (see StartAuthentication).
            return sslStream.AuthenticateAsClientAsync((SslClientAuthenticationOptions)options, ct);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string ExtractAlpnResult(SslStream sslStream)
        {
            try
            {
                // Empty when the server selected nothing (RFC 7301 section 3.1: HTTP/1.1).
                var result = sslStream.NegotiatedApplicationProtocol.ToString();
                return string.IsNullOrEmpty(result) ? null : result;
            }
            catch
            {
                // A runtime that accepts the options but does not report the result (e.g. it
                // throws PlatformNotSupportedException here) negotiated nothing usable: HTTP/1.1.
                return null;
            }
        }

        /// <summary>
        /// Decides whether the handshake should carry the ALPN extension. Returns false for a
        /// plain handshake. A runtime without ALPN still serves any request that offers
        /// "http/1.1" (no ALPN result means HTTP/1.1); a request that cannot fall back to
        /// HTTP/1.1 throws <see cref="PlatformNotSupportedException"/>.
        /// </summary>
        internal static bool ShouldNegotiateAlpn(string[] alpnProtocols, bool alpnSupported)
        {
            if (alpnProtocols == null || alpnProtocols.Length == 0)
                return false;

            if (alpnSupported)
                return true;

            if (OffersProtocol(alpnProtocols, Http11Protocol))
                return false;

            throw new PlatformNotSupportedException(
                "SslStream ALPN APIs are unavailable on this runtime and the caller did not offer " +
                "http/1.1, so the requested protocol (e.g. h2) cannot be negotiated.");
        }

        /// <summary>
        /// Rejects a negotiated protocol version below TLS 1.2 (RFC 8996 deprecates TLS 1.0/1.1).
        /// </summary>
        internal static void EnsureMinimumTlsVersion(SslProtocols negotiated)
        {
            if ((int)negotiated < (int)SslProtocols.Tls12)
            {
                throw new TlsHandshakeException(
                    TlsFailureCategory.Negotiation,
                    "TLS handshake negotiated " + negotiated +
                    "; TurboHTTP requires TLS 1.2 or newer.");
            }
        }

        private static bool OffersProtocol(string[] protocols, string target)
        {
            if (protocols == null || protocols.Length == 0 || string.IsNullOrEmpty(target))
                return false;

            for (int i = 0; i < protocols.Length; i++)
            {
                if (string.Equals(protocols[i], target, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        // The verdict of every handshake; CertificateCheck only records a rejection (#906).
        // Strict by design: only accepts chains with zero policy errors.
        // Certificate validation failures, hostname mismatches, and untrusted roots
        // all set sslPolicyErrors != None and propagate as AuthenticationException
        // to the caller — no silent downgrade behavior.
        private static bool ValidateServerCertificate(
            object sender,
            X509Certificate certificate,
            X509Chain chain,
            SslPolicyErrors sslPolicyErrors)
        {
            return sslPolicyErrors == SslPolicyErrors.None;
        }

        /// <summary>
        /// Classifies a handshake failure (#906). Returns null when <paramref name="ex"/> already is
        /// the right exception: a <see cref="TlsHandshakeException"/>, a cancellation, an argument
        /// error or a transport <see cref="IOException"/>.
        /// </summary>
        /// <param name="ex">What the handshake threw.</param>
        /// <param name="rejectedErrors">
        /// The policy errors the certificate callback rejected the chain for;
        /// <see cref="SslPolicyErrors.None"/> when it accepted or never ran.
        /// </param>
        internal static Exception ClassifyHandshakeFailure(Exception ex, SslPolicyErrors rejectedErrors)
        {
            switch (ex)
            {
                case TlsHandshakeException _:
                case OperationCanceledException _:
                    return null;
                case AuthenticationException authentication:
                    if (rejectedErrors != SslPolicyErrors.None)
                    {
                        return new TlsHandshakeException(
                            TlsFailureCategory.Certificate,
                            "TLS handshake failed: the server certificate was rejected (" + rejectedErrors + "): " +
                            authentication.Message,
                            authentication);
                    }

                    // A runtime whose TLS stack cannot load reports it inside the AuthenticationException
                    // (#450: TypeInitializationException under "A call to SSPI failed").
                    return HasPlatformCause(authentication)
                        ? new TlsHandshakeException(
                            TlsFailureCategory.PlatformCapability,
                            "TLS handshake failed: the platform TLS stack is unavailable: " + authentication.Message,
                            authentication)
                        : new TlsHandshakeException(
                            TlsFailureCategory.Negotiation,
                            "TLS handshake failed: " + authentication.Message,
                            authentication);
                default:
                    // PlatformNotSupportedException from the ALPN decision (ShouldNegotiateAlpn,
                    // ResolveAlpnOptions) and missing TLS APIs, metadata or AOT code.
                    return TlsProviderSelector.IsPlatformTlsException(ex)
                        ? new TlsHandshakeException(
                            TlsFailureCategory.PlatformCapability,
                            "TLS handshake failed: the platform cannot run it: " + ex.Message,
                            ex)
                        : null;
            }
        }

        private static bool HasPlatformCause(Exception ex)
        {
            // Bounded: a cause chain is short, and a cyclic one must not hang the classifier.
            var cause = ex.InnerException;
            for (int depth = 0; cause != null && depth < 8; depth++, cause = cause.InnerException)
            {
                if (TlsProviderSelector.IsPlatformTlsException(cause))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The certificate callback of one handshake (#906): the same strict verdict as
        /// <see cref="ValidateServerCertificate"/>, plus a record of the policy errors of a rejected
        /// chain. The callback runs on the handshake's thread; the failure path reads the record after
        /// awaiting the handshake (Volatile for the ARM64 / 32-bit IL2CPP memory model).
        /// </summary>
        private sealed class CertificateCheck
        {
            private int _rejectedErrors;

            internal CertificateCheck()
            {
                Callback = Validate;
            }

            internal RemoteCertificateValidationCallback Callback { get; }

            internal SslPolicyErrors RejectedErrors => (SslPolicyErrors)Volatile.Read(ref _rejectedErrors);

            private bool Validate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
            {
                if (ValidateServerCertificate(sender, certificate, chain, errors))
                    return true;

                Volatile.Write(ref _rejectedErrors, (int)errors);
                return false;
            }
        }

        internal static string FormatTlsVersion(SslProtocols protocol)
        {
            if (protocol == SslProtocols.Tls12)
                return "1.2";
            // TLS 1.3 (RFC 8446) is the only version above 1.2. Compare numerically because
            // the SslProtocols.Tls13 member is missing from older target profiles.
            if ((int)protocol > (int)SslProtocols.Tls12)
                return "1.3";
            return protocol.ToString();
        }
    }
}
