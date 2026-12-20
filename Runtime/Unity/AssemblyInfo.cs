using System.Runtime.CompilerServices;

// The WebSocket bridge queues its lifecycle callbacks through MainThreadDispatcher.ExecuteLifecycleInOrderAsync (#1478).
[assembly: InternalsVisibleTo("TurboHTTP.Unity.WebSocket")]
[assembly: InternalsVisibleTo("TurboHTTP.Tests.Runtime")]
[assembly: InternalsVisibleTo("TurboHTTP.Tests.Editor")]
