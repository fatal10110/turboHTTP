using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace TurboHTTP.Tests
{
    [TestFixture]
    public class AssertAsyncTests
    {
        [Test]
        [Timeout(2000)]
        public void ThrowsAsync_TaskDelegate_DoesNotDeadlockCapturedSynchronizationContext()
        {
            var priorContext = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new NonPumpingSynchronizationContext());

                var ex = AssertAsync.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("task boom");
                });

                Assert.That(ex.Message, Is.EqualTo("task boom"));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorContext);
            }
        }

        [Test]
        [Timeout(2000)]
        public void ThrowsAsync_ValueTaskDelegate_DoesNotDeadlockCapturedSynchronizationContext()
        {
            var priorContext = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new NonPumpingSynchronizationContext());

                var ex = AssertAsync.ThrowsAsync<InvalidOperationException>(
                    new Func<ValueTask>(async () =>
                    {
                        await Task.Yield();
                        throw new InvalidOperationException("valuetask boom");
                    }),
                    preferValueTask: true);

                Assert.That(ex.Message, Is.EqualTo("valuetask boom"));
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorContext);
            }
        }

        // #882: ThrowsAsync matches the exact type its docs promise; a subclass needs ThrowsInstanceOfAsync.
        [Test]
        [Timeout(10000)]
        public void ThrowsAsync_DerivedType_FailsWithTheWrongTypeMessageAndInner()
        {
            var thrown = new ObjectDisposedException("subject");

            var failure = Assert.Throws<Exception>(() => AssertAsync.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await Task.Yield();
                throw thrown;
            }));

            Assert.AreEqual(
                "Expected exception of type InvalidOperationException, but got ObjectDisposedException.",
                failure.Message);
            Assert.AreSame(thrown, failure.InnerException);
        }

        [Test]
        [Timeout(10000)]
        public void ThrowsAsync_EveryOverload_RejectsADerivedType()
        {
            Assert.Throws<Exception>(() => AssertAsync.ThrowsAsync<InvalidOperationException>(
                () => ThrowDerivedAsync(), TimeSpan.FromSeconds(5)));
            Assert.Throws<Exception>(() => AssertAsync.ThrowsAsync<InvalidOperationException>(
                new Func<ValueTask>(async () => await ThrowDerivedAsync())));
            Assert.Throws<Exception>(() => AssertAsync.ThrowsAsync<InvalidOperationException, int>(
                new Func<ValueTask<int>>(async () => await ThrowDerivedWithResultAsync())));
            Assert.Throws<Exception>(() => AssertAsync.ThrowsAsync<InvalidOperationException, int>(
                () => ThrowDerivedWithResultAsync()));
        }

        [Test]
        [Timeout(10000)]
        public void ThrowsInstanceOfAsync_EveryOverload_AcceptsADerivedType()
        {
            Assert.IsInstanceOf<ObjectDisposedException>(
                AssertAsync.ThrowsInstanceOfAsync<InvalidOperationException>(() => ThrowDerivedAsync()));
            Assert.IsInstanceOf<ObjectDisposedException>(
                AssertAsync.ThrowsInstanceOfAsync<InvalidOperationException>(
                    () => ThrowDerivedAsync(), TimeSpan.FromSeconds(5)));
            Assert.IsInstanceOf<ObjectDisposedException>(
                AssertAsync.ThrowsInstanceOfAsync<InvalidOperationException>(
                    new Func<ValueTask>(async () => await ThrowDerivedAsync())));
            Assert.IsInstanceOf<ObjectDisposedException>(
                AssertAsync.ThrowsInstanceOfAsync<InvalidOperationException, int>(
                    new Func<ValueTask<int>>(async () => await ThrowDerivedWithResultAsync())));
            Assert.IsInstanceOf<ObjectDisposedException>(
                AssertAsync.ThrowsInstanceOfAsync<InvalidOperationException, int>(
                    () => ThrowDerivedWithResultAsync()));
        }

        [Test]
        [Timeout(10000)]
        public void ThrowsAsyncAndThrowsInstanceOfAsync_ExactType_AreAccepted()
        {
            var exact = AssertAsync.ThrowsAsync<ObjectDisposedException>(() => ThrowDerivedAsync());
            Assert.AreEqual(typeof(ObjectDisposedException), exact.GetType());

            var viaBase = AssertAsync.ThrowsInstanceOfAsync<ObjectDisposedException>(() => ThrowDerivedAsync());
            Assert.AreEqual(typeof(ObjectDisposedException), viaBase.GetType());
        }

        [Test]
        [Timeout(10000)]
        public void ThrowsInstanceOfAsync_NothingThrownOrUnrelatedType_Fails()
        {
            var none = Assert.Throws<Exception>(() => AssertAsync.ThrowsInstanceOfAsync<InvalidOperationException>(
                async () => await Task.Yield()));
            StringAssert.Contains("no exception was thrown", none.Message);

            var unrelated = Assert.Throws<Exception>(() => AssertAsync.ThrowsInstanceOfAsync<InvalidOperationException>(
                async () =>
                {
                    await Task.Yield();
                    throw new ArgumentException("other");
                }));
            Assert.IsInstanceOf<ArgumentException>(unrelated.InnerException);
        }

        [Test]
        [Timeout(10000)]
        public void TestHelpersAssertThrowsAsync_DerivedType_FailsButInstanceOfVariantAccepts()
        {
            AssertAsync.Run(async () =>
            {
                Exception failure = null;
                try
                {
                    await TestHelpers.AssertThrowsAsync<InvalidOperationException>(() => ThrowDerivedAsync());
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                Assert.IsInstanceOf<AssertionException>(failure);
                Assert.IsInstanceOf<ObjectDisposedException>(failure.InnerException);

                var exact = await TestHelpers.AssertThrowsAsync<ObjectDisposedException>(() => ThrowDerivedAsync());
                Assert.AreEqual(typeof(ObjectDisposedException), exact.GetType());

                var viaBase = await TestHelpers.AssertThrowsInstanceOfAsync<InvalidOperationException>(
                    () => ThrowDerivedAsync(),
                    ex => ex is ObjectDisposedException);
                Assert.IsInstanceOf<ObjectDisposedException>(viaBase);

                Exception predicateFailure = null;
                try
                {
                    await TestHelpers.AssertThrowsInstanceOfAsync<InvalidOperationException>(
                        () => ThrowDerivedAsync(),
                        _ => false,
                        "predicate rejected");
                }
                catch (Exception ex)
                {
                    predicateFailure = ex;
                }

                Assert.IsInstanceOf<AssertionException>(predicateFailure);
                Assert.AreEqual("predicate rejected", predicateFailure.Message);
            });
        }

        private static async Task ThrowDerivedAsync()
        {
            await Task.Yield();
            throw new ObjectDisposedException("subject");
        }

        private static async Task<int> ThrowDerivedWithResultAsync()
        {
            await Task.Yield();
            throw new ObjectDisposedException("subject");
        }

        private sealed class NonPumpingSynchronizationContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object state)
            {
                _ = d;
                _ = state;
            }

            public override void Send(SendOrPostCallback d, object state)
            {
                _ = d;
                _ = state;
            }
        }
    }
}
