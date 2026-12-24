namespace TurboHTTP.Unity
{
    internal sealed partial class MainThreadWorkQueue
    {
        private static class StopwatchTimestamp
        {
            public static long Now => System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }
}
