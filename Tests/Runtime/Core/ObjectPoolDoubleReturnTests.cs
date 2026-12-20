using NUnit.Framework;
using TurboHTTP.Core.Internal;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #1502: returning the same instance twice never stores it twice; the double return is a
    /// no-op counted in <see cref="ObjectPoolDiagnostics.DoubleReturnCount"/>.
    /// </summary>
    [TestFixture]
    public class ObjectPoolDoubleReturnTests
    {
        [Test]
        public void Return_SameInstanceTwice_StoredOnceAndCounted()
        {
            var pool = new ObjectPool<object>(() => new object(), capacity: 4);
            var item = pool.Rent();

            pool.Return(item);
            pool.Return(item);

            Assert.AreEqual(1, pool.Count, "the instance is stored once");
            var diagnostics = pool.GetDiagnostics();
            Assert.AreEqual(1, diagnostics.DoubleReturnCount);
            Assert.AreEqual(1, diagnostics.ReturnCount, "the double return is not a second return");
            Assert.AreEqual(0, diagnostics.DiscardCount);
            Assert.AreEqual(0, diagnostics.ActiveCount);

            var first = pool.Rent();
            var second = pool.Rent();
            Assert.AreSame(item, first);
            Assert.AreNotSame(first, second, "two rents must never hand out the same instance");
        }

        [Test]
        public void Return_SameInstanceTwice_DoesNotRunResetOnThePooledItem()
        {
            int resets = 0;
            var pool = new ObjectPool<object>(() => new object(), capacity: 4, reset: _ => resets++);
            var item = pool.Rent();

            pool.Return(item);
            pool.Return(item);

            Assert.AreEqual(1, resets, "reset must not touch an item that is already idle in the pool");
        }

        [Test]
        public void Return_AfterRentedAgain_IsALegitimateReturn()
        {
            var pool = new ObjectPool<object>(() => new object(), capacity: 4);
            var item = pool.Rent();
            pool.Return(item);
            Assert.AreSame(item, pool.Rent());

            pool.Return(item);

            Assert.AreEqual(1, pool.Count);
            var diagnostics = pool.GetDiagnostics();
            Assert.AreEqual(0, diagnostics.DoubleReturnCount);
            Assert.AreEqual(2, diagnostics.ReturnCount);
            Assert.AreEqual(0, diagnostics.ActiveCount);
        }

        [Test]
        public void ResetDiagnostics_ClearsDoubleReturnCount()
        {
            var pool = new ObjectPool<object>(() => new object(), capacity: 2);
            var item = pool.Rent();
            pool.Return(item);
            pool.Return(item);
            Assert.AreEqual(1, pool.GetDiagnostics().DoubleReturnCount);

            pool.ResetDiagnostics();

            Assert.AreEqual(0, pool.GetDiagnostics().DoubleReturnCount);
        }
    }
}
