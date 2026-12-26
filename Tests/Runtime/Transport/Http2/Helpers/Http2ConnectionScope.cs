using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
        // Weak: the leak check must still see a dropped response's finalizer run.
        private readonly List<(WeakReference<Http2Connection> Connection, WeakReference<BlockingStream> Reads)> _disposed =
            new List<(WeakReference<Http2Connection>, WeakReference<BlockingStream>)>();
        private readonly object _gate = new object();

        /// <summary>
        /// What each connection of the last <see cref="DisposeAll"/> still holds or waits for, and the state of the
        /// thread pool that has to run its loops (#1719).
        /// </summary>
        public string DescribeDisposed()
        {
            var text = new StringBuilder();
            lock (_gate)
            {
                foreach (var disposed in _disposed)
                {
                    text.Append(text.Length == 0 ? "" : "\n").Append("HTTP/2 connection: ").Append(
                        disposed.Connection.TryGetTarget(out var connection) ? connection.DescribeReleaseStateForTest() : "collected");
                    if (disposed.Reads.TryGetTarget(out var reads))
                        text.Append("; client stream: ").Append(reads.Describe());
                }
            }

            return text.Append(text.Length == 0 ? "" : "\n").Append(ThreadPoolState.Describe()).ToString();
        }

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
                _disposed.Clear();
                foreach (var scope in scopes)
                {
                    _disposed.Add((new WeakReference<Http2Connection>(scope.Connection),
                        new WeakReference<BlockingStream>(scope.Duplex.ClientReads)));
                }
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
