using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace TurboHTTP.Tests.Performance
{
    /// <summary>
    /// Names the runtime a benchmark row was measured on, without an engine call, so the fixtures that print it also
    /// run on .NET (<c>Tools~/unit-tests</c>).
    /// </summary>
    internal static class BenchRuntime
    {
        /// <summary>
        /// <c>runtime=&lt;backend&gt; framework="..." arch=&lt;process architecture&gt; package=&lt;optimized|debug|unknown&gt;</c>,
        /// and on .NET <c>jit=&lt;full|tiered&gt;</c>.
        /// </summary>
        /// <param name="measured">A type of the package assembly the row measures.</param>
        internal static string Describe(Type measured) => string.Format(
            CultureInfo.InvariantCulture,
            "runtime={0} framework=\"{1}\" arch={2} package={3}{4}",
            Backend,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.ProcessArchitecture,
            CompiledAs(measured.Assembly),
            Jit);

        // The harness defines the Editor symbols too, so .NET is asked for first.
        private static string Backend =>
#if NETCOREAPP
            "dotnet";
#elif UNITY_EDITOR
            "mono-editor";
#elif ENABLE_IL2CPP
            "il2cpp-player";
#else
            "mono-player";
#endif

        // A tiered JIT may still run its first, unoptimized code while a row is timed.
        private static string Jit =>
#if NETCOREAPP
            Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") == "0" ? " jit=full" : " jit=tiered";
#else
            string.Empty;
#endif

        /// <summary>
        /// Whether the compiler optimized the assembly: a debug build also turns the JIT's optimizer off, and its
        /// times say nothing about a release. Unknown where the attribute is missing (a stripped player).
        /// </summary>
        private static string CompiledAs(Assembly assembly)
        {
            var attribute = Attribute.GetCustomAttribute(assembly, typeof(DebuggableAttribute)) as DebuggableAttribute;
            if (attribute == null)
                return "unknown";
            return attribute.IsJITOptimizerDisabled ? "debug" : "optimized";
        }
    }
}
