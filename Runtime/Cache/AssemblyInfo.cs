using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("TurboHTTP.Tests.Runtime")]

// The parser fuzz harness (Tools~/fuzz, not shipped): the cache-headers target (#901).
[assembly: InternalsVisibleTo("TurboHTTP.Fuzz")]
