using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("TurboHTTP.Tests.Runtime")]

// Development harnesses, never shipped (#869): only the builds that run them define TURBOHTTP_DEV_HARNESS
// (shadow_build.py editor-harness, Tools~/unity/build-player.sh). Tests/Editor/ShippedFriendAssembliesTests.cs pins the rest.
#if TURBOHTTP_DEV_HARNESS
// The parser fuzz harness (Tools~/fuzz, not shipped): the cache-headers target (#901).
[assembly: InternalsVisibleTo("TurboHTTP.Fuzz")]
#endif
