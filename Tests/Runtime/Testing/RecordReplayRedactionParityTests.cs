using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.JSON;
using TurboHTTP.Testing;

namespace TurboHTTP.Tests.Testing
{
    /// <summary>
    /// The match key of a recording is computed from the redacted request body, so redaction must keep writing the
    /// same bytes (#1791): the bodies Record mode stores are compared with <see cref="TreeBodyRedaction"/> over
    /// written and generated bodies.
    /// </summary>
    [TestFixture]
    public sealed class RecordReplayRedactionParityTests
    {
        private const string JsonType = "application/json";
        private const string FormType = "application/x-www-form-urlencoded";

        // Body text below is Latin-1: U+0080..U+00FF stand for one raw byte each, so a body can be invalid UTF-8.
        private static readonly string[] JsonDocuments =
        {
            // Roots, white space, byte-order marks.
            "null", "true", " \t\r\n false ", "\"password\"", "12", "[]", "{}", "[ ]", "{ }", " ", "\u00EF\u00BB\u00BF",
            "\u00EF\u00BB\u00BF{\"token\" : 1 }", "\u00EF\u00BB\u00BF\u00EF\u00BB\u00BF{\"token\":1}", "\u00EF\u00BB\u00BF {\"a\":1}",
            " {\"token\" : \"x\" , \"a\" : [ 1 , 2 ] }\r\n", "\u000B{\"token\":1}", "{\"token\":1}\u0000", "\u00A0{\"token\":1}",

            // Sensitive values of every kind, names in every spelling.
            "{\"token\":null,\"a\":{\"Access-Token\":[1,{\"b\":2}],\"API.Key\":{}},\"b\":[{\"pass word\":true},[]]}",
            "{\"token\":\"[REDACTED]\"}", "{ \"token\":\"[REDACTED]\" }", "{\"p\\u0061ssword\":1}", "{\"\\u0070\\u0041SSWORD\":1,\"x\":0}",
            "{\"to\\/ken\":1,\"tok\\u0065n\":2}", "{\"\":1,\" \":2,\"_\":3,\"token\":4}", "{\"\\t\":1,\"token\\n\":2}",
            "{\"pa\u00C5\u00BFsword\":1,\"to\u00E2\u0084\u00AAen\":2,\"\u00C4\u00B0d\":3}", "{\"na\u00C3\u00AFve\":1,\"NA\u00C3\u008FVE\":2,\"\u00F0\u009F\u0098\u0080\":3}",
            "{\"\\ud83d\\ude00\":1,\"token\":2}", "{\"\u00FF\":1,\"\\uFFFD\":2,\"\u00EF\u00BF\u00BD\":3,\"token\":4}",

            // Duplicate names: the last value, at the first one's place.
            "{\"a\":1,\"b\":2,\"a\":3,\"token\":0}", "{\"token\":1,\"a\":2,\"token\":{\"b\":3}}", "{\"a\":{\"token\":1},\"a\":2}",
            "{\"a\":{\"token\":1},\"a\":2,\"code\":3}", "{\"a\":2,\"a\":{\"token\":1}}", "{\"a\":1,\"\\u0061\":2,\"a\":{\"a\":1,\"a\":[2],\"token\":3},\"b\":4}",
            "{\"x\":[{\"a\":1,\"a\":2}],\"token\":1,\"x\":[{\"b\":1,\"c\":2,\"b\":3},{\"c\":1,\"c\":2}],\"y\":{\"d\":1,\"d\":2}}",
            "{\"a\":1,\"a\":1e999,\"token\":1}", "{\"a\":1e999,\"a\":1,\"token\":1}", "{\"\u00E2\u0082\":1,\"token\":2,\"\u00FF\u00FF\":3,\"\u00FF\":4}",
            "{\"\\n\":1,\"\\u000a\":2,\"\\u000A\":3,\"token\":4}", "{\"\\ud83d\\ude00\":1,\"\u00F0\u009F\u0098\u0080\":2,\"token\":3}",

            // Strings: escapes, controls, surrogates, invalid UTF-8.
            "{\"token\":1,\"s\":\"\\\"\\\\\\/\\b\\f\\n\\r\\t\\u0000\\u001f\\u001F\\u007f\\u0080\\u2028\\u20ac\\uFFFF\\uFEFF\"}",
            "{\"token\":1,\"s\":\"\u007F\u00C2\u0080\u00E2\u0080\u00A8\u00F4\u008F\u00BF\u00BF\"}", "{\"token\":1,\"s\":\"\\uD83D\\uDE00\\ud83d\\ude00\"}",
            "{\"token\":1,\"s\":\"\\ud83d\"}", "{\"token\":1,\"s\":\"\\ude00\"}", "{\"token\":1,\"s\":\"\\ud83d\\ud83d\"}", "{\"token\":1,\"s\":\"\\ud83d\\n\"}",
            "{\"token\":1,\"s\":\"\\ud83dx\"}", "{\"token\":1,\"s\":\"\\u12\"}", "{\"token\":1,\"s\":\"\\u 123\"}", "{\"token\":1,\"s\":\"\\x\"}",
            "{\"token\":1,\"s\":\"\\U0041\"}", "{\"token\":1,\"s\":\"\n\"}", "{\"token\":1,\"s\":\"\u0000\"}", "{\"token\":1,\"s\":\"\\\u00C3\u00A9\"}",
            "{\"token\":1,\"s\":\"\u00ED\u00A0\u00BD\u00ED\u00B8\u0080\"}", "{\"token\":1,\"s\":\"\u00C0\u0080\u00C1\u00BF\u00E0\u0080\u0080\u00F0\u0080\u0080\u0080\"}",
            "{\"token\":1,\"s\":\"\u00F5\u0080\u0080\u0080\u00F4\u0090\u0080\u0080\u00FE\u00FF\"}", "{\"token\":1,\"s\":\"\u0080\u0080\u0080\u0080\u0080\u0080\"}",
            "{\"token\":1,\"s\":\"\u00E2\u0082\"}", "{\"token\":1,\"s\":\"\u00E2\u0082x\u00F0\u009F\u0098\"}", "{\"token\":1,\"s\":\"\u00F0\u009F\u0098\u0080\u0080\u0080\"}",
            "{\"s\":\"\u00FF\"}", "{\"token\":\"\u00FF\"}", "{\"token\":1}\u00FF", "{\"token\":1,\"s\":\"\u00E2\\u0082\"}",

            // Numbers.
            "{\"token\":0,\"n\":[0,-0,1,-1,10,123456789012345678,-123456789012345678,999999999999999999,1000000000000000000]}",
            "{\"token\":0,\"n\":[9223372036854775807,9223372036854775808,-9223372036854775808,-9223372036854775809]}",
            "{\"token\":0,\"n\":[18446744073709551615,18446744073709551616,123456789012345678901234567890]}",
            "{\"token\":0,\"n\":[0.0,-0.0,1.0,1.10,0.1,1e2,1E+2,1e-2,1.5e300,5e-324,1e-400,0e999,2.2250738585072014E-308]}",
            "{\"token\":0,\"n\":1.7976931348623157e308}", "{\"token\":0,\"n\":1.7976931348623159e308}", "{\"token\":0,\"n\":-1e400}", "{\"token\":1e400}",
            "{\"token\":0,\"n\":01}", "{\"token\":0,\"n\":-01}", "{\"token\":0,\"n\":-}", "{\"token\":0,\"n\":1.}", "{\"token\":0,\"n\":.5}", "{\"token\":0,\"n\":+1}",
            "{\"token\":0,\"n\":1e}", "{\"token\":0,\"n\":1e+}", "{\"token\":0,\"n\":NaN}", "{\"token\":0,\"n\":1\u00B2}",

            // Broken documents.
            "{\"token\":1,}", "{\"token\":1,\"a\"}", "{\"token\":1,\"a\":}", "{\"token\" 1}", "{token:1}", "{'token':1}", "{,}", "[1,]", "[,]", "[1 2]", "{\"token\":[1}",
            "{\"token\":1}}", "{\"token\":1}{}", "{\"token\":tru}", "{\"token\":nulL}", "{\"token\":True}", "{\"token\":truex}", "[", "{", "\"", "\"\\", "\"\\u", "-", "t"
        };

