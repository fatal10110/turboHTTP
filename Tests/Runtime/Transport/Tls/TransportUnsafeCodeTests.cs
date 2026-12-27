using System;
using System.Runtime.InteropServices;
using System.Security;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Tls;
using Win = TurboHTTP.Transport.Tls.WindowsCertificateVerifier;

namespace TurboHTTP.Tests.Transport.Tls
{
    /// <summary>
    /// #860: TurboHTTP.Transport compiles without unsafe code, and the crypt32 output the Windows
    /// verifier reads through <see cref="Marshal"/> keeps the wincrypt.h layouts (checked on a
    /// hand-built chain context, so it runs on every OS; the crypt32 calls themselves run only in
    /// the Windows cases of <see cref="DesktopCertificateVerifierTests"/>).
    /// </summary>
    [TestFixture]
    public class TransportUnsafeCodeTests
    {
        private static readonly byte[] Leaf = { 0x30, 0x03, 0x02, 0x01, 0x01 };
        private static readonly byte[] Root = { 0x30, 0x03, 0x02, 0x01, 0x02 };

        // Offsets in the block: CERT_CHAIN_CONTEXT, its rgpChain array, CERT_SIMPLE_CHAIN, its
        // rgpElement array, two CERT_CHAIN_ELEMENTs, two CERT_CONTEXTs and the two DER buffers.
        private const int ContextAt = 0, ChainsAt = 64, SimpleAt = 80, ElementsAt = 128;
        private const int Element0At = 160, Element1At = 192, Cert0At = 224, Cert1At = 256;
        private const int Der0At = 320, Der1At = 336, BlockSize = 384;

        [Test]
        public void TransportAssembly_IsCompiledWithoutUnsafeCode()
        {
            // The C# compiler marks every module built with /unsafe as [UnverifiableCode]. Unity 6.7 passes /unsafe
            // whatever the asmdef says (#1996), so where Core, which may never enable unsafe code
            // (check_repo.py asmdef), has the mark too, it says nothing about Transport. The unit job compiles
            // Transport with the asmdef's own value on every PR.
            if (typeof(UHttpClient).Module.IsDefined(typeof(UnverifiableCodeAttribute), false))
                TestRequirements.IgnoreEnvironment("This build compiles every assembly with /unsafe.");

            var module = typeof(ServerCertificateVerifier).Module;
            Assert.IsFalse(module.IsDefined(typeof(UnverifiableCodeAttribute), false),
                "TurboHTTP.Transport must keep allowUnsafeCode false (#860)");
        }

        [Test]
        public void ReadPath_ReadsTheWincryptChainLayout()
        {
            WithChain(block => { }, block =>
            {
                var path = Win.ReadPath(block);
                Assert.AreEqual(2, path.Length);
                CollectionAssert.AreEqual(Leaf, path[0]);
                CollectionAssert.AreEqual(Root, path[1]);
            });
        }

        [Test]
        public void ReadPath_Throws_OnMoreThanOneSimpleChain()
        {
            WithChain(block => Marshal.WriteInt32(block, ContextAt + 12, 2),
                block => Assert.Throws<FormatException>(() => Win.ReadPath(block)));
        }

        [Test]
        public void ReadPath_Throws_OnAMissingElement()
        {
            WithChain(block => Marshal.WriteIntPtr(block, ElementsAt + IntPtr.Size, IntPtr.Zero),
                block => Assert.Throws<FormatException>(() => Win.ReadPath(block)));
        }

        [Test]
        public void ReadPath_Throws_OnAnOversizedCertificate()
        {
            WithChain(block => Marshal.WriteInt32(block, Cert1At + 2 * IntPtr.Size, 64 * 1024 + 1),
                block => Assert.Throws<FormatException>(() => Win.ReadPath(block)));
        }

        [Test]
        public void ReadPath_Throws_OnANullContext()
        {
            Assert.Throws<FormatException>(() => Win.ReadPath(IntPtr.Zero));
        }

        // Lays out a two-certificate chain context as crypt32 does (wincrypt.h, natural alignment),
        // lets the test corrupt it, then runs the assertion; the block is freed on every path.
        private static void WithChain(Action<IntPtr> corrupt, Action<IntPtr> assert)
        {
            int p = IntPtr.Size;
            IntPtr block = Marshal.AllocHGlobal(BlockSize);
            try
            {
                Marshal.Copy(new byte[BlockSize], 0, block, BlockSize);
                IntPtr At(int offset) => IntPtr.Add(block, offset);

                // CERT_CHAIN_CONTEXT: cbSize, TrustStatus (2 DWORDs), cChain @12, rgpChain @16.
                Marshal.WriteInt32(block, ContextAt, 16 + p);
                Marshal.WriteInt32(block, ContextAt + 12, 1);
                Marshal.WriteIntPtr(block, ContextAt + 16, At(ChainsAt));
                Marshal.WriteIntPtr(block, ChainsAt, At(SimpleAt));

                // CERT_SIMPLE_CHAIN: cbSize, TrustStatus, cElement @12, rgpElement @16.
                Marshal.WriteInt32(block, SimpleAt, 16 + p);
                Marshal.WriteInt32(block, SimpleAt + 12, 2);
                Marshal.WriteIntPtr(block, SimpleAt + 16, At(ElementsAt));
                Marshal.WriteIntPtr(block, ElementsAt, At(Element0At));
                Marshal.WriteIntPtr(block, ElementsAt + p, At(Element1At));

                // CERT_CHAIN_ELEMENT: cbSize, pCertContext @pointer size.
                Marshal.WriteIntPtr(block, Element0At + p, At(Cert0At));
                Marshal.WriteIntPtr(block, Element1At + p, At(Cert1At));

                // CERT_CONTEXT: dwCertEncodingType, pbCertEncoded @p, cbCertEncoded @2p.
                WriteCertificate(block, Cert0At, At(Der0At), Leaf);
                WriteCertificate(block, Cert1At, At(Der1At), Root);

                corrupt(block);
                assert(block);
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }

        private static void WriteCertificate(IntPtr block, int at, IntPtr der, byte[] bytes)
        {
            int p = IntPtr.Size;
            Marshal.WriteInt32(block, at, 1);  // X509_ASN_ENCODING
            Marshal.WriteIntPtr(block, at + p, der);
            Marshal.WriteInt32(block, at + 2 * p, bytes.Length);
            Marshal.Copy(bytes, 0, der, bytes.Length);
        }
    }
}
