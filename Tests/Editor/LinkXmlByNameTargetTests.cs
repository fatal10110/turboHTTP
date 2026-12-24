using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NUnit.Framework;
using TurboHTTP.Editor;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// The package's link.xml rules name only types that something looks up by name. UnityLinker keeps
    /// statically referenced types by itself; a rule for one keeps all its members in every stripped
    /// player, and a rule for a TurboHTTP type also keeps a module the project may not use
    /// (#861, #863, #1008, #1046).
    /// </summary>
    [TestFixture]
    public class LinkXmlByNameTargetTests
    {
        private const string BouncyCastleAssembly = "TurboHTTP.Transport.BouncyCastle";

        // Every rule the package may ship, "assembly: type", with the reason it is needed. A new rule is
        // added here only with the by-name lookup it protects.
        private static readonly Dictionary<string, string> AllowedRules = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["System.Configuration: System.Configuration.ExeConfigurationHost"] = "Mono configuration system (#450)",
            ["System: System.Net.Configuration.NetSectionGroup"] = "Mono configuration system (#450)",
            ["System: System.Net.Configuration.ConnectionManagementSection"] = "Mono configuration system (#450)",
            ["System: System.Net.Configuration.ConnectionManagementElementCollection"] = "Mono configuration system (#450)",
            ["mscorlib: System.Security.Cryptography.SHA1"] = "SHA1.Create()",
            ["mscorlib: System.Security.Cryptography.SHA1Managed"] = "SHA1.Create()",
            ["mscorlib: System.Security.Cryptography.SHA256"] = "SHA256.Create()",
            ["mscorlib: System.Security.Cryptography.SHA256Managed"] = "SHA256.Create()",
            ["System.Core: System.Security.Cryptography.SHA256CryptoServiceProvider"] = "SHA256.Create()",
            ["mscorlib: System.Security.Cryptography.RandomNumberGenerator"] = "RandomNumberGenerator.Create()",
            ["mscorlib: System.Security.Cryptography.RNGCryptoServiceProvider"] = "RandomNumberGenerator.Create()",
            ["TurboHTTP.Transport: TurboHTTP.Transport.Http2.SingleReaderChannel`1"] = "decided with #872",
            ["TurboHTTP.Transport: TurboHTTP.Transport.Http2.Http2ResponseBodySource"] = "decided with #872",
            [BouncyCastleAssembly + ": TurboHTTP.Transport.BouncyCastle.BouncyCastleModuleRegistration"] = "define-gated glue (#196)",
            [BouncyCastleAssembly + ": TurboHTTP.Transport.BouncyCastle.BouncyCastleTlsProvider"] = "define-gated glue (#196)",
        };

        private string _packageRoot;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            _packageRoot = TurboHttpLinkerProcessor.FindPackageRoot();
            Assert.That(_packageRoot, Is.Not.Null, "package root of " + TurboHttpLinkerProcessor.PackageName);
        }

        [Test]
        public void MergedLinkXml_HoldsExactlyTheAllowedRules()
        {
            var merged = TurboHttpLinkerProcessor.BuildMergedLinkXml(_packageRoot, _ => true);

            Assert.That(Rules(merged).Distinct(), Is.EquivalentTo(AllowedRules.Keys));
        }

        [Test]
        public void MergedLinkXml_NamesNoOptionalModule()
        {
            var merged = TurboHttpLinkerProcessor.BuildMergedLinkXml(_packageRoot, _ => true);

            // Transport is the default transport and holds only the #872 rules; the BouncyCastle glue is
            // compiled, and its file merged, only with TURBOHTTP_BOUNCYCASTLE.
            var modules = merged.Descendants("assembly").Select(a => (string)a.Attribute("fullname"))
                .Where(name => name.StartsWith("TurboHTTP.", StringComparison.Ordinal));
            Assert.That(modules, Is.EquivalentTo(new[] { "TurboHTTP.Transport", BouncyCastleAssembly }));
        }

        [Test]
        public void PackageLinkXml_PreservesNoWholeAssembly()
        {
            // <assembly fullname="X"/> without child elements keeps all of X, like preserve="all".
            foreach (var file in TurboHttpLinkerProcessor.FindLinkXmlFiles(_packageRoot))
            {
                foreach (var assembly in XDocument.Load(file).Descendants("assembly"))
                {
                    var name = Path.GetFileName(Path.GetDirectoryName(file)) + ": " + (string)assembly.Attribute("fullname");
                    Assert.That(assembly.Attribute("preserve"), Is.Null, name);
                    Assert.That(assembly.Elements("type").Any(), Is.True, name + " has no type rule");
                    Assert.That(assembly.Elements().All(e => e.Name.LocalName == "type"), Is.True,
                        name + " holds something other than type rules (a namespace rule keeps every type in it)");
                }
            }
        }

        private static IEnumerable<string> Rules(XDocument linkXml)
        {
            return linkXml.Descendants("type")
                .Select(t => (string)t.Parent.Attribute("fullname") + ": " + (string)t.Attribute("fullname"));
        }
    }
}
