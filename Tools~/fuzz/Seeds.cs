using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tools.Fuzz
{
    /// <summary>
    /// The seed corpus, built from the inputs the parser tests already use (Tests/Runtime/Transport,
    /// Tests/Runtime/WebSocket, Tests/Runtime/JSON) and the RFC examples (RFC 7541 Appendix C,
    /// RFC 7692 Section 7.2.3). <c>TurboHTTP.Fuzz seeds &lt;dir&gt;</c> writes it to
    /// Tools~/fuzz/corpus; the committed files are that output plus any regression inputs.
    /// </summary>
    internal static class Seeds
    {
        public static IReadOnlyDictionary<string, List<(string Name, byte[] Data)>> Build()
        {
            return new SortedDictionary<string, List<(string, byte[])>>(StringComparer.Ordinal)
            {
                ["h1-response"] = WithReadSizes(H1Response(), afterPrefixBytes: 1),
                ["h1-chunked-body"] = H1ChunkedBody(),
                ["hpack"] = Hpack(),
                ["h2-frames"] = WithReadSizes(H2Frames()),
                ["h2-connection"] = WithReadSizes(H2Connection()),
                ["ws-frames"] = WithReadSizes(WsFrames()),
                ["ws-inflate"] = WsInflate(),
                ["json"] = Json(),
                ["set-cookie"] = SetCookie(),
                ["cache-headers"] = CacheHeaders(),
                ["auth-challenge"] = AuthChallenge(),
                ["connect-reply"] = ConnectReply(),
                ["ws-handshake"] = WsHandshake(),
                ["inflate-layer"] = InflateLayer(),
                ["wav"] = Wav(),
                ["aiff"] = Aiff(),
            };
        }

        // [method][raw response]: the first byte indexes Targets.H1Methods (0 GET, 1 POST, 5 HEAD).
        private static List<(string, byte[])> H1Response() => Prefixed(
            ("content-length", 0, "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Type: text/plain\r\n\r\nhello"),
            ("head-content-length", 5, "HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\n"),
            ("head-chunked", 5, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"),
            ("post-201", 1, "HTTP/1.1 201 Created\r\nLocation: /r/1\r\nContent-Length: 2\r\n\r\nok"),
            ("options-no-body", 6, "HTTP/1.1 204 No Content\r\nAllow: GET, HEAD\r\n\r\n"),
            ("delete-read-to-end", 3, "HTTP/1.0 200 OK\r\n\r\ngone"),
            ("chunked-trailers", 0, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nTrailer: X-Trailer\r\n\r\n5\r\nhello\r\n6;ext=1\r\n world\r\n0\r\nX-Trailer: t\r\n\r\n"),
            ("100-continue", 0, "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"),
            ("103-then-404", 0, "HTTP/1.1 103 Early Hints\r\nLink: </a.css>; rel=preload\r\n\r\nHTTP/1.1 404 Not Found\r\nSet-Cookie: a=1\r\nSet-Cookie: b=2\r\nContent-Length: 4\r\n\r\nnope"),
            ("obs-fold", 0, "HTTP/1.1 200 OK\r\nX-Folded: a\r\n b\r\nContent-Length: 0\r\n\r\n"),
            ("bare-lf", 0, "HTTP/1.1 200 OK\nContent-Length: 3\n\nabc"),
            ("204-with-length", 0, "HTTP/1.1 204 No Content\r\nContent-Length: 10\r\n\r\n"),
            ("304", 0, "HTTP/1.1 304 Not Modified\r\nETag: \"x\"\r\nContent-Length: 7\r\n\r\n"),
            ("read-to-end", 0, "HTTP/1.0 200 OK\r\nConnection: close\r\n\r\nread to end body"),
            ("te-gzip-chunked", 0, "HTTP/1.1 200 OK\r\nTransfer-Encoding: gzip, chunked\r\n\r\n0\r\n\r\n"),
            ("duplicate-content-length", 0, "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Length: 5\r\n\r\nhello"),
            ("te-and-content-length", 0, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 3\r\n\r\n3\r\nabc\r\n0\r\n\r\n"),
            ("upper-hex-chunk", 0, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nA\r\n0123456789\r\n0\r\n\r\n"),
            ("101", 0, "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n"),
            ("empty-reason", 0, "HTTP/1.1 500 \r\nContent-Length: 1\r\n\r\nx"),
            ("keep-alive-http10", 0, "HTTP/1.0 200 OK\r\nConnection: keep-alive\r\nContent-Length: 2\r\n\r\nhi"));

        private static List<(string, byte[])> H1ChunkedBody()
        {
            // First byte: the caller's read size is (byte % 64) + 1.
            var seeds = new List<(string, byte[])>();
            void Add(string name, byte readSize, string body) =>
                seeds.Add((name, Concat(new[] { readSize }, Encoding.ASCII.GetBytes(body))));

            Add("simple", 4, "5\r\nhello\r\n0\r\n\r\n");
            Add("extension-trailers", 0, "1;name=value\r\na\r\n0\r\nTrailer-A: 1\r\nTrailer-B: two\r\n\r\n");
            Add("two-chunks", 63, "a\r\n0123456789\r\nA\r\n0123456789\r\n0\r\n\r\n");
            Add("empty", 7, "0\r\n\r\n");
            Add("bare-lf", 16, "5\n12345\n0\n\n");
            Add("leading-zeros", 2, "000005\r\nhello\r\n0\r\n\r\n");
            Add("quoted-extension", 9, "3;a=\"x;y\"\r\nabc\r\n0;last\r\n\r\n");
            // Rejected shapes (RFC 9112 Section 7.1, #661): the size line must be 1*HEXDIG [chunk-ext] CRLF.
            Add("reject-bare-lf-size", 5, "5\nhello\r\n0\r\n\r\n");
            Add("reject-bare-cr", 8, "5\r;x\r\nhello\r\n0\r\n\r\n");
            Add("reject-leading-space", 3, " 5\r\nhello\r\n0\r\n\r\n");
            Add("reject-digits-after-bws", 1, "5 6\r\nhello\r\n0\r\n\r\n");
            Add("reject-trailing-garbage", 11, "5 \0junk\r\nhello\r\n0\r\n\r\n");
            return seeds;
        }

        private static List<(string, byte[])> Hpack()
        {
            var encoder = new HpackEncoder();
            var block1 = Encode(encoder, (":status", "200"), ("content-type", "text/html"), ("cache-control", "private"));
            var block2 = Encode(encoder, (":status", "200"), ("content-type", "text/html"), ("cache-control", "private"));
            var block3 = Encode(encoder, (":status", "302"), ("location", "https://www.example.com"), ("set-cookie", "a=b; Path=/"));

            return new List<(string, byte[])>
            {
                ("encoder-sequence", Blocks(block1, block2, block3)),
                // RFC 7541 C.3: requests without Huffman coding, one dynamic table.
                ("rfc7541-c3", Blocks(
                    Hex("828684410f7777772e6578616d706c652e636f6d"),
                    Hex("828684be58086e6f2d6361636865"),
                    Hex("828785bf400a637573746f6d2d6b65790c637573746f6d2d76616c7565"))),
                // RFC 7541 C.4: the same requests with Huffman coding.
                ("rfc7541-c4", Blocks(
                    Hex("828684418cf1e3c2e5f23a6ba0ab90f4ff"),
                    Hex("828684be5886a8eb10649cbf"),
                    Hex("828785bf408825a849e95ba97d7f8925a849e95bb8e8b4bf"))),
                // Dynamic table size updates (RFC 7541 Section 6.3), then a lookup.
                ("table-size-update", Blocks(Hex("3fe11f82"), Hex("20400161016282"))),
                ("indexed-only", Blocks(Hex("82868488"))),
            };
        }

        private static List<(string, byte[])> H2Frames()
        {
            var settings = Frame(0x4, 0, 0, Concat(
                Setting(1, 4096), Setting(2, 0), Setting(3, 100), Setting(4, 65535), Setting(5, 16384), Setting(6, 8192)));
            var headersBlock = Encode(new HpackEncoder(), (":status", "200"));
            return new List<(string, byte[])>
            {
                ("settings", settings),
                ("control-mix", Concat(
                    settings,
                    Frame(0x4, 0x1, 0, Array.Empty<byte>()),
                    Frame(0x6, 0, 0, Hex("0102030405060708")),
                    Frame(0x8, 0, 0, Hex("000003e8")),
                    Frame(0x8, 0, 1, Hex("00000010")),
                    Frame(0x3, 0, 1, Hex("00000008")),
                    Frame(0x2, 0, 3, Hex("0000000110")),
                    Frame(0x7, 0, 0, Concat(Hex("0000000000000000"), Encoding.ASCII.GetBytes("bye"))))),
                ("headers-padded-priority", Frame(0x1, 0x4 | 0x8 | 0x20, 1,
                    Concat(new byte[] { 2 }, Hex("0000000010"), headersBlock, new byte[2]))),
                ("data-padded", Frame(0x0, 0x1 | 0x8, 1, Concat(new byte[] { 3 }, Encoding.ASCII.GetBytes("hi"), new byte[3]))),
                ("headers-continuation", Concat(
                    Frame(0x1, 0, 1, Slice(headersBlock, 0, 1)),
                    Frame(0x9, 0x4, 1, Slice(headersBlock, 1, headersBlock.Length - 1)))),
                ("unknown-type", Frame(0x0a, 0xff, 5, Hex("deadbeef"))),
            };
        }

        private static List<(string, byte[])> H2Connection()
        {
            // The client already sent its preface, SETTINGS and a GET on stream 1 (H2FuzzStream); each
            // seed is what the server sends next. One encoder per seed: the HPACK table is per connection.
            var seeds = new List<(string, byte[])>();
            const byte EndStream = 0x1, EndHeaders = 0x4, Padded = 0x8, Priority = 0x20;

            {
                var e = new HpackEncoder();
                seeds.Add(("headers-end-stream", Frame(0x1, EndHeaders | EndStream, 1, Encode(e, (":status", "204")))));
            }
            {
                var e = new HpackEncoder();
                seeds.Add(("headers-data", Concat(
                    Frame(0x1, EndHeaders, 1, Encode(e, (":status", "200"), ("content-length", "5"))),
                    Frame(0x0, EndStream, 1, Encoding.ASCII.GetBytes("hello")))));
            }
            {
                var e = new HpackEncoder();
                seeds.Add(("padded-priority-headers-padded-data", Concat(
                    Frame(0x1, EndHeaders | Padded | Priority, 1,
                        Concat(new byte[] { 3 }, Hex("0000000010"), Encode(e, (":status", "200")), new byte[3])),
                    Frame(0x0, EndStream | Padded, 1, Concat(new byte[] { 2 }, Encoding.ASCII.GetBytes("hi"), new byte[2])))));
            }
            {
                var e = new HpackEncoder();
                var block = Encode(e, (":status", "200"), ("content-type", "application/json"), ("x-long", new string('v', 40)));
                seeds.Add(("headers-continuation", Concat(
                    Frame(0x1, Padded, 1, Concat(new byte[] { 1 }, Slice(block, 0, 3), new byte[1])),
                    Frame(0x9, 0, 1, Slice(block, 3, 10)),
                    Frame(0x9, EndHeaders, 1, Slice(block, 13, block.Length - 13)),
                    Frame(0x0, EndStream, 1, Encoding.ASCII.GetBytes("{}")))));
            }
            {
                var e = new HpackEncoder();
                seeds.Add(("trailers", Concat(
                    Frame(0x1, EndHeaders, 1, Encode(e, (":status", "200"))),
                    Frame(0x0, 0, 1, Encoding.ASCII.GetBytes("body")),
                    Frame(0x1, EndHeaders | EndStream, 1, Encode(e, ("grpc-status", "0"))))));
            }
            {
                var e = new HpackEncoder();
                seeds.Add(("informational-then-final", Concat(
                    Frame(0x1, EndHeaders, 1, Encode(e, (":status", "103"), ("link", "</a.css>; rel=preload"))),
                    Frame(0x1, EndHeaders | EndStream, 1, Encode(e, (":status", "200"))))));
            }
            {
                var e = new HpackEncoder();
                seeds.Add(("control-frames-then-response", Concat(
                    Frame(0x4, 0, 0, Concat(Setting(1, 0), Setting(4, 1), Setting(5, 32768))),
                    Frame(0x6, 0, 0, Hex("0102030405060708")),
                    Frame(0x8, 0, 0, Hex("00010000")),
                    Frame(0x8, 0, 1, Hex("00000100")),
                    Frame(0x2, 0, 1, Hex("0000000020")),
                    Frame(0x1, EndHeaders | EndStream, 1, Encode(e, (":status", "200"))))));
            }
            seeds.Add(("rst-stream", Frame(0x3, 0, 1, Hex("00000008"))));
            {
                var e = new HpackEncoder();
                seeds.Add(("goaway-then-response", Concat(
                    Frame(0x7, 0, 0, Hex("0000000100000000")),
                    Frame(0x1, EndHeaders | EndStream, 1, Encode(e, (":status", "200"))))));
            }
            {
                var e = new HpackEncoder();
                seeds.Add(("push-promise", Frame(0x5, EndHeaders, 1,
                    Concat(Hex("00000002"), Encode(e, (":method", "GET"), (":path", "/p"))))));
            }
            seeds.Add(("ping-ack-window-update", Concat(
                Frame(0x6, 0x1, 0, Hex("0000000000000000")),
                Frame(0x8, 0, 0, Hex("7fffffff")))));
            return seeds;
        }

        private static List<(string, byte[])> WsFrames() => new List<(string, byte[])>
        {
            ("text", Concat(Hex("8105"), Encoding.ASCII.GetBytes("hello"))),
            ("fragmented", Concat(Hex("0103"), Encoding.ASCII.GetBytes("hel"), Hex("8002"), Encoding.ASCII.GetBytes("lo"))),
            ("ping-between-fragments", Concat(Hex("0102"), Encoding.ASCII.GetBytes("he"), Hex("8900"), Hex("8003"), Encoding.ASCII.GetBytes("llo"))),
            ("binary-16bit-length", Concat(Hex("827e0080"), new byte[128])),
            ("binary-64bit-length", Concat(Hex("827f0000000000000004"), Encoding.ASCII.GetBytes("abcd"))),
            ("close-1000", Hex("880203e8")),
            ("close-reason", Concat(Hex("880603e9"), Encoding.ASCII.GetBytes("bye!"))),
            ("pong", Hex("8a00")),
            ("ping-payload", Concat(Hex("8905"), Encoding.ASCII.GetBytes("hello"))),
            // RFC 7692 Section 7.2.3.1: "Hello" compressed, RSV1 set.
            ("compressed", Hex("c107f248cdc9c90700")),
            // RFC 7692 Section 7.2.3.1: the same message fragmented; RSV1 only on the first frame.
            ("compressed-fragmented", Hex("4103f248cd8004c9c90700")),
            ("utf8-text", Concat(Hex("8106"), Encoding.UTF8.GetBytes("hé€"))),
        };

        private static List<(string, byte[])> WsInflate()
        {
            var seeds = new List<(string, byte[])>
            {
                // RFC 7692 Section 7.2.3.1 and 7.2.3.3: "Hello" compressed, and as a stored block.
                ("rfc7692-hello", Blocks(Hex("f248cdc9c90700"))),
                ("rfc7692-stored", Blocks(Hex("000500faff48656c6c6f00"))),
                ("empty", Blocks(Hex("00"))),
                // RFC 7692 Section 7.2.1: blocks behind a final block in one message, and a block cut short (#2021).
                ("two-final-blocks", Blocks(Hex("f348cdc9c90700f348cdc9c9070000"))),
                ("truncated-block", Blocks(Hex("f248cd"))),
                // RFC 7692 Section 7.2.3.2: the second "Hello" refers back to the first (context takeover).
                ("rfc7692-takeover", Blocks(Hex("f248cdc9c90700"), Hex("f200110000"))),
            };

            // Messages compressed independently, as after server_no_context_takeover.
            var messages = new List<byte[]>();
            foreach (var text in new[] { "Hello", "Hello, Hello, Hello world", new string('a', 300), "{\"k\":[1,2,3]}" })
            {
                using var output = new MemoryStream();
                using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    deflate.Write(bytes, 0, bytes.Length);
                    deflate.Flush();
                }

                var message = output.ToArray();
                int end = message.Length;
                for (int i = 0; i + 4 <= message.Length; i++)
                {
                    // Cut at the first sync-flush marker (RFC 7692 Section 7.2.1 strips 00 00 ff ff).
                    if (message[i] == 0 && message[i + 1] == 0 && message[i + 2] == 0xff && message[i + 3] == 0xff)
                    {
                        end = i;
                        break;
                    }
                }

                messages.Add(Slice(message, 0, end));
            }

            seeds.Add(("independent-messages", Blocks(messages.ToArray())));

            return seeds;
        }

        private static List<(string, byte[])> Json()
        {
            var deep = new StringBuilder();
            for (int i = 0; i < 63; i++)
                deep.Append('[');
            for (int i = 0; i < 63; i++)
                deep.Append(']');

            var seeds = Ascii(
                ("object", "{\"a\":1,\"b\":[true,false,null],\"c\":\"x\\u00e9\\n\",\"d\":-1.5e3}"),
                ("empty-array", "[]"),
                ("empty-object", "{ }"),
                ("string", "\"str\\\"\\\\\\/\\b\\f\\n\\r\\t\""),
                ("numbers", "[0,-0,1E+2,0.1,9007199254740993,-1.0e-10,2147483648]"),
                ("big-integer", "123456789012345678901234567890"),
                ("nested", "{\"nested\":{\"deep\":[1,{\"x\":\"y\"}]}}"),
                ("surrogate-pair", "\"\\ud83d\\ude00\""),
                ("deep-63", deep.ToString()),
                ("whitespace", " \t\r\n{ \"k\" : [ 1 , 2 ] } \n"));
            seeds.Add(("utf8", Encoding.UTF8.GetBytes("{\"name\":\"Jörg € 😀\"}")));
            return seeds;
        }

        // --- helpers ---

        private static byte[] Encode(HpackEncoder encoder, params (string Name, string Value)[] headers) =>
            encoder.Encode(headers).ToArray();

        /// <summary>Length-prefixed blocks: [u16 BE length][bytes] each (hpack, ws-inflate inputs).</summary>
        private static byte[] Blocks(params byte[][] blocks)
        {
            var output = new MemoryStream();
            foreach (var block in blocks)
            {
                output.WriteByte((byte)(block.Length >> 8));
                output.WriteByte((byte)block.Length);
                output.Write(block, 0, block.Length);
            }

            return output.ToArray();
        }

        /// <summary>An HTTP/2 frame: 24-bit length, type, flags, 31-bit stream id, payload (RFC 9113 Section 4.1).</summary>
        private static byte[] Frame(byte type, int flags, int streamId, byte[] payload)
        {
            var frame = new byte[9 + payload.Length];
            frame[0] = (byte)(payload.Length >> 16);
            frame[1] = (byte)(payload.Length >> 8);
            frame[2] = (byte)payload.Length;
            frame[3] = type;
            frame[4] = (byte)flags;
            frame[5] = (byte)((streamId >> 24) & 0x7f);
            frame[6] = (byte)(streamId >> 16);
            frame[7] = (byte)(streamId >> 8);
            frame[8] = (byte)streamId;
            Buffer.BlockCopy(payload, 0, frame, 9, payload.Length);
            return frame;
        }

        private static byte[] Setting(ushort id, uint value) => new[]
        {
            (byte)(id >> 8), (byte)id, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value,
        };

        // [origin selector][Set-Cookie values separated by LF]: Targets.CookieOrigins, 0 is
        // https://www.example.com/a/b/c. Values from Tests/Runtime/Middleware/CookieJar*Tests.cs and RFC 6265.
        private static List<(string, byte[])> SetCookie() => Prefixed(
            ("simple", 0, "sid=1; Path=/"),
            ("replace", 0, "a=1; Path=/\nb=2; Path=/\na=3; Path=/"),
            ("max-age-delete", 0, "a=1; Path=/\nb=2; Path=/\na=; Path=/; Max-Age=0\na=4; Path=/"),
            ("empty-domain", 0, "sid=1; Path=/; Domain=example.com; Domain="),
            ("last-domain-wins", 0, "sid=1; Path=/; Domain=other.test; Domain=example.com"),
            ("foreign-domain", 0, "sid=1; Path=/; Domain=example.com; Domain=other.test"),
            ("expires-secure-httponly", 0, "id=a3fWa; Expires=Wed, 21 Oct 2015 07:28:00 GMT; Secure; HttpOnly\nid2=b; Expires=Thu, 01 Jan 2099 00:00:00 GMT"),
            ("samesite-path", 0, "lang=en-US; Max-Age=3600; SameSite=Lax; Path=/a\nx=1; SameSite=Strict; Path=/a/b/\ny=2; SameSite=None; Secure"),
            ("prefixes", 0, "__Host-x=1; Secure; Path=/\n__Secure-y=2; Secure; Domain=example.com\n__Host-z=3; Path=/; Domain=www.example.com"),
            ("max-age-forms", 0, "m1=1; Max-Age=+5\nm2=1; Max-Age=-1\nm3=1; Max-Age=99999999999999999999\nm4=1; Max-Age=1.5\nm5=1; max-age=60"),
            ("quoted-and-control", 0, "q=\"quoted value\"; Path=/\nc=a\u0001b; Path=/\nnovalue\n=bare"),
            ("cleartext-origin", 1, "s=1; Secure\nh=2; HttpOnly; Path=/; Domain=.example.com"),
            ("subdomain", 2, "d=1; Domain=example.com; Path=/\ne=2; Domain=www.example.com\nf=3; Domain=com"),
            ("ip-host", 3, "ip=1; Domain=192.0.2.1\nip2=2; Domain=0.2.1; Path=/x"),
            ("localhost", 4, "l=1; Domain=localhost; Path=/\nport=2; Path=/"));

        // Header field lines separated by LF. Cases from Tests/Runtime/Cache (CacheFreshnessClampTests, the
        // CacheInterceptorTests parts, the Vary tests) and the HTTP-date forms of RFC 9110 Section 5.6.7.
        private static List<(string, byte[])> CacheHeaders() => Ascii(
            ("max-age-date", "Cache-Control: max-age=60\nDate: Thu, 01 Jan 2026 00:00:00 GMT"),
            ("quoted-field-names", "Cache-Control: no-cache=\"set-cookie, max-age=600\", max-age=5"),
            ("saturating-deltas", "Cache-Control: max-age=99999999999999999999, stale-while-revalidate=2147483649\nAge: 99999999999999999999"),
            ("quoted-max-age-age", "Cache-Control: max-age=\"60\", stale-while-revalidate=30, private\nAge: 10"),
            ("duplicate-lines", "Cache-Control: max-age=60, max-age=0\nCache-Control: no-store"),
            ("invalid-max-age", "Cache-Control: max-age=abc, max-age=10\nExpires: Thu, 01 Jan 2026 01:00:00 GMT"),
            ("expires-date", "Expires: Thu, 01 Jan 2026 01:00:00 GMT\nDate: Thu, 01 Jan 2026 00:00:00 GMT\nAge: 600"),
            ("expires-zero", "Expires: 0\nDate: Thu, 01 Jan 2026 00:00:00 GMT"),
            ("obsolete-date-forms", "Expires: Sunday, 06-Nov-94 08:49:37 GMT\nDate: Sun Nov  6 08:49:37 1994"),
            ("date-range-ends", "Expires: Fri, 31 Dec 9999 23:59:59 GMT\nDate: Mon, 01 Jan 0001 00:00:00 GMT"),
            ("request-directives", "Cache-Control: min-fresh=10, only-if-cached, s-maxage=5, must-revalidate, public, no-cache"),
            ("negative-age", "Last-Modified: Wed, 21 Oct 2015 07:28:00 GMT\nAge: -1\nAge: 5\nCache-Control: max-age=-1"),
            ("vary", "Vary: Accept-Encoding, accept-language\nVary: X-Api-Key, accept-encoding\nX-Api-Key: secret-api-key-value-1234\nAccept-Encoding: gzip"),
            ("vary-wildcard", "Vary: Accept, *\nCache-Control: max-age=60"),
            ("vary-many", "Vary: a, b, c, d, e, f, g, h, i, j, k, l, m, n, o, p, q, r, s, t, u, v, w, x, y, z, aa, bb, cc, dd, ee, ff, gg"));

        // [scheme to look for][field values], separated by LF. RFC 9110 Section 11.6.1 examples and the
        // challenge shapes the proxy tests use (Tests/Runtime/Transport/Proxy*).
        private static List<(string, byte[])> AuthChallenge() => Ascii(
            ("basic", "Basic\nBasic realm=\"simple\""),
            ("rfc9110-newauth", "Basic\nNewauth realm=\"apps\", type=1, title=\"Login to \\\"apps\\\"\", Basic realm=\"simple\""),
            ("digest-then-basic", "Basic\nDigest realm=\"a\", qop=\"auth\", Basic realm=\"b\""),
            ("quoted-comma", "Basic\nDigest realm=\"x, Basic\", qop=auth"),
            ("bearer-params", "Bearer\nBearer realm=\"example\", error=\"invalid_token\", error_description=\"expired\""),
            ("token68", "Negotiate\nNegotiate YIIBhgYGKwYBBQUCoIIBejCCAXagGDAWBgkqhkiG9xIBAgIGCSqGSIb3EgECAg=="),
            ("case", "basic\nBASIC realm=x"),
            ("prefix-and-param-name", "Basic\nBasicX realm=\"a\"\nrealm=Basic, basic=\"x\""),
            ("empty-elements", "Basic\n, , Basic\n\n"),
            ("several-values", "Digest\nBasic realm=a\nDigest nonce=\"n\", realm=\"r\""));

        // Raw CONNECT replies, from Tests/Runtime/Transport/ConnectReplyTests.cs and the proxy tests.
        private static List<(string, byte[])> ConnectReply() => Ascii(
            ("established", "HTTP/1.1 200 Connection Established\r\n\r\nTUNNEL"),
            ("early-hints", "HTTP/1.1 103 Early Hints\r\nLink: </a.css>; rel=preload\r\n\r\nHTTP/1.1 200 Connection Established\r\n\r\nTUNNEL"),
            ("101", "HTTP/1.1 101 Switching Protocols\r\nUpgrade: x\r\n\r\nrest"),
            ("100-then-200", "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\n\r\n"),
            ("obs-fold-407", "HTTP/1.1 407 Auth\r\nX-A: first\r\n  folded\r\n\tmore \r\n \r\nX-B: b\r\n\r\ntunnel"),
            ("407-content-length", "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"proxy\"\r\nContent-Length: 4\r\n\r\nnope"),
            ("407-http10-keep-alive", "HTTP/1.0 407 Proxy Authentication Required\r\nConnection: keep-alive\r\nContent-Length: 0\r\n\r\n"),
            ("content-length-list", "HTTP/1.1 407 X\r\nContent-Length: 5, 5\r\nContent-Length: 5\r\n\r\nhello"),
            ("conflicting-lengths", "HTTP/1.1 407 X\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\nhello!"),
            ("chunked", "HTTP/1.1 407 X\r\nTransfer-Encoding: gzip, chunked\r\n\r\n0\r\n\r\n"),
            ("close", "HTTP/1.1 502 Bad Gateway\r\nConnection: keep-alive\r\nConnection: close\r\n\r\n"),
            ("bare-lf", "HTTP/1.1 200 OK\nVia: 1.1 proxy\n\n"));

        // Server handshake responses for the RFC 6455 Section 4.2.2 example key (accept
        // s3pPLMBiTxaQ9kYGzzVZhOxYgmo=), offered sub-protocols chat and superchat. Shapes from
        // Tests/Runtime/WebSocket/WebSocketHandshakeHeadTests.cs and WebSocketFrameAndHandshakeEdgeTests.cs.
        private static List<(string, byte[])> WsHandshake()
        {
            const string Ok = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzVZhOxYgmo=\r\n";
            return Ascii(
                ("accept", Ok + "\r\n"),
                ("sub-protocol", Ok + "Sec-WebSocket-Protocol: chat\r\n\r\n"),
                ("unoffered-sub-protocol", Ok + "Sec-WebSocket-Protocol: other\r\n\r\n"),
                ("extensions-then-frame", Ok + "Sec-WebSocket-Extensions: permessage-deflate; server_no_context_takeover\r\n\r\n\u0081\u0002hi"),
                ("interim", "HTTP/1.1 100 Continue\r\n\r\n" + Ok + "\r\n"),
                ("token-lists", "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket, foo\r\nConnection: keep-alive, Upgrade\r\nSec-WebSocket-Accept:  s3pPLMBiTxaQ9kYGzzVZhOxYgmo= \r\n\r\n"),
                ("obs-fold", Ok + "X-Info: a\r\n folded: b\r\n\r\n"),
                ("wrong-accept", "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: wrong\r\n\r\n"),
                ("401-body", "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"ws\"\r\nContent-Length: 5\r\n\r\nnope!"),
                ("403-chunked", "HTTP/1.1 403 Forbidden\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n"),
                ("truncated", "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n"));
        }

        // [mode][body]: mode bit 0 gzip, bit 1 wire layer, bit 2 async reads, bits 3-6 log2 of the read size.
        // Bodies built like Tests/Runtime/Middleware/DecompressionZlibAndMultiMemberTests.cs and
        // InflateLayerStreamBoundaryTests.cs do: gzip, zlib, raw DEFLATE, multi-member, header flags, damage.
        private static List<(string, byte[])> InflateLayer()
        {
            var text = Encoding.ASCII.GetBytes("hello hello hello, compressed body " + new string('x', 200));
            var gzip = Compress(text, s => new GZipStream(s, CompressionLevel.Optimal, leaveOpen: true));
            var zlib = Compress(text, s => new ZLibStream(s, CompressionLevel.Optimal, leaveOpen: true));
            var raw = Compress(text, s => new DeflateStream(s, CompressionLevel.Optimal, leaveOpen: true));
            var empty = Compress(Array.Empty<byte>(), s => new GZipStream(s, CompressionLevel.Optimal, leaveOpen: true));

            // RFC 1952 Section 2.3: FEXTRA (xlen 2), FNAME and FCOMMENT before the same DEFLATE data and trailer.
            var flagged = Concat(
                Hex("1f8b081c00000000" + "00ff"), Hex("0200" + "abcd"), Encoding.ASCII.GetBytes("name.txt\0comment\0"),
                Slice(gzip, 10, gzip.Length - 10));
            var corruptTrailer = (byte[])gzip.Clone();
            corruptTrailer[corruptTrailer.Length - 5] ^= 0x01;

            byte Mode(bool isGzip, bool wire, bool isAsync, int log2) =>
                (byte)((isGzip ? 1 : 0) | (wire ? 2 : 0) | (isAsync ? 4 : 0) | (log2 << 3));

            return new List<(string, byte[])>
            {
                ("gzip", Concat(new[] { Mode(true, true, true, 12) }, gzip)),
                ("gzip-sync-1-byte-reads", Concat(new[] { Mode(true, false, false, 0) }, gzip)),
                ("gzip-multi-member", Concat(new[] { Mode(true, true, false, 6) }, gzip, gzip)),
                ("gzip-header-flags", Concat(new[] { Mode(true, false, true, 4) }, flagged)),
                ("gzip-empty-member", Concat(new[] { Mode(true, true, true, 9) }, empty)),
                ("gzip-trailing-bytes", Concat(new[] { Mode(true, true, true, 8) }, gzip, Hex("0000"))),
                ("gzip-corrupt-trailer", Concat(new[] { Mode(true, true, false, 10) }, corruptTrailer)),
                ("gzip-truncated", Concat(new[] { Mode(true, true, true, 5) }, Slice(gzip, 0, gzip.Length / 2))),
                ("zlib", Concat(new[] { Mode(false, true, true, 12) }, zlib)),
                ("zlib-small-reads", Concat(new[] { Mode(false, false, false, 1) }, zlib)),
                ("raw-deflate", Concat(new[] { Mode(false, true, true, 7) }, raw)),
                ("raw-deflate-trailing", Concat(new[] { Mode(false, true, false, 3) }, raw, Hex("deadbeef"))),
                ("empty", new[] { Mode(true, true, true, 0) }),
            };
        }

        // The raw file. Built like the PcmDecoderBoundsTests fixtures: the valid files cover every sample
        // format and padding rule, the malformed ones every bounds check of the WAV parser.
        private static List<(string, byte[])> Wav()
        {
            var pcm16 = new short[] { 0, 16384, -16384, 32767 };
            var valid = RiffWav(WavFmt(1, 1, 8000, 16), RiffChunk("data", Pcm16(pcm16, bigEndian: false)));
            var floats = new byte[16];
            var floatValues = new[] { 0f, 0.5f, -0.5f, 1f };
            for (int i = 0; i < floatValues.Length; i++)
                BitConverter.GetBytes(floatValues[i]).CopyTo(floats, i * 4);
            var odd = new byte[9];
            Array.Copy(Pcm16(pcm16, bigEndian: false), odd, 8);
            odd[8] = 0x7F;
            var junk = new List<byte[]> { WavFmt(1, 1, 8000, 16) };
            for (int i = 0; i < 70; i++)
                junk.Add(RiffChunk("JUNK", new byte[2]));
            junk.Add(RiffChunk("data", Pcm16(pcm16, bigEndian: false)));
            byte[] FmtWith(int format, int channels, int rate, int bits) =>
                RiffWav(WavFmt(format, channels, rate, bits), RiffChunk("data", Pcm16(pcm16, bigEndian: false)));

            return new List<(string, byte[])>
            {
                ("pcm16-mono", valid),
                ("pcm16-stereo", FmtWith(1, 2, 44100, 16)),
                ("pcm8", RiffWav(WavFmt(1, 1, 8000, 8), RiffChunk("data", new byte[] { 0, 64, 128, 192, 255 }))),
                ("pcm24", RiffWav(WavFmt(1, 1, 8000, 24), RiffChunk("data", new byte[] { 0, 0, 0x80, 0xFF, 0xFF, 0x7F, 0x00, 0x00, 0x40 }))),
                ("pcm32", RiffWav(WavFmt(1, 2, 8000, 32), RiffChunk("data", new byte[] { 0, 0, 0, 0x80, 0xFF, 0xFF, 0xFF, 0x7F }))),
                ("float32", RiffWav(WavFmt(3, 2, 48000, 32), RiffChunk("data", floats))),
                ("float32-nan", RiffWav(WavFmt(3, 1, 8000, 32), RiffChunk("data", Hex("0000c07f0000807f")))),
                ("odd-chunk-pad", RiffWav(WavFmt(1, 1, 8000, 16), RiffChunk("LIST", new byte[] { 1, 2, 3 }), RiffChunk("data", Pcm16(pcm16, bigEndian: false)))),
                ("odd-data-size", RiffWav(WavFmt(1, 1, 8000, 16), RiffChunk("data", odd), RiffChunk("LIST", new byte[4]))),
                ("junk-chunks-past-64", RiffWav(junk.ToArray())),
                ("fmt-extensible-size", RiffWav(RiffChunk("fmt ", Concat(WavFmt(1, 1, 8000, 16).Skip(8).ToArray(), new byte[24])), RiffChunk("data", Pcm16(pcm16, bigEndian: false)))),
                ("truncated-header", Slice(valid, 0, 30)),
                ("riff-magic-wrong", Concat(Encoding.ASCII.GetBytes("RIFX"), Slice(valid, 4, valid.Length - 4))),
                ("data-past-eof", RiffWav(WavFmt(1, 1, 8000, 16), RiffChunk("data", Pcm16(pcm16, bigEndian: false), declaredSize: 100))),
                ("data-size-near-int-max", RiffWav(WavFmt(1, 1, 8000, 16), RiffChunk("data", Pcm16(pcm16, bigEndian: false), declaredSize: int.MaxValue - 4))),
                ("unknown-chunk-size-int-max", RiffWav(RiffChunk("LIST", new byte[4], declaredSize: int.MaxValue), WavFmt(1, 1, 8000, 16), RiffChunk("data", Pcm16(pcm16, bigEndian: false)))),
                ("chunk-size-high-bit", RiffWav(WavFmt(1, 1, 8000, 16), RiffChunk("data", Pcm16(pcm16, bigEndian: false), declaredSize: unchecked((int)0xFFFFFFF0)))),
                ("fmt-too-small", RiffWav(RiffChunk("fmt ", new byte[14]), RiffChunk("data", Pcm16(pcm16, bigEndian: false)), RiffChunk("pad ", new byte[8]))),
                ("data-missing", RiffWav(WavFmt(1, 1, 8000, 16), RiffChunk("LIST", new byte[16]))),
                ("zero-channels", FmtWith(1, 0, 8000, 16)),
                ("negative-channels", FmtWith(1, -1, 8000, 16)),
                ("zero-sample-rate", FmtWith(1, 1, 0, 16)),
                ("unsupported-bits", FmtWith(1, 1, 8000, 12)),
                ("unsupported-format", FmtWith(2, 1, 8000, 16)),
                ("float16", RiffWav(WavFmt(3, 1, 8000, 16), RiffChunk("data", new byte[0]), RiffChunk("pad ", new byte[8]))),
                ("max-channels", FmtWith(1, 32767, 8000, 32)),
            };
        }

        // The raw file: plain AIFF in every sample size, AIFF-C NONE and sowt, and the bounds checks of the parser.
        private static List<(string, byte[])> Aiff()
        {
            var pcm16 = new short[] { 0, 16384, -16384, 32767 };
            var be16 = Pcm16(pcm16, bigEndian: true);
            var valid = RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), AiffSsnd(be16));
            byte[] Plain(int channels, int frames, int bits, byte[] sound) =>
                RiffAiff("AIFF", RiffChunk("COMM", AiffComm(channels, frames, bits, 8000), bigEndian: true), AiffSsnd(sound));
            byte[] Aifc(string type, string name, byte[] sound, int bits = 16, int channels = 1, int rate = 8000) =>
                RiffAiff("AIFC", RiffChunk("COMM", AiffComm(channels, 4, bits, rate, type, name), bigEndian: true), AiffSsnd(sound));
            var sowt = new byte[8];
            for (int i = 0; i < pcm16.Length; i++)
                BitConverter.GetBytes(pcm16[i]).CopyTo(sowt, i * 2);
            var odd = new byte[9];
            Array.Copy(be16, odd, 8);
            odd[8] = 0x7F;
            var junk = new List<byte[]> { RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true) };
            for (int i = 0; i < 70; i++)
                junk.Add(RiffChunk("ANNO", new byte[2], bigEndian: true));
            junk.Add(AiffSsnd(be16));

            return new List<(string, byte[])>
            {
                ("pcm16-mono", valid),
                ("pcm16-stereo-44100", Plain(2, 2, 16, be16)),
                ("pcm8", Plain(1, 4, 8, new byte[] { 0x00, 0x40, 0x80, 0x7F })),
                ("pcm24", Plain(1, 3, 24, new byte[] { 0x80, 0x00, 0x00, 0x7F, 0xFF, 0xFF, 0x00, 0x00, 0x00 })),
                ("pcm32", Plain(2, 1, 32, new byte[] { 0x80, 0, 0, 0, 0x7F, 0xFF, 0xFF, 0xFF })),
                ("aifc-none", RiffAiff("AIFC", RiffChunk("FVER", Hex("a2805140"), bigEndian: true),
                    RiffChunk("COMM", AiffComm(1, 4, 16, 8000, "NONE", "not compressed"), bigEndian: true), AiffSsnd(be16))),
                ("aifc-sowt-16", Aifc("sowt", "", sowt, 16, 2, 44100)),
                ("aifc-sowt-24", Aifc("sowt", "", new byte[] { 0x00, 0x00, 0x80, 0xFF, 0xFF, 0x7F }, 24)),
                ("aifc-sowt-32", Aifc("sowt", "", new byte[] { 0x00, 0x00, 0x00, 0x80, 0xFF, 0xFF, 0xFF, 0x7F }, 32)),
                ("odd-chunk-pad", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), RiffChunk("ANNO", new byte[] { 0x41, 0x42, 0x43 }, bigEndian: true), AiffSsnd(be16))),
                ("odd-sound-size", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 0, 16, 8000), bigEndian: true), AiffSsnd(odd), RiffChunk("ANNO", new byte[4], bigEndian: true))),
                ("frames-below-available", Plain(1, 2, 16, be16)),
                ("frames-huge", Plain(2, int.MaxValue, 16, be16)),
                ("ssnd-data-offset", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), RiffChunk("SSND", AiffSsndBody(Concat(new byte[2], be16), 2), bigEndian: true))),
                ("chunks-past-64", RiffAiff("AIFF", junk.ToArray())),
                ("truncated-header", Slice(valid, 0, 40)),
                ("form-magic-wrong", Concat(Encoding.ASCII.GetBytes("RIFF"), Slice(valid, 4, valid.Length - 4))),
                ("form-type-unsupported", Concat(Slice(valid, 0, 8), Encoding.ASCII.GetBytes("WAVE"), Slice(valid, 12, valid.Length - 12))),
                ("comm-past-eof", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true, declaredSize: 4096), AiffSsnd(be16))),
                ("ssnd-size-near-int-max", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), RiffChunk("SSND", AiffSsndBody(be16), bigEndian: true, declaredSize: int.MaxValue - 4))),
                ("unknown-chunk-size-int-max", RiffAiff("AIFF", RiffChunk("ANNO", new byte[4], bigEndian: true, declaredSize: int.MaxValue), RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), AiffSsnd(be16))),
                ("chunk-size-high-bit", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), RiffChunk("SSND", AiffSsndBody(be16), bigEndian: true, declaredSize: unchecked((int)0xFFFFFFF0)))),
                ("comm-too-small", RiffAiff("AIFF", RiffChunk("COMM", new byte[16], bigEndian: true), AiffSsnd(be16), RiffChunk("ANNO", new byte[8], bigEndian: true))),
                ("zero-channels", Plain(0, 4, 16, be16)),
                ("frames-high-bit", Plain(1, unchecked((int)0x80000000), 16, be16)),
                ("unsupported-sample-size", Plain(1, 4, 12, be16)),
                ("rate-infinite", RiffAiff("AIFF", RiffChunk("COMM", AiffCommRaw(1, 4, 16, 0x7FFF, 0x8000000000000000UL), bigEndian: true), AiffSsnd(be16))),
                ("rate-above-int-max", RiffAiff("AIFF", RiffChunk("COMM", AiffCommRaw(1, 4, 16, 16383 + 40, 0x8000000000000000UL), bigEndian: true), AiffSsnd(be16))),
                ("rate-denormal", RiffAiff("AIFF", RiffChunk("COMM", AiffCommRaw(1, 4, 16, 0, 1), bigEndian: true), AiffSsnd(be16))),
                ("ssnd-too-small", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), RiffChunk("SSND", new byte[4], bigEndian: true), RiffChunk("ANNO", new byte[12], bigEndian: true))),
                ("ssnd-offset-past-chunk", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), RiffChunk("SSND", AiffSsndBody(be16, int.MaxValue), bigEndian: true))),
                ("ssnd-missing", RiffAiff("AIFF", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), RiffChunk("ANNO", new byte[16], bigEndian: true))),
                ("comm-missing", RiffAiff("AIFF", RiffChunk("ANNO", new byte[26], bigEndian: true), AiffSsnd(be16))),
                ("aifc-comm-without-type", RiffAiff("AIFC", RiffChunk("COMM", AiffComm(1, 4, 16, 8000), bigEndian: true), AiffSsnd(be16), RiffChunk("ANNO", new byte[8], bigEndian: true))),
                ("aifc-ulaw", Aifc("ulaw", "", be16)),
                ("aifc-fl32", Aifc("fl32", "", be16)),
                ("aifc-uppercase-sowt", Aifc("SOWT", "", be16)),
            };
        }

        private static byte[] RiffChunk(string id, byte[] body, bool bigEndian = false, int? declaredSize = null)
        {
            using var chunk = new MemoryStream();
            chunk.Write(Encoding.ASCII.GetBytes(id), 0, 4);
            chunk.Write(Int32(declaredSize ?? body.Length, bigEndian), 0, 4);
            chunk.Write(body, 0, body.Length);
            if ((body.Length & 1) == 1)
                chunk.WriteByte(0);
            return chunk.ToArray();
        }

        private static byte[] RiffContainer(string magic, string formType, bool bigEndian, byte[][] chunks)
        {
            var body = Concat(Encoding.ASCII.GetBytes(formType), Concat(chunks));
            return Concat(Encoding.ASCII.GetBytes(magic), Int32(body.Length, bigEndian), body);
        }

        private static byte[] RiffWav(params byte[][] chunks) => RiffContainer("RIFF", "WAVE", false, chunks);

        private static byte[] RiffAiff(string formType, params byte[][] chunks) => RiffContainer("FORM", formType, true, chunks);

        private static byte[] Int32(int value, bool bigEndian)
        {
            var bytes = BitConverter.GetBytes(value);
            if (BitConverter.IsLittleEndian == bigEndian)
                Array.Reverse(bytes);
            return bytes;
        }

        private static byte[] Int16(int value, bool bigEndian)
        {
            var bytes = BitConverter.GetBytes((short)value);
            if (BitConverter.IsLittleEndian == bigEndian)
                Array.Reverse(bytes);
            return bytes;
        }

        private static byte[] Pcm16(short[] samples, bool bigEndian) =>
            Concat(samples.Select(sample => Int16(sample, bigEndian)).ToArray());

        private static byte[] WavFmt(int audioFormat, int channels, int sampleRate, int bits)
        {
            int blockAlign = channels * (bits / 8);
            return RiffChunk("fmt ", Concat(Int16(audioFormat, false), Int16(channels, false), Int32(sampleRate, false),
                Int32(sampleRate * blockAlign, false), Int16(blockAlign, false), Int16(bits, false)));
        }

        // COMM body: channels, frames, sample size, the 80-bit extended sample rate, and for AIFF-C the
        // compression type with an optional pstring name (padded to an even length).
        private static byte[] AiffComm(int channels, int frames, int bits, int sampleRate, string type = null, string name = null)
        {
            int exponent = 0;
            while ((sampleRate >> (exponent + 1)) > 0)
                exponent++;
            var comm = AiffCommRaw(channels, frames, bits, 16383 + exponent, (ulong)sampleRate << (63 - exponent));
            if (type == null)
                return comm;
            var tail = Encoding.ASCII.GetBytes(type);
            if (name != null)
            {
                var pstring = Concat(new[] { (byte)name.Length }, Encoding.ASCII.GetBytes(name));
                tail = Concat(tail, pstring, new byte[pstring.Length & 1]);
            }

            return Concat(comm, tail);
        }

        private static byte[] AiffCommRaw(int channels, int frames, int bits, int exponent, ulong mantissa)
        {
            var rate = new byte[8];
            for (int i = 0; i < 8; i++)
                rate[i] = (byte)(mantissa >> (56 - 8 * i));
            return Concat(Int16(channels, true), Int32(frames, true), Int16(bits, true), Int16(exponent, true), rate);
        }

        private static byte[] AiffSsndBody(byte[] sound, int dataOffset = 0) =>
            Concat(Int32(dataOffset, true), Int32(0, true), sound);

        private static byte[] AiffSsnd(byte[] sound) => RiffChunk("SSND", AiffSsndBody(sound), bigEndian: true);

        private static byte[] Compress(byte[] data, Func<Stream, Stream> encoder)
        {
            using var output = new MemoryStream();
            using (var stream = encoder(output))
                stream.Write(data, 0, data.Length);
            return output.ToArray();
        }

        private static List<(string, byte[])> Prefixed(params (string Name, byte Prefix, string Text)[] items)
        {
            var list = new List<(string, byte[])>();
            foreach (var (name, prefix, text) in items)
                list.Add((name, Concat(new[] { prefix }, Encoding.Latin1.GetBytes(text))));
            return list;
        }

        private static List<(string, byte[])> Ascii(params (string Name, string Text)[] items)
        {
            var list = new List<(string, byte[])>();
            foreach (var (name, text) in items)
                list.Add((name, Encoding.ASCII.GetBytes(text)));
            return list;
        }

        private static byte[] Concat(params byte[][] parts)
        {
            var output = new MemoryStream();
            foreach (var part in parts)
                output.Write(part, 0, part.Length);
            return output.ToArray();
        }

        private static byte[] Slice(byte[] data, int offset, int count)
        {
            var result = new byte[count];
            Buffer.BlockCopy(data, offset, result, 0, count);
            return result;
        }

        // h1-response, h2-frames, h2-connection and ws-frames read their input through a stream that caps every
        // read at (read-size byte % 64) + 1 bytes (Targets.ReadSize, #890). Each seed gets a read-size byte from
        // this cycle (1, 2, 7 and 64 bytes per read), so the corpus splits frames at several offsets and still
        // reads some inputs whole. It goes first, or after the h1-response method byte (afterPrefixBytes 1).
        private static readonly byte[] ReadSizeCycle = { 0, 1, 6, 63 };

        private static List<(string, byte[])> WithReadSizes(List<(string Name, byte[] Data)> seeds, int afterPrefixBytes = 0)
        {
            var prefixed = new List<(string, byte[])>(seeds.Count);
            for (int i = 0; i < seeds.Count; i++)
            {
                var data = seeds[i].Data;
                int split = Math.Min(afterPrefixBytes, data.Length);
                prefixed.Add((seeds[i].Name, Concat(Slice(data, 0, split),
                    new[] { ReadSizeCycle[i % ReadSizeCycle.Length] }, Slice(data, split, data.Length - split))));
            }

            return prefixed;
        }

        private static byte[] Hex(string hex) => Convert.FromHexString(hex);
    }
}
