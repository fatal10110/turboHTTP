using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport;
using TurboHTTP.Transport.Connection;
using TurboHTTP.Transport.Tcp;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>
    /// #850: <see cref="TcpConnectionPool(ConnectionPoolOptions, TlsBackend)"/> takes every pool option, and the
    /// transport's own pools are built through it, so their defaults come from <see cref="ConnectionPoolOptions"/>.
    /// </summary>
    [TestFixture]
    public class TcpConnectionPoolOptionsConstructorTests
    {
        [Test]
        public void OptionsConstructor_TakesEveryOption_AndTheBackend()
        {
            var options = CreateCustomOptions();
            using var pool = new TcpConnectionPool(options, TlsBackend.SslStream);

            AssertPoolMatches(options, TlsBackend.SslStream, pool);
        }

        [Test]
        public void OptionsConstructor_CopiesTheOptions()
        {
            var options = CreateCustomOptions();
            using var pool = new TcpConnectionPool(options);

            options.HappyEyeballs.FamilyStaggerDelay = TimeSpan.FromMilliseconds(999);

            Assert.AreEqual(
                TimeSpan.FromMilliseconds(321),
                Field<HappyEyeballsOptions>(pool, "_happyEyeballsOptions").FamilyStaggerDelay);
        }

        [Test]
        public void OptionsConstructor_NullOptions_Throws()
        {
            ConnectionPoolOptions options = null;
            Assert.AreEqual(
                "options",
                Assert.Throws<ArgumentNullException>(() => new TcpConnectionPool(options)).ParamName);
        }

        [Test]
        public void TransportPools_UseTheOptionsDefaultsAndTheOptions()
        {
            using var created = new RawSocketTransport(tlsBackend: TlsBackend.SslStream);
            AssertPoolMatches(new ConnectionPoolOptions(), TlsBackend.SslStream, created.Pool);

            var options = CreateCustomOptions();
            using var registered = (RawSocketTransport)RawSocketTransport.Registration.CreateWithOptions(
                TlsBackend.SslStream, options, new Http2Options(), new StreamingOptions());
            AssertPoolMatches(options, TlsBackend.SslStream, registered.Pool);
        }

        private static ConnectionPoolOptions CreateCustomOptions() => new ConnectionPoolOptions
        {
            MaxConnectionsPerHost = 41,
            ConnectionIdleTimeout = TimeSpan.FromSeconds(33),
            DnsTimeoutMs = 1234,
            ConnectTimeout = TimeSpan.FromSeconds(7),
            ReusedConnectionFirstByteTimeout = TimeSpan.FromSeconds(3),
            HappyEyeballs = new HappyEyeballsOptions { FamilyStaggerDelay = TimeSpan.FromMilliseconds(321) },
            SocketIoMode = SocketIoMode.PollSelect
        };

        private static void AssertPoolMatches(ConnectionPoolOptions options, TlsBackend backend, TcpConnectionPool pool)
        {
            var actual = new Dictionary<string, object>
            {
                [nameof(options.MaxConnectionsPerHost)] = Field<int>(pool, "_maxConnectionsPerHost"),
                [nameof(options.ConnectionIdleTimeout)] = Field<TimeSpan>(pool, "_connectionIdleTimeout"),
                [nameof(options.DnsTimeoutMs)] = Field<int>(pool, "_dnsTimeoutMs"),
                [nameof(options.ConnectTimeout)] = Field<TimeSpan>(pool, "_connectTimeout"),
                [nameof(options.ReusedConnectionFirstByteTimeout)] = pool.ReusedConnectionFirstByteTimeout,
                [nameof(options.HappyEyeballs)] = Field<HappyEyeballsOptions>(pool, "_happyEyeballsOptions"),
                [nameof(options.SocketIoMode)] = Field<SocketIoMode>(pool, "_socketIoMode")
            };

            // Every public option, so one added later fails here until the pool takes it.
            foreach (var property in typeof(ConnectionPoolOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.IsTrue(actual.TryGetValue(property.Name, out var value), $"{property.Name} is not checked");
                var expected = property.GetValue(options);
                if (expected is HappyEyeballsOptions happyEyeballs)
                    Assert.AreEqual(happyEyeballs.FamilyStaggerDelay, ((HappyEyeballsOptions)value).FamilyStaggerDelay);
                else
                    Assert.AreEqual(expected, value, property.Name);
            }

            Assert.AreEqual(backend, Field<TlsBackend>(pool, "_tlsBackend"));
        }

        private static T Field<T>(TcpConnectionPool pool, string name)
        {
            var field = typeof(TcpConnectionPool).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, name);
            return (T)field.GetValue(pool);
        }
    }
}
