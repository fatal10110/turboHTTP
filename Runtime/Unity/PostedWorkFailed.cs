using System;

namespace TurboHTTP.Unity
{
    /// <summary>Told why a <see cref="PostedWorkItem"/>'s callback will never run.</summary>
    internal delegate void PostedWorkFailed(object owner, object state, Exception exception);
}
