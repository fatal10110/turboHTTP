using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #529: the IL2CPP self-check rows exercise what they name: a real generic virtual (and generic interface) call over
    /// a value type, ValueTask&lt;int&gt;/ValueTask&lt;HttpHeaders&gt; awaits through IResponseBodySource, ArrayPool over a
    /// struct and List&lt;(string, string)&gt;. Unity-free: Validate itself needs UnityEngine (PlatformTests covers it).
    /// </summary>
    [TestFixture]
    public sealed class IL2CPPCompatibilityProbeTests
    {
        [Test]
        public void GenericVirtualRow_DispatchesGenericVirtualCalls()
        {
            Assert.AreEqual(IL2CPPCompatibility.GenericVirtualCallCount, IL2CPPCompatibility.RunGenericVirtualCalls());
            Assert.IsTrue(IL2CPPCompatibility.CheckGenericVirtualMethods());
        }

        [Test]
        public void AsyncRow_AwaitsValueTasksThroughResponseBodySource()
        {
            // Run on the pool: the probe awaits Task.Yield, which would post back to a caller's synchronization context.
            var completed = Task.Run(() => IL2CPPCompatibility.RunValueTaskAwaitsAsync()).GetAwaiter().GetResult();

            Assert.AreEqual(IL2CPPCompatibility.ValueTaskAwaitCount, completed);
            Assert.IsTrue(IL2CPPCompatibility.CheckAsyncAwait());
        }

        [Test]
        public void ArrayPoolAndTupleListRows_Pass()
        {
            Assert.IsTrue(IL2CPPCompatibility.CheckArrayPoolOfStruct());
            Assert.IsTrue(IL2CPPCompatibility.CheckListOfStringTuples());
        }
    }
}
