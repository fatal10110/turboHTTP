using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Validates runtime compatibility with IL2CPP and AOT constraints.
    /// Runs a series of smoke tests on core language features to detect aggressive code stripping.
    /// </summary>
    internal static class IL2CPPCompatibility
    {
        /// <summary>
        /// Runs all compatibility checks and returns a pass/fail result.
        /// </summary>
        /// <param name="report">Detailed diagnostics report.</param>
        /// <returns>True if all checks pass; otherwise, false.</returns>
        public static bool Validate(out string report)
        {
            var sb = new StringBuilder();
            bool allPassed = true;

            sb.AppendLine($"IL2CPP Validation Report (Platform: {PlatformInfo.GetPlatformDescription()})");
            sb.AppendLine(new string('-', 40));

            allPassed &= RunCheck("Async / await flow", CheckAsyncAwait, sb);
            allPassed &= RunCheck("Generic Virtual Methods", CheckGenericVirtualMethods, sb);
            allPassed &= RunCheck("ArrayPool<struct>", CheckArrayPoolOfStruct, sb);
            allPassed &= RunCheck("List<(string, string)>", CheckListOfStringTuples, sb);
            allPassed &= RunCheck("Cancellation Tokens", CheckCancellation, sb);
            allPassed &= RunCheck("Reflection (Core)", CheckCoreReflection, sb);

            report = sb.ToString();
            return allPassed;
        }

        private static bool RunCheck(string name, Func<bool> check, StringBuilder report)
        {
            try
            {
                bool result = check();
                report.AppendLine($"[{(result ? "PASS" : "FAIL")}] {name}");
                return result;
            }
            catch (Exception ex)
            {
                report.AppendLine($"[FAIL] {name}: Unhandled Exception {ex.GetType().Name} - {ex.Message}");
                return false;
            }
        }

        internal static bool CheckAsyncAwait()
        {
            // Exercise a real async state machine on a pool thread, and the ValueTask<int> and ValueTask<HttpHeaders>
            // awaits the response pipeline makes through IResponseBodySource (#529). The caller blocks until it finishes,
            // but cannot deadlock: inside Task.Run there is no SynchronizationContext, so the
            // continuation after Task.Yield resumes on the thread pool, never on the caller's context
            // (#245). The class is internal and only the self-tests call it (#181).
            var result = Task.Run(async () =>
            {
                await Task.Yield();
                return await RunValueTaskAwaitsAsync().ConfigureAwait(false) == ValueTaskAwaitCount ? 1 : 0;
            }).GetAwaiter().GetResult();

            return result == 1;
        }

        internal const int ValueTaskAwaitCount = 3;

        /// <summary>
        /// Awaits ReadAsync (ValueTask&lt;int&gt;), GetTrailersAsync (ValueTask&lt;HttpHeaders&gt;) and DisposeAsync through
        /// <see cref="IResponseBodySource"/>; each completes asynchronously, so the awaiter and builder instantiations
        /// over those value types run. Returns how many awaits produced the expected result.
        /// </summary>
        internal static async Task<int> RunValueTaskAwaitsAsync()
        {
            IResponseBodySource source = new ProbeBodySource();
            var completed = 0;
            var buffer = new byte[1];

            if (await source.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false) == 1 && buffer[0] == 42)
                completed++;

            var trailers = await source.GetTrailersAsync(CancellationToken.None).ConfigureAwait(false);
            if (trailers != null && trailers.Get("x-probe") == "1")
                completed++;

            await source.DisposeAsync().ConfigureAwait(false);
            if (((ProbeBodySource)source).Disposed)
                completed++;

            return completed;
        }

        internal const int GenericVirtualCallCount = 4;

        internal static bool CheckGenericVirtualMethods()
        {
            return RunGenericVirtualCalls() == GenericVirtualCallCount;
        }

        /// <summary>
        /// Calls a generic virtual method and a generic interface method, each over a struct and a primitive, through
        /// the base type so the call is a real generic virtual dispatch (#529). Returns how many calls reached the
        /// override and echoed their argument; IL2CPP needs a generated instantiation for each.
        /// </summary>
        internal static int RunGenericVirtualCalls()
        {
            var probe = CreateGenericVirtualProbe();
            IGenericInterfaceProbe interfaceProbe = probe as IGenericInterfaceProbe;
            if (interfaceProbe == null)
                return -1;

            var value = new ProbeValue(7, 11L);
            var echoed = 0;
            if (probe.Echo(value).Equals(value))
                echoed++;
            if (probe.Echo(42) == 42)
                echoed++;
            if (interfaceProbe.EchoThroughInterface(value).Equals(value))
                echoed++;
            if (interfaceProbe.EchoThroughInterface(3L) == 3L)
                echoed++;

            // Count only the calls that both reached the override and returned the argument.
            return Math.Min(echoed, probe.Calls);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static GenericVirtualProbe CreateGenericVirtualProbe()
        {
            return new GenericVirtualProbeOverride();
        }

        internal static bool CheckArrayPoolOfStruct()
        {
            // The library rents struct arrays from ArrayPool<T>.Shared (PluginContext's response event signatures).
            // That struct is private, so this rents its own: the same generic code over a value type.
            var pool = ArrayPool<ProbeValue>.Shared;
            var array = pool.Rent(4);
            try
            {
                array[0] = new ProbeValue(1, 2L);
                array[3] = new ProbeValue(3, 4L);
                return array.Length >= 4 && array[0].Equals(new ProbeValue(1, 2L)) && array[3].B == 4L;
            }
            finally
            {
                pool.Return(array, clearArray: true);
            }
        }

        internal static bool CheckListOfStringTuples()
        {
            // HPACK keeps header fields as List<(string, string)>; IndexOf goes through the default equality
            // comparer of the tuple, which IL2CPP must have generated.
            var list = new List<(string Name, string Value)> { ("a", "1"), ("b", "2") };
            list.Add(("c", "3"));
            return list.Count == 3 && list.IndexOf(("b", "2")) == 1 && list[2].Value == "3";
        }

        private static bool CheckCancellation()
        {
            // Verify CancellationTokenSource is not stripped/broken
            using var cts = new CancellationTokenSource();
            if (cts.Token.CanBeCanceled != true) return false;

            cts.Cancel();
            return cts.IsCancellationRequested;
        }

        internal static bool CheckCoreReflection()
        {
            // Verify the type metadata Core reads (names and owning assembly, e.g. in diagnostics) survives
            // stripping. TurboHTTP never resolves a type by name (#186), so this check does not either:
            // Type.GetType is banned under IL2CPP/AOT (Tools~/ci/BannedSymbols.txt, #876).
            var type = typeof(PlatformInfo);
            return type.Assembly == typeof(IL2CPPCompatibility).Assembly
                && type.Name == nameof(PlatformInfo)
                && !string.IsNullOrEmpty(type.AssemblyQualifiedName);
        }

        private readonly struct ProbeValue : IEquatable<ProbeValue>
        {
            public readonly int A;
            public readonly long B;

            public ProbeValue(int a, long b)
            {
                A = a;
                B = b;
            }

            public bool Equals(ProbeValue other) => A == other.A && B == other.B;
            public override bool Equals(object obj) => obj is ProbeValue other && Equals(other);
            public override int GetHashCode() => A ^ B.GetHashCode();
        }

        private interface IGenericInterfaceProbe
        {
            T EchoThroughInterface<T>(T value);
        }

        private abstract class GenericVirtualProbe
        {
            public int Calls;

            public abstract T Echo<T>(T value);
        }

        private sealed class GenericVirtualProbeOverride : GenericVirtualProbe, IGenericInterfaceProbe
        {
            public override T Echo<T>(T value)
            {
                Calls++;
                return value;
            }

            public T EchoThroughInterface<T>(T value)
            {
                Calls++;
                return value;
            }
        }

        private sealed class ProbeBodySource : IResponseBodySource
        {
            public bool Disposed;

            public long? Length => 1;

            public bool TryGetBufferedData(out ReadOnlyMemory<byte> data)
            {
                data = default;
                return false;
            }

            public bool TryDetachBufferedBody(out DetachedBufferedBody body)
            {
                body = default;
                return false;
            }

            public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
            {
                await Task.Yield();
                destination.Span[0] = 42;
                return 1;
            }

            public ValueTask DrainAsync(CancellationToken ct) => default;

            public void Abort()
            {
            }

            public async ValueTask<HttpHeaders> GetTrailersAsync(CancellationToken ct)
            {
                await Task.Yield();
                var trailers = new HttpHeaders();
                trailers.Set("x-probe", "1");
                return trailers;
            }

            public async ValueTask DisposeAsync()
            {
                await Task.Yield();
                Disposed = true;
            }
        }
    }
}
