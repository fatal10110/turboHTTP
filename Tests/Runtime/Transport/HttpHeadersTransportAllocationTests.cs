#if NETCOREAPP
using System.IO;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>Allocations of the transport's header paths for ten header fields (#523, #819).</summary>
    [TestFixture]
    public sealed class HttpHeadersTransportAllocationTests
    {
        // 3000 B on .NET 8: the name and value strings, the presized collection and the framing lookups. The
        // margin stays below one smallest object (24 B) per field. A list per name took 4168 B.
        private const long TenFieldBudgetBytes = 3200;

        private static readonly string[] ResponseFields =
        {
            "Content-Type: application/json", "Content-Length: 1234", "Connection: keep-alive",
            "Date: Tue, 22 Dec 2026 10:00:00 GMT", "Server: test", "Cache-Control: no-cache",
            "ETag: \"abc\"", "Vary: Accept-Encoding", "X-Request-Id: 42", "Age: 1",
        };

        [Test]
        public void ValidateFields_TenHeaderRequest_AllocatesNothing()
        {
            var template = new HttpHeaders();
            for (int i = 0; i < 10; i++)
                template.Set("X-Header-" + i, "value");

            // A fresh collection per run: a cached names snapshot must not hide a per-request cost.
            long clone = ThreadAllocations.PerRun(() => template.Clone());
            long cloneAndValidate = ThreadAllocations.PerRun(() => HttpFieldValidator.ValidateFields(template.Clone()));

            TestContext.WriteLine("[#819][Allocation] validate_10 bytes=" + (cloneAndValidate - clone));
            Assert.AreEqual(0, cloneAndValidate - clone);
        }

        [Test]
        public void ParseHead_TenHeaderResponse_StaysWithinBudget()
        {
            var emptyHead = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n");
            var fullHead = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" + string.Join("\r\n", ResponseFields) + "\r\n\r\n");

            // The difference leaves out what every head costs (async state machines, reader, stream).
            long empty = ThreadAllocations.PerRun(() => ParseHead(emptyHead));
            long full = ThreadAllocations.PerRun(() => ParseHead(fullHead));

            TestContext.WriteLine("[#523][Allocation] parse_10 bytes=" + (full - empty));
            Assert.LessOrEqual(full - empty, TenFieldBudgetBytes);
        }

        private static void ParseHead(byte[] head)
        {
            using var stream = new MemoryStream(head);
            var parse = Http11ResponseParser.ParseHeadAsync(stream, HttpMethod.HEAD, CancellationToken.None);
            Assert.IsTrue(parse.IsCompletedSuccessfully);
            parse.Result.Dispose();
        }
    }
}
#endif
