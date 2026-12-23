using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("TurboHTTP.Tests.Runtime")]

// TurboHTTP.PublicSuffix registers the bundled Public Suffix List through
// CookieJar.RegisterPublicSuffixList at startup; Middleware never references it (#772).
[assembly: InternalsVisibleTo("TurboHTTP.PublicSuffix")]

// Development harnesses, never shipped (#869): only the builds that run them define TURBOHTTP_DEV_HARNESS
// (shadow_build.py editor-harness, Tools~/unity/build-player.sh). Tests/Editor/ShippedFriendAssembliesTests.cs pins the rest.
#if TURBOHTTP_DEV_HARNESS
// The parser fuzz harness (Tools~/fuzz, not shipped): the inflate-layer target (#901).
[assembly: InternalsVisibleTo("TurboHTTP.Fuzz")]
#endif
