#if NETCOREAPP
using System.Collections.Concurrent;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Http2;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// An idle connection that negotiated h2, for an origin remembered as HTTP/1.1 (#120): the request goes to the
    /// HTTP/2 hand-off, never out as HTTP/1.1.
    /// </summary>
    [TestFixture]
    public sealed class IdleHttp2ConnectionDispatchTests
    {
        [Test]
        public void KnownHttp11Origin_IdleH2Connection_IsUsedForHttp2()
        {
            AssertAsync.Run(async () =>
            {
                await WarmRequests.WithClientAsync(http2: true, async (client, origin) =>
                {
                    var manager = Field<Http2ConnectionManager>(client.Transport, "_h2Manager");
                    var route = RouteKey.Direct("origin.test", 443);
                    Field<ConcurrentDictionary<RouteKey, byte>>(manager, "_nonHttp2Origins")[route] = 0;

                    // The origin answers HTTP/2 only, and SendAsync checks for its 200.
                    await WarmRequests.SendAsync(client, origin, count: 2);

                    Assert.IsNotNull(manager.GetIfExists(route), "the connection was published as HTTP/2");
                });
            });
        }

        private static T Field<T>(object owner, string name) =>
            (T)owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(owner);
    }
}
#endif
