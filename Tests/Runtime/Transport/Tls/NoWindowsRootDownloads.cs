using System;
using NUnit.Framework;
using TurboHTTP.Transport.Tls;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// Holds every place for a root download of <see cref="WindowsCertificateVerifier"/> (#938), so a
    /// test that verifies an unknown root against the platform store stays off the network on Windows:
    /// the verifier waits <see cref="WindowsCertificateVerifier.RootDownloadWait"/> and rejects. No
    /// effect on other platforms.
    /// </summary>
    internal sealed class NoWindowsRootDownloads : IDisposable
    {
        private int _held;

        internal NoWindowsRootDownloads()
        {
            while (_held < WindowsCertificateVerifier.MaxRootDownloads)
            {
                if (!WindowsCertificateVerifier.RootDownloads.Wait(TimeSpan.FromSeconds(30)))
                {
                    Dispose();
                    Assert.Fail("A root download of an earlier test is still running.");
                }

                _held++;
            }
        }

        public void Dispose()
        {
            if (_held > 0)
                WindowsCertificateVerifier.RootDownloads.Release(_held);
            _held = 0;
        }
    }
}
