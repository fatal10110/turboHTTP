namespace TurboHTTP.Middleware
{
    internal sealed partial class InflateLayerStream
    {
        private enum Format
        {
            Gzip,
            Zlib,
            RawDeflate
        }
    }
}
