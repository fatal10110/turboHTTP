namespace TurboHTTP.Middleware
{
    internal sealed partial class InflateLayerStream
    {
        private enum Phase
        {
            DeflateHeader,
            GzipHeader,
            Body,
            Trailer,
            RawDrain,
            Done
        }
    }
}
