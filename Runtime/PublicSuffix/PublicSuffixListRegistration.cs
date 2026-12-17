using System;
using TurboHTTP.Middleware;
using UnityEngine;
using UnityEngine.Scripting;

namespace TurboHTTP.PublicSuffix
{
    /// <summary>
    /// Registers the bundled Public Suffix List with <see cref="CookieJar"/>, so a jar without an
    /// <c>isPublicSuffix</c> predicate rejects a <c>Domain</c> attribute that names a public suffix
    /// (RFC 6265 section 5.3 step 5) by the full list instead of the built-in fallback list.
    /// </summary>
    /// <remarks>
    /// This assembly is on by default and needs no code: it registers itself at startup. The list
    /// itself (about 45 KB compressed) is decoded the first time a jar consults it. Defining
    /// <c>TURBOHTTP_NO_PUBLIC_SUFFIX_LIST</c> (Player Settings &gt; Scripting Define Symbols) leaves
    /// this assembly and its data out of the build. The list is MPL-2.0; see
    /// <c>Third-Party Notices.md</c>.
    /// </remarks>
    public static class PublicSuffixListRegistration
    {
        private static readonly Func<string, bool> Matcher = PublicSuffixList.IsBundledPublicSuffix;

        /// <summary>
        /// Registers the bundled list with <see cref="CookieJar"/>. Idempotent and cheap (the list is
        /// not decoded here). Runs automatically at
        /// <see cref="RuntimeInitializeLoadType.SubsystemRegistration"/> and after each Editor domain
        /// reload, before any cookie is stored.
        /// </summary>
        [Preserve]
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        public static void EnsureRegistered()
        {
            CookieJar.RegisterPublicSuffixList(Matcher);
        }
    }
}
