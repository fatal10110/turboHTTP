using System.Linq;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.PublicApi
{
    /// <summary>
    /// The tests of this folder prove that a customer can write the same code, so Core must not grant their
    /// assembly access to its internals (#76, #793).
    /// </summary>
    [TestFixture]
    public class PublicApiBoundaryTests
    {
        [Test]
        public void Core_GrantsThisAssemblyNoInternals()
        {
            // A stripped player build may hold no such attributes at all, so an empty list is not a failure.
            var friends = typeof(UHttpRequest).Assembly
                .GetCustomAttributes(typeof(InternalsVisibleToAttribute), inherit: false)
                .Cast<InternalsVisibleToAttribute>()
                .Select(grant => grant.AssemblyName)
                .ToArray();

            CollectionAssert.DoesNotContain(friends, "TurboHTTP.Tests.PublicApi");
        }
    }
}
