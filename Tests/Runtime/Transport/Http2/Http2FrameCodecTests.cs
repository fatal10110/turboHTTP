using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Transport.Http2;

namespace TurboHTTP.Tests.Transport.Http2
{
    [TestFixture]
    public class Http2FrameCodecTests
    {
        [Test]
        public void DataFrame_RoundTrip()
        {
            Task.Run(async () =>
            {
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.Data,
                    Flags = Http2FrameFlags.EndStream,
                    StreamId = 1,
                    Payload = new byte[] { 0x48, 0x65, 0x6C, 0x6C, 0x6F },
                    Length = 5
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void HeadersFrame_RoundTrip()
        {
            Task.Run(async () =>
            {
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.Headers,
                    Flags = Http2FrameFlags.EndHeaders | Http2FrameFlags.EndStream,
                    StreamId = 3,
                    Payload = new byte[] { 0x82, 0x86, 0x84 },
                    Length = 3
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void SettingsFrame_RoundTrip()
        {
            Task.Run(async () =>
            {
                var payload = new byte[] { 0x00, 0x02, 0x00, 0x00, 0x00, 0x00 }; // ENABLE_PUSH=0
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.Settings,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = payload,
                    Length = 6
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void PingFrame_RoundTrip()
        {
            Task.Run(async () =>
            {
                var payload = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 };
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.Ping,
                    Flags = Http2FrameFlags.Ack,
                    StreamId = 0,
                    Payload = payload,
                    Length = 8
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void GoAwayFrame_RoundTrip()
        {
            Task.Run(async () =>
            {
                var payload = new byte[8];
                payload[3] = 5; // Last-Stream-ID = 5
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.GoAway,
                    Flags = Http2FrameFlags.None,
                    StreamId = 0,
                    Payload = payload,
                    Length = 8
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void WindowUpdateFrame_RoundTrip()
        {
            Task.Run(async () =>
            {
                var payload = new byte[] { 0x00, 0x00, 0xFF, 0xFF };
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.WindowUpdate,
                    Flags = Http2FrameFlags.None,
                    StreamId = 1,
                    Payload = payload,
                    Length = 4
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void RstStreamFrame_RoundTrip()
        {
            Task.Run(async () =>
            {
                var payload = new byte[] { 0x00, 0x00, 0x00, 0x08 }; // CANCEL
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.RstStream,
                    Flags = Http2FrameFlags.None,
                    StreamId = 1,
                    Payload = payload,
                    Length = 4
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ContinuationFrame_RoundTrip()
        {
            Task.Run(async () =>
            {
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.Continuation,
                    Flags = Http2FrameFlags.EndHeaders,
                    StreamId = 1,
                    Payload = new byte[] { 0x01, 0x02 },
                    Length = 2
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void StreamId_31BitMasking_HighBitCleared()
        {
            Task.Run(async () =>
            {
                var ms = new MemoryStream();
                var codec = new Http2FrameCodec(ms);

                // Write frame with max stream ID (2^31 - 1)
                var frame = new Http2Frame
                {
                    Type = Http2FrameType.Data,
                    StreamId = int.MaxValue,
                    Payload = Array.Empty<byte>(),
                    Length = 0
                };
                await codec.WriteFrameAsync(frame, CancellationToken.None);

                ms.Position = 0;
                var read = await codec.ReadFrameAsync(Http2Constants.DefaultMaxFrameSize, CancellationToken.None);
                Assert.AreEqual(int.MaxValue, read.StreamId);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void StreamId_Zero_ConnectionLevel()
        {
            Task.Run(async () =>
            {
                await AssertFrameRoundTrip(new Http2Frame
                {
                    Type = Http2FrameType.Settings,
                    StreamId = 0,
                    Payload = Array.Empty<byte>(),
                    Length = 0
                });
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void ZeroPayload_EmptyArray()
        {
            Task.Run(async () =>
            {
                var ms = new MemoryStream();
                var codec = new Http2FrameCodec(ms);

                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Settings,
                    Flags = Http2FrameFlags.Ack,
                    StreamId = 0,
                    Payload = Array.Empty<byte>(),
                    Length = 0
                }, CancellationToken.None);

                ms.Position = 0;
                var read = await codec.ReadFrameAsync(Http2Constants.DefaultMaxFrameSize, CancellationToken.None);
                Assert.AreEqual(0, read.Length);
                Assert.IsNotNull(read.Payload);
                Assert.AreEqual(0, read.Payload.Length);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void WriteFrameAsync_UsesFrameLengthNotPayloadBufferLength()
        {
            Task.Run(async () =>
            {
                var ms = new MemoryStream();
                var codec = new Http2FrameCodec(ms);
                var payload = new byte[] { 1, 2, 3, 4, 5 };

                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Data,
                    Flags = Http2FrameFlags.None,
                    StreamId = 1,
                    Payload = payload,
                    Length = 3
                }, CancellationToken.None);

                var written = ms.ToArray();
                Assert.AreEqual(Http2Constants.FrameHeaderSize + 3, written.Length);
                Assert.AreEqual(0x00, written[0]);
                Assert.AreEqual(0x00, written[1]);
                Assert.AreEqual(0x03, written[2]);
                Assert.AreEqual(1, written[9]);
                Assert.AreEqual(2, written[10]);
                Assert.AreEqual(3, written[11]);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void WriteFrameAsync_LengthExceedsPayload_Throws()
        {
            Task.Run(async () =>
            {
                var ms = new MemoryStream();
                var codec = new Http2FrameCodec(ms);
                var payload = new byte[] { 1, 2, 3 };

                AssertAsync.ThrowsAsync<ArgumentException>(async () =>
                    await codec.WriteFrameAsync(new Http2Frame
                    {
                        Type = Http2FrameType.Data,
                        Flags = Http2FrameFlags.None,
                        StreamId = 1,
                        Payload = payload,
                        Length = 4
                    }, CancellationToken.None));
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void WriteFrameAsync_FlushFalse_DefersFlush()
        {
            Task.Run(async () =>
            {
                var stream = new FlushCountingStream();
                var codec = new Http2FrameCodec(stream);

                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Headers,
                    Flags = Http2FrameFlags.None,
                    StreamId = 1,
                    Payload = new byte[] { 1, 2, 3 },
                    Length = 3
                }, CancellationToken.None, flush: false);

                Assert.AreEqual(0, stream.FlushCount);

                await codec.WriteFrameAsync(new Http2Frame
                {
                    Type = Http2FrameType.Continuation,
                    Flags = Http2FrameFlags.EndHeaders,
                    StreamId = 1,
                    Payload = new byte[] { 4, 5 },
                    Length = 2
                }, CancellationToken.None, flush: true);

                // Some runtimes implement FlushAsync by calling Flush internally, so count can be 1 or 2.
                Assert.GreaterOrEqual(stream.FlushCount, 1);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void FrameSizeValidation_RejectsOversized()
        {
            Task.Run(async () =>
            {
                var ms = new MemoryStream();
                // Write a raw frame header with length > maxFrameSize
                var header = new byte[9];
                header[0] = 0x01; // length = 65536
                header[1] = 0x00;
                header[2] = 0x00;
                header[3] = 0x00; // type DATA
                // Write header + enough dummy payload
                ms.Write(header, 0, 9);
                ms.Write(new byte[65536], 0, 65536);
                ms.Position = 0;

                var codec = new Http2FrameCodec(ms);
                AssertAsync.ThrowsAsync<Http2ProtocolException>(
                    () => codec.ReadFrameAsync(Http2Constants.DefaultMaxFrameSize, CancellationToken.None));
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void WritePrefaceAsync_Correct24Bytes()
        {
            Task.Run(async () =>
            {
                var ms = new MemoryStream();
                var codec = new Http2FrameCodec(ms);
                await codec.WritePrefaceAsync(CancellationToken.None);

                var written = ms.ToArray();
                Assert.AreEqual(Http2Constants.ConnectionPreface.Length, written.Length);
                Assert.AreEqual(Http2Constants.ConnectionPreface, written);
            }).GetAwaiter().GetResult();
        }

        [Test]
        public void HasFlag_EndStream()
        {
            var frame = new Http2Frame { Flags = Http2FrameFlags.EndStream };
            Assert.IsTrue(frame.HasFlag(Http2FrameFlags.EndStream));
            Assert.IsFalse(frame.HasFlag(Http2FrameFlags.EndHeaders));
        }

        [Test]
        public void HasFlag_Multiple()
        {
            var frame = new Http2Frame
            {
                Flags = Http2FrameFlags.EndStream | Http2FrameFlags.EndHeaders
            };
            Assert.IsTrue(frame.HasFlag(Http2FrameFlags.EndStream));
            Assert.IsTrue(frame.HasFlag(Http2FrameFlags.EndHeaders));
            Assert.IsFalse(frame.HasFlag(Http2FrameFlags.Padded));
        }

        private static async Task AssertFrameRoundTrip(Http2Frame original)
        {
            var ms = new MemoryStream();
            var codec = new Http2FrameCodec(ms);

            await codec.WriteFrameAsync(original, CancellationToken.None);
            ms.Position = 0;
            var read = await codec.ReadFrameAsync(Http2Constants.DefaultMaxFrameSize, CancellationToken.None);

            Assert.AreEqual(original.Type, read.Type);
            Assert.AreEqual(original.Flags, read.Flags);
            Assert.AreEqual(original.StreamId, read.StreamId);
            Assert.AreEqual(original.Payload.Length, read.Length);
            Assert.AreEqual(original.Payload, read.Payload);
        }

        private sealed class FlushCountingStream : MemoryStream
        {
            public int FlushCount { get; private set; }

            public override void Flush()
            {
                FlushCount++;
                base.Flush();
            }

            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                FlushCount++;
                return base.FlushAsync(cancellationToken);
            }
        }
    }

    /// <summary>
    /// #719: a 64-bit field of the HTTP/2 transport is read and written through Interlocked, never
    /// Volatile. Volatile.Read/Write(ref long) is not guaranteed atomic on 32-bit IL2CPP targets (ARMv7),
    /// so a torn read of, for example, the codec's write-progress timestamp could report a false send
    /// stall and fail a healthy connection. Scans the transport sources this test was compiled with.
    /// </summary>
    [TestFixture]
    public class Http2LongFieldAtomicityTests
    {
        // A field declaration: at least one modifier (locals have none), then a 64-bit type and one or more
        // declarators (name, optional initializer), ending in ;. "=>" is an expression-bodied member, not a field.
        private static readonly Regex s_longField = new Regex(
            @"^\s*(?:(?:private|internal|public|protected|static|readonly|volatile)\s+)+" +
            @"(?:long|ulong|double|(?:System\.)?(?:Int64|UInt64|Double))\s+" +
            @"(?<name>\w+)(?:\s*=(?!>)[^,;]*)?(?:\s*,\s*(?<name>\w+)(?:\s*=(?!>)[^,;]*)?)*\s*;",
            RegexOptions.Multiline);

        private static readonly Regex s_volatileAccess = new Regex(
            @"Volatile\.(?:Read|Write)\(\s*ref\s+(?:\w+\.)*(\w+)");

        [Test]
        public void Http2Sources_AccessNoLongFieldThroughVolatile()
        {
            string[] files = Directory.GetFiles(ResolveHttp2SourceDirectory(), "*.cs");
            var longFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (string file in files)
                CollectLongFields(File.ReadAllText(file), longFields);

            Assert.IsTrue(longFields.Contains("_writeProgressTimestamp"), "the scan must see the codec's long field");

            var violations = new List<string>();
            foreach (string file in files)
                FindVolatileLongAccess(Path.GetFileName(file), File.ReadAllLines(file), longFields, violations);

            Assert.IsEmpty(violations, "use Interlocked.Read/Exchange for 64-bit fields:\n" + string.Join("\n", violations));
        }

        [Test]
        public void Scan_FlagsVolatileAccessToALongField()
        {
            // The shape #719 fixed: a long field written and read with Volatile.
            const string source =
                "        private long _writeProgressTimestamp;\n" +
                "        private int _count;\n" +
                "        private static ulong _sent, _received = 0;\n" +
                "        internal double _rate = 1.5;\n" +
                "        internal long Elapsed => Volatile.Read(ref _writeProgressTimestamp);\n" +
                "            Volatile.Write(ref _writeProgressTimestamp, 0);\n" +
                "            long local = Volatile.Read(ref _count);\n";
            var longFields = new HashSet<string>(StringComparer.Ordinal);
            CollectLongFields(source, longFields);
            CollectionAssert.AreEquivalent(new[] { "_writeProgressTimestamp", "_sent", "_received", "_rate" }, longFields);

            var violations = new List<string>();
            FindVolatileLongAccess("sample.cs", source.Split('\n'), longFields, violations);
            Assert.AreEqual(2, violations.Count, string.Join("\n", violations));
        }

        private static void CollectLongFields(string source, HashSet<string> longFields)
        {
            foreach (Match match in s_longField.Matches(source))
            {
                foreach (Capture name in match.Groups["name"].Captures)
                    longFields.Add(name.Value);
            }
        }

        private static void FindVolatileLongAccess(
            string fileName,
            string[] lines,
            HashSet<string> longFields,
            List<string> violations)
        {
            for (int i = 0; i < lines.Length; i++)
            {
                foreach (Match match in s_volatileAccess.Matches(lines[i]))
                {
                    if (longFields.Contains(match.Groups[1].Value))
                        violations.Add(fileName + ":" + (i + 1) + ": " + lines[i].Trim());
                }
            }
        }

        private static string ResolveHttp2SourceDirectory([CallerFilePath] string thisFile = "")
        {
            // Tests/Runtime/Transport/Http2/<this file> -> the package root.
            string testDirectory = Path.GetDirectoryName(thisFile) ?? string.Empty;
            string directory = Path.GetFullPath(
                Path.Combine(testDirectory, "..", "..", "..", "..", "Runtime", "Transport", "Http2"));
            if (!Directory.Exists(directory))
                TestRequirements.IgnoreEnvironment("The transport sources are not on disk (player build): " + directory);
            return directory;
        }
    }
}