        private static readonly string[] FormBodies =
        {
            "&", "=", "a", "token", "=x", "&&=&", "token=", "token=secret", "a=1&token=secret&b=2", "token=a=b=c&x", "token&token=1",
            "TOKEN=1&Access-Token=2&access%5Ftoken=3&access+token=4&%61ccess_token=5&access%2Dtoken=6&api%2Ekey=7&api%20key=8",
            "access%5ftoken=1&access%255Ftoken=2&access%token=3&access%5token=4&token%=5&token%5=6&%=7&%%74oken=8", "t%6Fken=1&t%6fken=2&%74%6F%6B%65%6E=3",
            "+=1&%20=2&%5F=3&_=4&token%00=5&%0Atoken=6&token%0D%0A=7", "user%5Btoken%5D=1&user%5B%5D=2", "a%26token=1&a%3Dtoken=2",
            "na%C3%AFve=1&NA%C3%8FVE=2&na\u00C3\u00AFve=3&na%EFve=4&%F0%9F%98%80=5", "to%E2%84%AAen=1&to\u00E2\u0084\u00AAen=2&pa%C5%BFsword=3",
            "token=\u00C3\u00A9&x=\u00F0\u009F\u0098\u0080", "token=\u00FF", "a=\u00C3", "token=1&a=\u00ED\u00A0\u0080", "\u00EF\u00BB\u00BFtoken=1&token=2",
            "token=1\r\n", " token =1", "a=1;token=2", "%C3%28token=1&token%C3=2&%ED%A0%80=3&token=4"
        };

