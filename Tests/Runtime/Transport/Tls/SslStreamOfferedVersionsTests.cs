using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #1996: the TLS versions the SslStream provider offers. On .NET (CoreCLR) it names TLS 1.2 and
    /// 1.3, so no operating system default puts TLS 1.1 on the wire (RFC 8996 section 5); on Unity's
    /// Mono and IL2CPP it leaves the choice to the TLS stack.
    /// </summary>
    [TestFixture]
    public class SslStreamOfferedVersionsTests
    {
        private const int SupportedVersionsExtension = 0x002B;
        private const int Tls12Wire = 0x0303;
        private const int Tls13Wire = 0x0304;

        // SslProtocols.Tls13 is missing from older target profiles.
        private const SslProtocols Tls12And13 = SslProtocols.Tls12 | (SslProtocols)0x3000;

        private static readonly string[] Http11 = { "http/1.1" };

        [TestCase(".NET 5.0.17")]
        [TestCase(".NET 8.0.11")]
        [TestCase(".NET 10.0.0-rc.1")]
        [TestCase(".NET")]
        public void SelectHandshakeProtocols_DotNet_OffersTls12And13(string frameworkDescription)
        {
            Assert.AreEqual(Tls12And13, SslStreamTlsProvider.SelectHandshakeProtocols(frameworkDescription));
        }

        [TestCase("Mono 6.13.0 (Visual Studio built mono)")]
        [TestCase("Mono Unity IL2CPP")]
        [TestCase(".NET Framework 4.8.4645.0")]
        [TestCase(".NET Core 3.1.32")]
        [TestCase(".NET Native 2.2")]
        [TestCase(".NET ")]
        [TestCase(".NETCoreApp 8.0")]
        [TestCase("")]
        [TestCase(null)]
        public void SelectHandshakeProtocols_OtherRuntime_LeavesTheChoiceToTheTlsStack(string frameworkDescription)
        {
            Assert.AreEqual(SslProtocols.None, SslStreamTlsProvider.SelectHandshakeProtocols(frameworkDescription));
        }

        /// <summary>The runtime is detected here by other means than in the provider.</summary>
        [Test]
        public void HandshakeProtocols_MatchTheRunningRuntime()
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR
            const bool unityTls = true;
#else
            bool unityTls = Type.GetType("Mono.Runtime") != null;
#endif
            Assert.AreEqual(unityTls ? SslProtocols.None : Tls12And13, SslStreamTlsProvider.HandshakeProtocols,
                System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
        }

        /// <summary>
        /// The server answers the ClientHello with a TLS 1.1 ServerHello and nothing else. A client
        /// that accepted TLS 1.1 would wait for the certificate until the handshake timeout, which is
        /// an <see cref="IOException"/>, not a negotiation failure.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void Tls11ServerHello_WithoutTheRestOfTheHandshake_IsNegotiationFailure(bool plainHandshake)
        {
            if (SslStreamTlsProvider.HandshakeProtocols == SslProtocols.None)
            {
                TestRequirements.IgnoreEnvironment(
                    "The TLS stack of this runtime (Unity Mono or IL2CPP) picks the offered versions itself and may read on after a TLS 1.1 ServerHello.");
                return;
            }

            var provider = plainHandshake
                ? new SslStreamTlsProvider(simulateNoAlpn: true)
                : SslStreamTlsProvider.Instance;
            Exception failure = Handshake(provider, WriteTls11ServerHello, out var versions);

            foreach (int version in versions)
                Assert.GreaterOrEqual(version, Tls12Wire, "Offered versions: " + Describe(versions));

            var tls = failure as TlsHandshakeException;
            Assert.IsNotNull(tls, "Expected TlsHandshakeException, got " + failure);
            Assert.AreEqual(TlsFailureCategory.Negotiation, tls.Category);
        }

        /// <summary>Naming the versions must not take TLS 1.3 away where the system default has it.</summary>
        [Test]
        public void Tls13_IsOfferedWhereverTheSystemDefaultOffersIt()
        {
            var systemDefault = new SslStreamTlsProvider(simulateNoAlpn: false, StartWithSystemDefault);
            Handshake(systemDefault, ClientHelloCapture.WriteHandshakeFailureAlert, out var defaultVersions);
            Handshake(SslStreamTlsProvider.Instance, ClientHelloCapture.WriteHandshakeFailureAlert, out var versions);

            CollectionAssert.Contains(versions, Tls12Wire);
            Assert.IsTrue(versions.Contains(Tls13Wire) || !defaultVersions.Contains(Tls13Wire),
                "Offered versions: " + Describe(versions) + "; system default: " + Describe(defaultVersions));
        }

        private static Task StartWithSystemDefault(SslStream stream, CancellationToken ct)
        {
            return stream.AuthenticateAsClientAsync("localhost", null, SslProtocols.None, false);
        }

        /// <summary>
        /// One handshake against a server that reads the ClientHello, sends <paramref name="answer"/>
        /// and then stays silent. Returns the client's failure and the versions it offered.
        /// </summary>
        private static Exception Handshake(ITlsProvider provider, Action<Stream> answer, out List<int> versions)
        {
            byte[] clientHello = null;
            Exception failure = null;
            using var server = BouncyCastleLoopbackServer.StartRaw(stream =>
            {
                Volatile.Write(ref clientHello, ClientHelloCapture.ReadHandshakeMessage(stream));
                answer(stream);
                BouncyCastleLoopbackServer.DrainUntilClosed(stream);
            });

            AssertAsync.Run(async () =>
            {
                using var stream = await BouncyCastleLoopbackServer.ConnectAsync(server.Port);
                try
                {
                    var result = await provider.WrapAsync(stream, "localhost", Http11, CancellationToken.None);
                    result.SecureStream.Dispose();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });

            Assert.IsNotNull(failure, "The scripted server completes no handshake.");
            var captured = Volatile.Read(ref clientHello);
            Assert.IsNotNull(captured, "No ClientHello. server: " + server.HandlerError + "; client: " + failure);
            versions = OfferedVersions(captured);
            return failure;
        }

        /// <summary>
        /// supported_versions (RFC 8446 section 4.2.1), else legacy_version, the highest version of a
        /// client without that extension (RFC 5246 section 7.4.1.2).
        /// </summary>
        private static List<int> OfferedVersions(byte[] clientHello)
        {
            var versions = new List<int>();
            byte[] extension = ClientHelloCapture.FindExtension(clientHello, SupportedVersionsExtension);
            if (extension == null)
            {
                versions.Add((clientHello[4] << 8) | clientHello[5]);
                return versions;
            }

            for (int i = 1; i + 1 < extension.Length; i += 2)
                versions.Add((extension[i] << 8) | extension[i + 1]);
            return versions;
        }

        private static string Describe(List<int> versions)
        {
            return string.Join(", ", versions.ConvertAll(version => "0x" + version.ToString("X4")));
        }

        /// <summary>One TLS 1.1 record with a ServerHello: version 0x0302, no session id, suite 0x002F.</summary>
        private static void WriteTls11ServerHello(Stream stream)
        {
            var record = new byte[5 + 4 + 38];
            new byte[] { 0x16, 0x03, 0x02, 0x00, 4 + 38, 0x02, 0x00, 0x00, 38, 0x03, 0x02 }.CopyTo(record, 0);
            for (int i = 0; i < 32; i++)
                record[11 + i] = (byte)(0x40 + i);
            record[45] = 0x2F; // after the empty session id (43) and the suite's high byte (44)
            stream.Write(record, 0, record.Length);
            stream.Flush();
        }
    }
}
