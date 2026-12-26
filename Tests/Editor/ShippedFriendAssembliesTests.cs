using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// Pins the InternalsVisibleTo list of every shipped assembly (#869, #76). Unity assemblies have no strong
    /// name, so each entry opens the internals to any assembly of that name: only shipped assemblies and the test
    /// assemblies are listed. The Tools~ harnesses get theirs under TURBOHTTP_DEV_HARNESS, which no Unity project
    /// that runs this test defines. Unity-free on purpose: Tools~/unit-tests/Shipped also runs it, in CI, on the
    /// package as a release player compiles it.
    /// </summary>
    [TestFixture]
    public class ShippedFriendAssembliesTests
    {
        private const string Tests = "TurboHTTP.Tests.Runtime";
        private const string EditorTests = "TurboHTTP.Tests.Editor";

        // Core: the v1.1 column of Development~/docs/phases/interceptor-api/overview.md, section 6.
        private static readonly Dictionary<string, string[]> Expected = new Dictionary<string, string[]>
        {
            ["TurboHTTP.Core"] = new[]
            {
                "TurboHTTP.Transport", "TurboHTTP.Testing", "TurboHTTP.JSON", "TurboHTTP.Files", "TurboHTTP.Auth",
                "TurboHTTP.Cache", "TurboHTTP.Middleware", "TurboHTTP.Observability", "TurboHTTP.RateLimit",
                "TurboHTTP.WebSocket", "TurboHTTP.WebSocket.Transport", "TurboHTTP.Unity", "TurboHTTP.Complete", Tests,
            },
            ["TurboHTTP.Transport"] = new[] { Tests, "TurboHTTP.Transport.BouncyCastle", "TurboHTTP.WebSocket.Transport" },
            ["TurboHTTP.WebSocket"] = new[] { Tests, "TurboHTTP.Unity.WebSocket", "TurboHTTP.WebSocket.Transport" },
            ["TurboHTTP.WebSocket.Transport"] = new[] { Tests },
            ["TurboHTTP.Unity.WebSocket"] = new[] { Tests },
            ["TurboHTTP.Unity"] = new[] { "TurboHTTP.Unity.WebSocket", Tests, EditorTests },
            ["TurboHTTP.Observability"] = new[] { Tests, "TurboHTTP.Editor", EditorTests },
            ["TurboHTTP.Middleware"] = new[] { Tests, "TurboHTTP.PublicSuffix" },
            ["TurboHTTP.Auth"] = new[] { Tests },
            ["TurboHTTP.Cache"] = new[] { Tests },
            ["TurboHTTP.Files"] = new[] { Tests },
            ["TurboHTTP.RateLimit"] = new[] { Tests },
            ["TurboHTTP.Retry"] = new[] { Tests },
            ["TurboHTTP.JSON"] = new[] { "TurboHTTP.Complete" },
            ["TurboHTTP.Testing"] = new string[0],
            ["TurboHTTP.Parallel"] = new string[0],
        };

        // Not in every build: behind a define or a package, or only in the Editor. Checked when present.
        private static readonly Dictionary<string, string[]> ExpectedWhenBuilt = new Dictionary<string, string[]>
        {
            ["TurboHTTP.Complete"] = new[] { Tests },
            ["TurboHTTP.PublicSuffix"] = new[] { Tests },
            ["TurboHTTP.Transport.BouncyCastle"] = new string[0],
            ["TurboHTTP.SecureProtocol"] = new string[0],
            ["TurboHTTP.JSON.SystemTextJson"] = new string[0],
            ["TurboHTTP.UniTask"] = new string[0],
            ["TurboHTTP.UniTask.WebSocket"] = new string[0],
            ["TurboHTTP.Editor"] = new[] { EditorTests },
        };

        [Test]
        public void ShippedAssemblies_GrantInternalsOnlyToThePinnedList()
        {
            var problems = new List<string>();
            foreach (var entry in Expected)
                Check(Assembly.Load(entry.Key), entry.Value, problems);

            foreach (var entry in ExpectedWhenBuilt)
            {
                try
                {
                    Check(Assembly.Load(entry.Key), entry.Value, problems);
                }
                catch (FileNotFoundException)
                {
                    // Not in this build.
                }
            }

            Assert.IsEmpty(problems, string.Join("\n", problems));
        }

        [Test]
        public void EveryLoadedPackageAssemblyWithFriends_IsPinned()
        {
            var unpinned = AppDomain.CurrentDomain.GetAssemblies()
                .Where(assembly => assembly.GetName().Name.StartsWith("TurboHTTP.", StringComparison.Ordinal))
                .Where(assembly => Friends(assembly).Length > 0)
                .Select(assembly => assembly.GetName().Name)
                .Where(name => !Expected.ContainsKey(name) && !ExpectedWhenBuilt.ContainsKey(name))
                .ToArray();

            Assert.IsEmpty(unpinned, "add its friend list to this test: " + string.Join(", ", unpinned));
        }

        private static void Check(Assembly assembly, string[] expected, List<string> problems)
        {
            var actual = Friends(assembly);
            string name = assembly.GetName().Name;
            foreach (string extra in actual.Except(expected))
                problems.Add(name + " grants its internals to " + extra);
            foreach (string missing in expected.Except(actual))
                problems.Add(name + " no longer grants its internals to " + missing + " (remove it here)");
        }

        private static string[] Friends(Assembly assembly) => assembly
            .GetCustomAttributes(typeof(InternalsVisibleToAttribute), inherit: false)
            .Cast<InternalsVisibleToAttribute>()
            .Select(grant => grant.AssemblyName)
            .ToArray();
    }
}
