using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("TurboHTTP.Transport")]
[assembly: InternalsVisibleTo("TurboHTTP.Testing")]
[assembly: InternalsVisibleTo("TurboHTTP.JSON")]
[assembly: InternalsVisibleTo("TurboHTTP.Files")]
[assembly: InternalsVisibleTo("TurboHTTP.Auth")]
[assembly: InternalsVisibleTo("TurboHTTP.Cache")]
[assembly: InternalsVisibleTo("TurboHTTP.Middleware")]
[assembly: InternalsVisibleTo("TurboHTTP.Observability")]
[assembly: InternalsVisibleTo("TurboHTTP.RateLimit")]
[assembly: InternalsVisibleTo("TurboHTTP.WebSocket")]
[assembly: InternalsVisibleTo("TurboHTTP.WebSocket.Transport")]
[assembly: InternalsVisibleTo("TurboHTTP.Unity")]
[assembly: InternalsVisibleTo("TurboHTTP.Complete")]
[assembly: InternalsVisibleTo("TurboHTTP.Tests.Runtime")]

// Development harnesses, never shipped (#869): only the builds that run them define TURBOHTTP_DEV_HARNESS
// (shadow_build.py editor-harness, Tools~/unity/build-player.sh). Tests/Editor/ShippedFriendAssembliesTests.cs pins the rest.
#if TURBOHTTP_DEV_HARNESS
// The soak and lossy-network harness (Tools~/soak, not shipped): pool counters (#114).
[assembly: InternalsVisibleTo("TurboHTTP.Soak")]
// The parser fuzz harness (Tools~/fuzz, not shipped): the auth-challenge target (#901).
[assembly: InternalsVisibleTo("TurboHTTP.Fuzz")]
#endif
