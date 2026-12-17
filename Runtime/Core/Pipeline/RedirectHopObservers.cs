using System;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Notified of each redirect hop request a redirect interceptor derives, before it is dispatched
    /// and after the redirect interceptor applied its cross-origin header stripping. Interceptors that
    /// sit outside the redirect interceptor see only the first request of a chain; they register
    /// through <see cref="RedirectHopObservers.Add"/> before it runs and may adjust each hop's
    /// headers (e.g. the Cookie header for the hop's request-uri, RFC 6265 section 5.4, or the
    /// credential on a hop back to the origin it was attached for, #738).
    /// Internal: the redirect interceptor (Middleware) and the auth interceptor (Auth) both reach it
    /// through Core's InternalsVisibleTo, so neither module references the other.
    /// </summary>
    internal interface IRedirectHopRequestObserver
    {
        void OnRedirectRequest(UHttpRequest hopRequest, RequestContext context);
    }

    /// <summary>
    /// Per-request registry of <see cref="IRedirectHopRequestObserver"/>s and the redirect-scope
    /// marker, both kept in <see cref="RequestContext"/> state. The hops of one request run
    /// sequentially, so the state is never raced for one context.
    /// </summary>
    internal static class RedirectHopObservers
    {
        /// <summary>Context state key of the observer array (copied on write).</summary>
        internal const string ObserversStateKey = "TurboHTTP.Middleware.RedirectResponseObservers";

        /// <summary>Context state key of the number of redirect interceptors running on the context.</summary>
        internal const string ActiveScopeDepthStateKey = "TurboHTTP.Middleware.RedirectActiveDepth";

        /// <summary>
        /// True while a redirect interceptor is running on <paramref name="context"/>: the caller is
        /// then inside it and sees every hop itself.
        /// </summary>
        internal static bool IsRedirectScopeActive(RequestContext context)
        {
            return context != null && context.GetState(ActiveScopeDepthStateKey, 0) > 0;
        }

        /// <summary>
        /// Registers <paramref name="observer"/> for the hops of every redirect interceptor that runs
        /// later on <paramref name="context"/>. Idempotent per observer. A no-op while a redirect
        /// interceptor is active on the context (see <see cref="IsRedirectScopeActive"/>).
        /// </summary>
        internal static void Add(RequestContext context, IRedirectHopRequestObserver observer)
        {
            if (context == null || observer == null || IsRedirectScopeActive(context))
                return;

            var existing = context.GetState<IRedirectHopRequestObserver[]>(ObserversStateKey);
            if (existing == null)
            {
                context.SetState(ObserversStateKey, new[] { observer });
                return;
            }

            for (int i = 0; i < existing.Length; i++)
            {
                if (ReferenceEquals(existing[i], observer))
                    return;
            }

            var updated = new IRedirectHopRequestObserver[existing.Length + 1];
            Array.Copy(existing, updated, existing.Length);
            updated[existing.Length] = observer;
            context.SetState(ObserversStateKey, updated);
        }

        /// <summary>The observers registered on <paramref name="context"/> so far, or null.</summary>
        internal static IRedirectHopRequestObserver[] Snapshot(RequestContext context)
        {
            return context?.GetState<IRedirectHopRequestObserver[]>(ObserversStateKey);
        }
    }
}
