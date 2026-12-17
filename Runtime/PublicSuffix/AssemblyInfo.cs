using System.Runtime.CompilerServices;
using UnityEngine.Scripting;

// Nothing in a player references TurboHTTP.PublicSuffix (it registers itself with the cookie jar),
// so without this UnityLinker may skip the assembly and PublicSuffixListRegistration never runs (#772).
[assembly: AlwaysLinkAssembly]
[assembly: InternalsVisibleTo("TurboHTTP.Tests.Runtime")]
