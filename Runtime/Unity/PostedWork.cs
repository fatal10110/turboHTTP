namespace TurboHTTP.Unity
{
    /// <summary>
    /// The callback of a <see cref="PostedWorkItem"/>. Pass a cached delegate and hand the per-call values over in
    /// the three arguments, so posting allocates nothing. An exception it lets escape reaches whoever drains the queue.
    /// </summary>
    internal delegate void PostedWork(object owner, object callback, object state);
}
