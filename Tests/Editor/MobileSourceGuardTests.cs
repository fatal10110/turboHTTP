using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace TurboHTTP.Tests.Editor
{
    /// <summary>
    /// Every file of a mobile platform folder is compiled only for that platform and the Editor (#982), so no
    /// other player carries the bridge code or runs its startup hooks. This covers the platforms no test player
    /// runs on, and files added later. Also run without Unity by <c>Tools~/unit-tests/Shipped</c>.
    /// </summary>
    [TestFixture]
    public class MobileSourceGuardTests
    {
        [TestCase("Android", "UNITY_ANDROID")]
        [TestCase("iOS", "UNITY_IOS")]
        public void EveryFile_IsInsideOnePlatformGuard(string folder, string symbol)
        {
            var directory = Path.Combine(PackageRoot(), "Runtime", "Unity", "Mobile", folder);
            var files = Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories);
            Assert.IsNotEmpty(files, directory);

            var unguarded = files.Where(file => !IsGuarded(File.ReadAllLines(file), symbol)).Select(Path.GetFileName);

            Assert.IsEmpty(unguarded,
                "wrap the whole file in '#if " + symbol + " || UNITY_EDITOR' (or a narrower '" + symbol + " && ...')");
        }

        [TestCase(true, "#if UNITY_IOS || UNITY_EDITOR", "class A { }", "#endif")]
        [TestCase(true, "#if UNITY_IOS && !UNITY_EDITOR", "#if DEBUG", "#else", "#endif", "#endif", "")]
        [TestCase(false, "class A { }")]
        [TestCase(false, "#if UNITY_ANDROID || UNITY_EDITOR", "class A { }", "#endif")]
        [TestCase(false, "#if UNITY_IOS && DEBUG || UNITY_STANDALONE", "class A { }", "#endif")]
        [TestCase(false, "#if UNITY_IOS || UNITY_EDITOR", "#endif", "class A { }")]
        [TestCase(false, "#if UNITY_IOS || UNITY_EDITOR", "#endif", "#if DEBUG", "#endif")]
        [TestCase(false, "#if UNITY_IOS || UNITY_EDITOR", "#else", "class A { }", "#endif")]
        public void IsGuarded_AcceptsOnlyAWholeFileGuard(bool expected, params string[] lines)
        {
            Assert.AreEqual(expected, IsGuarded(lines, "UNITY_IOS"));
        }

        // The first line opens the guard, the last non-blank line closes it, and it has no other branch.
        private static bool IsGuarded(string[] lines, string symbol)
        {
            var narrower = lines[0].StartsWith("#if " + symbol + " && ", StringComparison.Ordinal) && !lines[0].Contains("||");
            if (lines[0] != "#if " + symbol + " || UNITY_EDITOR" && !narrower)
                return false;

            var last = Array.FindLastIndex(lines, line => line.Trim().Length > 0);
            var depth = 0;
            for (var i = 0; i <= last; i++)
            {
                var line = lines[i].TrimStart();
                if (line.StartsWith("#if", StringComparison.Ordinal))
                    depth++;
                else if (line.StartsWith("#endif", StringComparison.Ordinal))
                    depth--;
                else if (depth == 1 && line.StartsWith("#el", StringComparison.Ordinal))
                    return false;

                if (depth == 0)
                    return i == last;
            }

            return false;
        }

#if UNITY_EDITOR
        private static string PackageRoot()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(MobileSourceGuardTests).Assembly);
            Assert.IsNotNull(info, "this test must load from the com.turbohttp.complete package");
            return info.resolvedPath;
        }
#else
        // Tools~/unit-tests/Shipped compiles this file from the repository: <root>/Tests/Editor/<file>.
        private static string PackageRoot([CallerFilePath] string file = null) =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file), "..", ".."));
#endif
    }
}
