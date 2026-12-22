using System;
using System.Buffers;
using System.Text;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    [TestFixture]
    public class DetachedBufferedBodyTests
    {
        [Test]
        public void DetachOwner_OnReadonlyField_TransfersOwnerOnce()
        {
            var owner = new ProbeOwner();
            var holder = new DetachedBodyHolder(new DetachedBufferedBody(Encoding.UTF8.GetBytes("payload"), owner));

            var detachedOwner = holder.Body.DetachOwner();

            Assert.AreSame(owner, detachedOwner);
            Assert.IsNull(holder.Body.DetachOwner());

            detachedOwner.Dispose();
            Assert.AreEqual(1, owner.DisposeCalls);
        }

        [Test]
        public void DisposeOwnedResources_OnReadonlyField_DisposesOwnerOnce()
        {
            var owner = new ProbeOwner();
            var holder = new DetachedBodyHolder(new DetachedBufferedBody(Encoding.UTF8.GetBytes("payload"), owner));

            holder.Body.DisposeOwnedResources();
            holder.Body.DisposeOwnedResources();

            Assert.AreEqual(1, owner.DisposeCalls);
        }

        /// <summary>#518: the public way to read a detached body and release its owner.</summary>
        [Test]
        public void SequenceAndDispose_OnReadonlyField_ReadTheBodyAndDisposeOwnerOnce()
        {
            var owner = new ProbeOwner();
            var holder = new DetachedBodyHolder(new DetachedBufferedBody(Encoding.UTF8.GetBytes("payload"), owner));

            Assert.AreEqual("payload", Encoding.UTF8.GetString(holder.Body.Sequence.ToArray()));
            Assert.AreEqual(0, owner.DisposeCalls);

            holder.Body.Dispose();
            holder.Body.Dispose();

            Assert.AreEqual(1, owner.DisposeCalls);
            Assert.IsNull(holder.Body.DetachOwner());
        }

        [Test]
        public void Dispose_AfterDetachOwner_LeavesTheOwnerToItsNewHolder()
        {
            var owner = new ProbeOwner();
            var body = new DetachedBufferedBody(Encoding.UTF8.GetBytes("payload"), owner);

            var detachedOwner = body.DetachOwner();
            body.Dispose();

            Assert.AreSame(owner, detachedOwner);
            Assert.AreEqual(0, owner.DisposeCalls);
        }

        private readonly struct DetachedBodyHolder
        {
            public DetachedBodyHolder(DetachedBufferedBody body)
            {
                Body = body;
            }

            public DetachedBufferedBody Body { get; }
        }

        private sealed class ProbeOwner : IDisposable
        {
            public int DisposeCalls { get; private set; }

            public void Dispose()
            {
                DisposeCalls++;
            }
        }
    }
}
