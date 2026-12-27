namespace TurboHTTP.Transport.Internal
{
    /// <summary>Moves the one reference that owns a disposable (a lease, a dial claim) between owners.</summary>
    internal static class OwnedReference
    {
        /// <summary>Moves an owned reference out of a local: the callee owns it from here.</summary>
        internal static T Take<T>(ref T owned) where T : class
        {
            var value = owned;
            owned = null;
            return value;
        }
    }
}
