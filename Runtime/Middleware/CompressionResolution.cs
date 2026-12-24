namespace TurboHTTP.Middleware
{
    internal enum CompressionResolution
    {
        PassThrough,
        Decode,
        TooManyCodings
    }
}
