using System;
using System.Security.Cryptography.X509Certificates;
using NUnit.Framework;
using TurboHTTP.Tests.Transport.Tls;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>A failed benchmark run must say why, also when it was the server that failed (#1989).</summary>
    [TestFixture]
    public sealed class SslUploadSessionTests
    {
        [Test]
        public void ConnectAsync_ServerCannotAuthenticate_ReportsTheServersFailure()
        {
            X509Certificate2 withoutKey;
            using (var certificate = SslUploadWriteSizeBenchmarks.LoadCertificate())
                withoutKey = new X509Certificate2(certificate.RawData);

            var failure = AssertAsync.ThrowsAsync<AggregateException>(
                async () => { using var session = await SslUploadSession.ConnectAsync(withoutKey, bodyBytes: 1).ConfigureAwait(false); });

            Assert.AreEqual(2, failure.InnerExceptions.Count, failure.ToString());
            Assert.IsNotInstanceOf<TimeoutException>(failure.InnerExceptions[1], "the server ended by its own failure");
        }
    }
}
