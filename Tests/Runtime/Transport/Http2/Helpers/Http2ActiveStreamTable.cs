using System.Collections.Concurrent;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// The active streams of a connection as tests inspect and seed them. Production code reaches them only through
    /// <see cref="Http2ActiveStreams"/>, whose lookups give a lease (#732).
    /// </summary>
    internal static class Http2ActiveStreamTable
    {
        internal static ConcurrentDictionary<int, Http2Stream> Of(Http2Connection connection)
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            var field = typeof(Http2Connection).GetField("_activeStreams", instance);
            Assert.IsNotNull(field);
            var table = typeof(Http2ActiveStreams).GetField("_streams", instance);
            Assert.IsNotNull(table);
            return (ConcurrentDictionary<int, Http2Stream>)table.GetValue(field.GetValue(connection));
        }
    }
}
