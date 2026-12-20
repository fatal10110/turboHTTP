using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("TurboHTTP.Tests.Runtime")]

// TurboHTTP.PublicSuffix registers the bundled Public Suffix List through
// CookieJar.RegisterPublicSuffixList at startup; Middleware never references it (#772).
[assembly: InternalsVisibleTo("TurboHTTP.PublicSuffix")]

// The parser fuzz harness (Tools~/fuzz, not shipped): the inflate-layer target (#901).
[assembly: InternalsVisibleTo("TurboHTTP.Fuzz")]
