using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Transport.Http1;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Tests.Transport
{
    /// <summary>One text line as a string, for tests of the reader itself; the product parses the bytes.</summary>
    internal static class BufferedStreamReaderLineExtensions
    {
        internal static ValueTask<string> ReadLineAsync(this BufferedStreamReader reader, CancellationToken ct, int maxLength) =>
            reader.ReadLinesAsync<string>(null, DecodeLine, ct, maxLength);

        private static bool DecodeLine(ref string line, byte[] source, int offset, int length, int maxLength)
        {
            line = EncodingHelper.Latin1.GetString(
                source, offset, BufferedStreamReader.GetTextLineLength(source, offset, length, maxLength));
            return true;
        }
    }
}
