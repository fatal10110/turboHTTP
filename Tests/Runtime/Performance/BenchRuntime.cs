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
        /// <c>runtime=&lt;backend&gt; framework="..." arch=&lt;process architecture&gt;</c>, and on .NET
        /// <c>jit=&lt;full|tiered&gt;</c>: for a row that measures no package code.
        /// </summary>
        internal static string Describe() => string.Format(
            CultureInfo.InvariantCulture,
            "runtime={0} framework=\"{1}\" arch={2}{3}",
            Backend,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.ProcessArchitecture,
            Jit);

        /// <summary>The label of <see cref="Describe()"/> with <c>package=&lt;optimized|debug|unknown&gt;</c>.</summary>
        /// <param name="measured">A type of the package assembly the row measures.</param>
        internal static string Describe(Type measured) =>
            Describe() + " package=" + CompiledAs(measured.Assembly);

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
        /// Whether the compiler optimized the assembly. Test Runner players are always compiled without optimization
        /// (#438); they say <c>unknown</c> where stripping removed the attribute.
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
