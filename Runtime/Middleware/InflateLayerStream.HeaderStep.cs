namespace TurboHTTP.Middleware
{
    internal sealed partial class InflateLayerStream
    {
        private enum HeaderStep
        {
            Fixed,
            ExtraLength,
            Extra,
            Name,
            Comment,
            HeaderCrc
        }
    }
}
