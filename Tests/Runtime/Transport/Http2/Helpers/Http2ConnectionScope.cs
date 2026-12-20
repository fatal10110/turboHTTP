using System;
using System.Collections.Generic;
using System.IO;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2.Helpers
{
    /// <summary>
    /// An initialized test connection with both ends of its <see cref="TestDuplexStream"/> (#889).
    /// <see cref="Dispose"/> disposes the connection (cancelling its read loop) and both stream ends, so no
    /// read stays pending; it is idempotent. It deconstructs like the tuple the fixture helper returned before,
    /// so <c>var (conn, serverStream, _) = await CreateInitializedConnectionAsync()</c> keeps working.
    /// </summary>
    internal sealed class Http2ConnectionScope : IDisposable
    {
        public Http2ConnectionScope(Http2Connection connection, TestDuplexStream duplex)
        {
            Connection = connection ?? throw new ArgumentNullException(nameof(connection));
            Duplex = duplex ?? throw new ArgumentNullException(nameof(duplex));
        }

        public Http2Connection Connection { get; }
        public TestDuplexStream Duplex { get; }
        public Stream ServerStream => Duplex.ServerStream;

        public void Deconstruct(out Http2Connection conn, out Stream serverStream, out TestDuplexStream duplex)
        {
            conn = Connection;
            serverStream = Duplex.ServerStream;
            duplex = Duplex;
        }

        public void Dispose()
        {
            // Each Dispose is idempotent (Http2Connection._disposed, DuplexStreamEndpoint._disposed).
            Connection.Dispose();
            Duplex.ClientStream.Dispose();
            Duplex.ServerStream.Dispose();
        }
    }

    /// <summary>
    /// The scopes a fixture created during the running test, disposed by its <c>[TearDown]</c>, which NUnit runs
    /// after a failed assertion or an exception too: a test that never reaches its trailing
    /// <c>conn.Dispose()</c> leaves no connection reading (#889). Used by one fixture's tests, one test at a time.
    /// </summary>
    internal sealed class Http2ConnectionScopeTracker
    {
        private readonly List<Http2ConnectionScope> _scopes = new List<Http2ConnectionScope>();
        private readonly object _gate = new object();

        public Http2ConnectionScope Track(Http2ConnectionScope scope)
        {
            lock (_gate)
                _scopes.Add(scope);
            return scope;
        }

        /// <summary>Disposes every tracked scope (failures are collected and rethrown after all were disposed).</summary>
        public void DisposeAll()
        {
            Http2ConnectionScope[] scopes;
            lock (_gate)
            {
                scopes = _scopes.ToArray();
                _scopes.Clear();
            }

            List<Exception> failures = null;
            foreach (var scope in scopes)
            {
                try
                {
                    scope.Dispose();
                }
                catch (Exception ex)
                {
                    (failures ??= new List<Exception>()).Add(ex);
                }
            }

            if (failures != null)
                throw new AggregateException("Disposing the test's HTTP/2 connections failed.", failures);
        }
    }
}
