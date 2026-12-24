using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Middleware;

namespace TurboHTTP.Tests.Middleware
{
    /// <summary>
    /// #1457: the public cookie methods take no clock. The overloads with <c>utcNowOverride</c> are
    /// obsolete and keep their signature and behavior until the breaking release removes them.
    /// </summary>
    [TestFixture]
    public class CookieJarClockOverloadTests
    {
        private static readonly DateTime T0 = new DateTime(2020, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        private static readonly Uri Origin = new Uri("https://example.test/");

        [Test]
        public void StoreFromSetCookieHeaders_WithoutAClock_IsTheCurrentOverload()
        {
            AssertOverloads(
                "StoreFromSetCookieHeaders", typeof(void), typeof(Uri), typeof(IReadOnlyList<string>));
        }

        [Test]
        public void GetCookieHeader_WithoutAClock_IsTheCurrentOverload()
        {
            AssertOverloads(
                "GetCookieHeader", typeof(string), typeof(Uri), typeof(HttpMethod), typeof(bool));
        }

#pragma warning disable CS0618 // The obsolete overloads themselves are under test.
        [Test]
        public void ObsoleteOverloads_StillUseTheTimeTheyAreGiven()
        {
            // The jar's own clock is the current time, years after the cookie expired.
            var jar = new CookieJar(maxCookiesPerDomain: 1, maxTotalCookies: 1);
            jar.StoreFromSetCookieHeaders(Origin, new[] { "a=b; Max-Age=3600; Path=/" }, utcNowOverride: T0);

            Assert.AreEqual("a=b", jar.GetCookieHeader(Origin, HttpMethod.GET, false, utcNowOverride: T0.AddMinutes(59)));
            Assert.IsNull(jar.GetCookieHeader(Origin, HttpMethod.GET, false, utcNowOverride: T0.AddMinutes(61)));
        }

        [Test]
        public void ObsoleteOverloads_WithNull_UseTheClockOfTheJar()
        {
            var clock = new CookieTestClock(T0);
            var jar = clock.NewJar();
            jar.StoreFromSetCookieHeaders(Origin, new[] { "a=b; Max-Age=3600; Path=/" }, null);

            clock.UtcNow = T0.AddMinutes(59);
            Assert.AreEqual("a=b", jar.GetCookieHeader(Origin, HttpMethod.GET, false, null));

            clock.UtcNow = T0.AddMinutes(61);
            Assert.IsNull(jar.GetCookieHeader(Origin, HttpMethod.GET, false, null));
        }
#pragma warning restore CS0618

        private static void AssertOverloads(string name, Type returnType, params Type[] parameters)
        {
            var current = typeof(CookieJar).GetMethod(name, parameters);
            Assert.IsNotNull(current, name + " needs an overload without utcNowOverride");
            Assert.AreEqual(returnType, current.ReturnType);
            Assert.IsNull(current.GetCustomAttribute<ObsoleteAttribute>());

            // The exact signature a caller compiled against an earlier release looks up.
            var withClock = new List<Type>(parameters) { typeof(DateTime?) };
            var old = typeof(CookieJar).GetMethod(name, withClock.ToArray());
            Assert.IsNotNull(old, "the old signature stays public until the breaking release");
            Assert.AreEqual(returnType, old.ReturnType);

            var obsolete = old.GetCustomAttribute<ObsoleteAttribute>();
            Assert.IsNotNull(obsolete, name + " with utcNowOverride must be obsolete");
            Assert.IsFalse(obsolete.IsError, "existing callers must keep compiling");

            // An optional clock would make a call without one ambiguous in intent and hide the warning.
            foreach (var parameter in old.GetParameters())
                Assert.IsFalse(parameter.IsOptional, parameter.Name + " must be required");
        }
    }
}