        private static readonly string[] JsonNames =
        {
            "token", "password", "Access-Token", "api.key", "p\\u0061ssword", "a", "\\u0061", "b", "id", "", " ", "_", "na\u00C3\u00AFve", "NA\\u00cfVE",
            "\u00F0\u009F\u0098\u0080", "\\ud83d\\uDE00", "\u00FF", "\u00E2\u0082", "\\ufffd", "x\\n", "x\\u000A", "to\u00E2\u0084\u00AAen", "a long name with several words in it"
        };

        private static readonly string[] JsonTextParts =
        {
            "plain", " ", "\\\"", "\\\\", "\\/", "\\n", "\\u0001", "\\u001F", "\\u00e9", "\\uD83D\\uDE00", "\u00C3\u00A9", "\u00D0\u009F\u00D1\u0080", "\u00E2\u0082\u00AC",
            "\u00F0\u009F\u0098\u0080", "\u007F", "\u00FF", "\u0080\u0080\u0080\u0080\u0080", "\u00E2\u0082", "\u00F0\u009F", "\u00ED\u00A0\u0080", "\u00C0\u00AF"
        };

        // Rare parts that make the whole document invalid.
        private static readonly string[] JsonBrokenTextParts = { "\\ud800", "\\udc00", "\\ud800\\u0041", "\\q", "\u0001", "\\u00g0" };

        private static readonly string[] JsonNumbers =
        {
            "0", "-0", "7", "-12", "1.0", "0.1", "1e2", "-1.5E-7", "123456789012345678", "1234567890123456789", "9223372036854775808", "18446744073709551616",
            "3.141592653589793238", "1E300", "4.9e-324", "0.000001", "100000000000000000000"
        };

        private static readonly string[] FormNames =
        {
            "token", "Access_Token", "access%5Ftoken", "access+token", "a", "b%5B0%5D", "", "%", "%7", "t%6Fken", "na%C3%AFve", "na\u00C3\u00AFve", "%FF", "%C3", "sig", "+", "%2B"
        };

        private static readonly string[] FormValues = { "", "1", "a+b", "%20", "=", "x=y", "\u00C3\u00A9", "%", "secret" };

        private string _path;

