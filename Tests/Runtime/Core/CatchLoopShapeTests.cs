using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1324: on Windows IL2CPP (Unity 2022.3, C++ configuration Release) the interceptor loop of
    /// <c>UHttpClient.Dispose</c> loses its place after a caught exception. Each test is one way to write that loop,
    /// so one player run shows which of them keep their place there.
    /// </summary>
    /// <remarks>
    /// <see cref="CurrentLoop"/> is a copy of the product loop and the control. When it passes in a player in which
    /// <see cref="CatchLoopClientDisposeTests"/> fails, this assembly does not reproduce the defect, and the other
    /// shapes prove nothing.
    /// </remarks>
    [TestFixture]
    public sealed class CatchLoopShapeTests
    {
        private static readonly Action<object, string> DisposeThroughDelegate = DisposeComponent;

        [Test]
        public void CurrentLoop([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, DisposeInterceptorsQuietly);
        }

        [Test]
        public void NoInliningHelper([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopOverNoInliningHelper);
        }

        [Test]
        public void HelperThroughDelegate([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopOverDelegate);
        }

        [Test]
        public void HelperReturnsTheException([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopOverReturningHelper);
        }

        [Test]
        public void CatchInTheBody([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopWithCatchInTheBody);
        }

        [Test]
        public void EmptyCatchInTheBody([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopWithEmptyCatch);
        }

        [Test]
        public void CatchOnlyStoresTheException([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopWithStoringCatch);
        }

        [Test]
        public void IndexAdvancedInFinally([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopAdvancingInFinally);
        }

        [Test]
        public void AscendingIndex([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopWithAscendingIndex);
        }

        [Test]
        public void IndexOnTheHeap([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopWithHeapIndex);
        }

        [Test]
        public void VolatileIndexOnTheHeap([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopWithVolatileHeapIndex);
        }

        [Test]
        public void CopiedArrayFor([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopOverArrayByIndex);
        }

        [Test]
        public void CopiedArrayForeach([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, LoopOverReversedArray);
        }

        [Test]
        public void Recursion([Values("....", ".X", ".X..", "XX.X", "XXXX")] string items)
        {
            Check(items, interceptors => DisposeFrom(interceptors, interceptors.Count - 1));
        }

        private static void Check(string items, Action<IList<IHttpInterceptor>> loop)
        {
            var trace = new CatchLoopTrace(items);
            var interceptors = new List<IHttpInterceptor>(trace.Count);
            for (int i = 0; i < trace.Count; i++)
                interceptors.Add(new TracedInterceptor(trace, i));
            trace.OnOverrun = interceptors.Clear;

            trace.Run(() => loop(interceptors));

            trace.AssertVisited(trace.LastToFirst);
        }

        // ---- The product loop (UHttpClient.Dispose.cs). Keep both members identical to it: this is the control. ----

        private static void DisposeInterceptorsQuietly(IList<IHttpInterceptor> interceptors)
        {
            if (interceptors == null)
                return;

            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                DisposeComponent(interceptors[i], "Interceptor");
            }
        }

        private static void DisposeComponent(object component, string label)
        {
            if (!(component is IDisposable disposable))
                return;

            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log($"[TurboHTTP] {label} dispose failed", ex);
            }
        }

        // ---- The catch stays in a helper ----

        // Tried in the product and did not help (#1324): expected to fail wherever CurrentLoop fails.
        private static void LoopOverNoInliningHelper(IList<IHttpInterceptor> interceptors)
        {
            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                DisposeComponentNoInlining(interceptors[i], "Interceptor");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DisposeComponentNoInlining(object component, string label)
        {
            if (!(component is IDisposable disposable))
                return;

            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                TurboDiagnostics.Log($"[TurboHTTP] {label} dispose failed", ex);
            }
        }

        private static void LoopOverDelegate(IList<IHttpInterceptor> interceptors)
        {
            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                DisposeThroughDelegate(interceptors[i], "Interceptor");
            }
        }

        private static void LoopOverReturningHelper(IList<IHttpInterceptor> interceptors)
        {
            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                var error = TryDispose(interceptors[i]);
                if (error != null)
                    TurboDiagnostics.Log("[TurboHTTP] Interceptor dispose failed", error);
            }
        }

        private static Exception TryDispose(object component)
        {
            if (!(component is IDisposable disposable))
                return null;

            try
            {
                disposable.Dispose();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        // ---- The catch is in the loop body ----

        private static void LoopWithCatchInTheBody(IList<IHttpInterceptor> interceptors)
        {
            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                if (!(interceptors[i] is IDisposable disposable))
                    continue;

                try
                {
                    disposable.Dispose();
                }
                catch (Exception ex)
                {
                    TurboDiagnostics.Log("[TurboHTTP] Interceptor dispose failed", ex);
                }
            }
        }

        private static void LoopWithEmptyCatch(IList<IHttpInterceptor> interceptors)
        {
            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                if (!(interceptors[i] is IDisposable disposable))
                    continue;

                try
                {
                    disposable.Dispose();
                }
                catch
                {
                }
            }
        }

        private static void LoopWithStoringCatch(IList<IHttpInterceptor> interceptors)
        {
            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                if (!(interceptors[i] is IDisposable disposable))
                    continue;

                Exception error = null;
                try
                {
                    disposable.Dispose();
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                if (error != null)
                    TurboDiagnostics.Log("[TurboHTTP] Interceptor dispose failed", error);
            }
        }

        // ---- Another place for the loop state ----

        private static void LoopAdvancingInFinally(IList<IHttpInterceptor> interceptors)
        {
            int i = interceptors.Count - 1;
            while (i >= 0)
            {
                try
                {
                    DisposeComponent(interceptors[i], "Interceptor");
                }
                finally
                {
                    i--;
                }
            }
        }

        private static void LoopWithAscendingIndex(IList<IHttpInterceptor> interceptors)
        {
            int count = interceptors.Count;
            for (int i = 0; i < count; i++)
            {
                DisposeComponent(interceptors[count - 1 - i], "Interceptor");
            }
        }

        private static void LoopWithHeapIndex(IList<IHttpInterceptor> interceptors)
        {
            var state = new LoopState { Interceptors = interceptors, Index = interceptors.Count - 1 };
            while (state.Index >= 0)
            {
                DisposeComponent(state.Interceptors[state.Index], "Interceptor");
                state.Index--;
            }
        }

        private static void LoopWithVolatileHeapIndex(IList<IHttpInterceptor> interceptors)
        {
            var state = new LoopState { Interceptors = interceptors, Index = interceptors.Count - 1 };
            while (Volatile.Read(ref state.Index) >= 0)
            {
                DisposeComponent(state.Interceptors[Volatile.Read(ref state.Index)], "Interceptor");
                Volatile.Write(ref state.Index, Volatile.Read(ref state.Index) - 1);
            }
        }

        private static void LoopOverArrayByIndex(IList<IHttpInterceptor> interceptors)
        {
            var copy = new IHttpInterceptor[interceptors.Count];
            interceptors.CopyTo(copy, 0);
            for (int i = copy.Length - 1; i >= 0; i--)
            {
                DisposeComponent(copy[i], "Interceptor");
            }
        }

        private static void LoopOverReversedArray(IList<IHttpInterceptor> interceptors)
        {
            var copy = new IHttpInterceptor[interceptors.Count];
            interceptors.CopyTo(copy, 0);
            Array.Reverse(copy);
            foreach (var interceptor in copy)
            {
                DisposeComponent(interceptor, "Interceptor");
            }
        }

        private static void DisposeFrom(IList<IHttpInterceptor> interceptors, int index)
        {
            if (index < 0)
                return;

            DisposeComponent(interceptors[index], "Interceptor");
            DisposeFrom(interceptors, index - 1);
        }

        private sealed class LoopState
        {
            public IList<IHttpInterceptor> Interceptors;
            public int Index;
        }

        private sealed class TracedInterceptor : IHttpInterceptor, IDisposable
        {
            private readonly CatchLoopTrace _trace;
            private readonly int _index;

            public TracedInterceptor(CatchLoopTrace trace, int index)
            {
                _trace = trace;
                _index = index;
            }

            public DispatchFunc Wrap(DispatchFunc next) => next;

            public void Dispose() => _trace.Visit(_index);
        }
    }
}