        [SetUp]
        public void SetUp()
        {
            JsonModuleRegistration.EnsureRegistered();
            _path = Path.Combine(TestTempPath.Root, "turbohttp-rr-parity-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void WrittenJsonBodies_AreStoredAsBefore(bool customPolicy)
        {
            var bodies = new List<byte[]>();
            foreach (var document in JsonDocuments)
                bodies.Add(Bytes(document));
            foreach (int depth in new[] { 63, 64, 65, 200 })
            {
                bodies.Add(Bytes(new string('[', depth - 1) + "{\"token\":1}" + new string(']', depth - 1)));
                bodies.Add(Bytes(Repeat("{\"a\":", depth) + "1" + new string('}', depth)));
            }

            // Every prefix of a document with something of everything: only the whole one parses.
            var whole = Bytes("{\"token\":\"x\",\"a\":[1.5,-2e3,true,{\"b\":null}],\"\\u0061\":\"\\ud83d\\ude00\u00E2\u0082\u00AC\"}");
            for (int length = 1; length <= whole.Length; length++)
                bodies.Add(whole.AsSpan(0, length).ToArray());

            AssertSameAsBefore(JsonType, bodies, Policy(customPolicy), minRedacted: 35, minUnchanged: 15, minPlaceholder: 100);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void WrittenFormBodies_AreStoredAsBefore(bool customPolicy)
        {
            var bodies = new List<byte[]>();
            foreach (var body in FormBodies)
                bodies.Add(Bytes(body));

            AssertSameAsBefore(FormType, bodies, Policy(customPolicy), minRedacted: 12, minUnchanged: 5, minPlaceholder: 3);
        }

        [TestCase(1, false)]
        [TestCase(2, true)]
        public void GeneratedJsonBodies_AreStoredAsBefore(int seed, bool customPolicy)
        {
            var random = new Random(seed);
            var bodies = new List<byte[]>();
            var text = new StringBuilder();
            for (int i = 0; i < 6000; i++)
            {
                text.Clear();
                AppendJson(text, random, depth: 0);
                var body = Bytes(text.ToString());
                bodies.Add(i % 4 == 0 ? Mutate(body, random) : body);
            }

            AssertSameAsBefore(JsonType, bodies, Policy(customPolicy), minRedacted: 1500, minUnchanged: 500, minPlaceholder: 500);
        }

        [TestCase(3, false)]
        [TestCase(4, true)]
        public void GeneratedFormBodies_AreStoredAsBefore(int seed, bool customPolicy)
        {
            var random = new Random(seed);
            var bodies = new List<byte[]>();
            var text = new StringBuilder();
            for (int i = 0; i < 3000; i++)
            {
                text.Clear();
                for (int pairs = random.Next(1, 7); pairs > 0; pairs--)
                {
                    text.Append(Pick(random, FormNames));
                    if (random.Next(6) != 0)
                        text.Append('=').Append(Pick(random, FormValues));
                    if (pairs > 1)
                        text.Append('&');
                }

                var body = Bytes(text.ToString());
                bodies.Add(i % 4 == 0 ? Mutate(body, random) : body);
            }

            AssertSameAsBefore(FormType, bodies, Policy(customPolicy), minRedacted: 1000, minUnchanged: 300, minPlaceholder: 50);
        }

        [Test]
        public void ObjectWithManyMembers_IsStoredAsBefore()
        {
            // Names in no order, two of three repeated later, some spelled with escapes, long common prefixes.
            var random = new Random(5);
            var json = new StringBuilder("{\"token\":0");
            for (int i = 0; i < 5000; i++)
            {
                int id = random.Next(3000);
                json.Append(",\"").Append(random.Next(2) == 0 ? "member-" : "m\\u0065mber-").Append(id).Append("\":")
                    .Append(i % 3 == 0 ? "{\"token\":1,\"i\":" + i + "}" : i.ToString());
            }

            AssertSameAsBefore(
                JsonType, new List<byte[]> { Bytes(json.Append('}').ToString()) }, Policy(custom: false), 1, 0, 0);
        }

        [Test]
        public void InvalidUtf8_ThatOutgrowsTheParserLimit_IsThePlaceholder()
        {
            if (IntPtr.Size == 4)
                Assert.Ignore("[env] The regex of the reference implementation (TreeBodyRedaction) needs more memory for a 16 MiB text than a 32-bit process has.");

            // The parser's limit is 16 MiB of the decoded text, where a bad byte takes the three of U+FFFD.
            const int limit = 16 * 1024 * 1024;
            const int bad = 5_000_000;
            const string start = "{\"token\":1,\"s\":\"";
            var bodies = new List<byte[]>();
            foreach (int decodedLength in new[] { limit, limit + 1 })
            {
                var body = new byte[decodedLength - 2 * bad];
                body.AsSpan().Fill((byte)'x');
                Bytes(start).CopyTo(body, 0);
                body.AsSpan(start.Length, bad).Fill(0xFF);
                Bytes("\"}").CopyTo(body, body.Length - 2);
                bodies.Add(body);
            }

            AssertSameAsBefore(JsonType, bodies, Policy(custom: false), 1, 0, 1);
        }

        [Test]
        public void WithoutTheJsonModule_AJsonBodyIsThePlaceholder()
        {
            var inner = new BodiesTransport(JsonType, new List<byte[]> { Bytes("{\"a\":1}") });
            using var transport = new RecordReplayTransport(
                inner, new RecordReplayTransportOptions { Mode = RecordReplayMode.Record, RecordingPath = _path });
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://corpus.example.test/0"));

            ProjectJsonBridge.Reset();
            try
            {
                AssertAsync.Run(() => transport.DispatchAsync(
                    request, new DisposingHandler(), new RequestContext(request), CancellationToken.None));
            }
            finally
            {
                JsonModuleRegistration.EnsureRegistered();
            }

            transport.SaveRecordings();
            Assert.AreEqual(
                RecordReplayRedactionPolicy.DefaultRedactedValue,
                Encoding.UTF8.GetString(StoredBodies.Read(_path)["https://corpus.example.test/0"]));
        }

        private static RecordReplayRedactionPolicy Policy(bool custom)
        {
            if (!custom)
                return RecordReplayRedactionPolicy.CreateDefault();

            // Names that only match after normalization or case folding, one that normalizes to nothing, and a
            // placeholder that needs escaping in JSON and in a form.
            return new RecordReplayRedactionPolicy(
                queryParameterNames: new[] { "sig", "\u017Fig", "b[0]" },
                jsonBodyFieldNames: new[] { "To_Ken", "na\u00EFve", "to\u212Aen", "\U0001F600", "-", "pa\u017Fsword", "\uFFFD", "a long name with several words in it" })
            {
                RedactedValue = "\"<\u00E9 \U0001F600>\"\n&="
            };
        }

        private void AssertSameAsBefore(
            string contentType,
            List<byte[]> bodies,
            RecordReplayRedactionPolicy policy,
            int minRedacted,
            int minUnchanged,
            int minPlaceholder)
        {
            var inner = new BodiesTransport(contentType, bodies);
            using (var transport = new RecordReplayTransport(
                       inner,
                       new RecordReplayTransportOptions
                       {
                           Mode = RecordReplayMode.Record,
                           RecordingPath = _path,
                           MaxRecordBytes = 64 * 1024 * 1024,
                           RedactionPolicy = policy
                       }))
            {
                AssertAsync.Run(async () =>
                {
                    for (int i = 0; i < bodies.Count; i++)
                    {
                        var request = new UHttpRequest(HttpMethod.GET, new Uri("https://corpus.example.test/" + i));
                        await transport.DispatchAsync(
                            request, new DisposingHandler(), new RequestContext(request), CancellationToken.None);
                    }
                });
                transport.SaveRecordings();
            }

            var stored = StoredBodies.Read(_path);
            Assert.AreEqual(bodies.Count, stored.Count, "every body is recorded");

            int redacted = 0, unchanged = 0, placeholder = 0;
            var placeholderBytes = Encoding.UTF8.GetBytes(policy.RedactedValue);
            for (int i = 0; i < bodies.Count; i++)
            {
                var expected = contentType == JsonType
                    ? TreeBodyRedaction.Json(bodies[i], policy)
                    : TreeBodyRedaction.Form(bodies[i], policy);
                var actual = stored["https://corpus.example.test/" + i];
                if (!actual.AsSpan().SequenceEqual(expected))
                {
                    Assert.Fail(
                        "Body " + i + " " + Quote(bodies[i]) + "\nis stored as " + Quote(actual) + "\ninstead of " +
                        Quote(expected));
                }

                if (expected == bodies[i])
                    unchanged++;
                else if (expected.AsSpan().SequenceEqual(placeholderBytes))
                    placeholder++;
                else
                    redacted++;
            }

            TestContext.WriteLine(redacted + " redacted, " + unchanged + " unchanged, " + placeholder + " placeholder");
            Assert.GreaterOrEqual(redacted, minRedacted, "test premise: redacted bodies");
            Assert.GreaterOrEqual(unchanged, minUnchanged, "test premise: unchanged bodies");
            Assert.GreaterOrEqual(placeholder, minPlaceholder, "test premise: rejected bodies");
        }

        private static void AppendJson(StringBuilder text, Random random, int depth)
        {
            AppendSpace(text, random);
            switch (random.Next(depth == 0 ? 3 : depth < 5 ? 8 : 5) + (depth == 0 ? 5 : 0))
            {
                case 0:
                    text.Append(random.Next(3) == 0 ? "null" : random.Next(2) == 0 ? "true" : "false");
                    break;
                case 1:
                case 2:
                    text.Append(Pick(random, JsonNumbers));
                    break;
                case 3:
                case 4:
                    text.Append('"');
                    for (int parts = random.Next(4); parts > 0; parts--)
                        text.Append(Pick(random, random.Next(200) == 0 ? JsonBrokenTextParts : JsonTextParts));
                    text.Append('"');
                    break;
                case 5:
                    text.Append('[');
                    for (int items = random.Next(4), i = 0; i < items; i++)
                    {
                        if (i > 0)
                            text.Append(',');
                        AppendJson(text, random, depth + 1);
                    }

                    text.Append(']');
                    break;
                default:
                    text.Append('{');
                    for (int members = random.Next(5), i = 0; i < members; i++)
                    {
                        if (i > 0)
                            text.Append(',');
                        AppendSpace(text, random);
                        text.Append('"').Append(Pick(random, JsonNames)).Append('"');
                        AppendSpace(text, random);
                        text.Append(':');
                        AppendJson(text, random, depth + 1);
                    }

                    text.Append('}');
                    break;
            }

            AppendSpace(text, random);
        }

        private static void AppendSpace(StringBuilder text, Random random)
        {
            if (random.Next(8) == 0)
                text.Append(" \t\r\n"[random.Next(4)]);
        }

        // One byte removed, replaced or added.
        private static byte[] Mutate(byte[] body, Random random)
        {
            var bytes = new List<byte>(body);
            int at = random.Next(bytes.Count);
            int kind = random.Next(3);
            if (kind != 0)
                bytes.Insert(at, random.Next(2) == 0 ? (byte)random.Next(256) : (byte)"\"\\{}[],:=&%+0-.eu"[random.Next(17)]);
            if (kind != 1 && bytes.Count > 1)
                bytes.RemoveAt(Math.Min(at + kind / 2, bytes.Count - 1));
            return bytes.ToArray();
        }

        private static string Pick(Random random, string[] values) => values[random.Next(values.Length)];

        private static string Repeat(string text, int count) => new StringBuilder().Insert(0, text, count).ToString();

        private static byte[] Bytes(string latin1)
        {
            var bytes = new byte[latin1.Length];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = checked((byte)latin1[i]);
            return bytes;
        }

        private static string Quote(byte[] bytes)
        {
            var text = new StringBuilder("<");
            for (int i = 0; i < bytes.Length && i < 400; i++)
            {
                if (bytes[i] >= 0x20 && bytes[i] < 0x7F)
                    text.Append((char)bytes[i]);
                else
                    text.Append("{").Append(bytes[i].ToString("X2")).Append('}');
            }

            return text.Append("> (").Append(bytes.Length).Append(" bytes)").ToString();
        }

        // Answers the n-th request with the n-th body.
        private sealed class BodiesTransport : IHttpTransport
        {
            private readonly string _contentType;
            private readonly List<byte[]> _bodies;
            private int _next;

            internal BodiesTransport(string contentType, List<byte[]> bodies)
            {
                _contentType = contentType;
                _bodies = bodies;
            }

            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                handler.OnRequestStart(request, context);
                var headers = new HttpHeaders();
                headers.Set("Content-Type", _contentType);
                return handler.OnResponseStartAsync(
                    (int)HttpStatusCode.OK,
                    headers,
                    new RecordReplayTestBodySource(_bodies[_next++], streamed: false, chunkSize: 1),
                    context).AsTask();
            }

            public void Dispose()
            {
            }
        }

        private sealed class DisposingHandler : IHttpHandler
        {
            public void OnRequestStart(UHttpRequest request, RequestContext context)
            {
            }

            public ValueTask OnResponseStartAsync(
                int statusCode,
                HttpHeaders headers,
                IResponseBodySource body,
                RequestContext context)
            {
                return body.DisposeAsync();
            }

            public void OnResponseError(UHttpException error, RequestContext context)
            {
            }
        }
    }
}
