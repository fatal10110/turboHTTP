namespace TurboHTTP.Core
{
    /// <summary>
    /// Where an interceptor a plugin contributes through
    /// <see cref="PluginContext.RegisterInterceptor(IHttpInterceptor, InterceptorPlacement)"/> sits in the
    /// client pipeline, relative to the interceptors configured in <see cref="UHttpClientOptions.Interceptors"/>.
    /// </summary>
    /// <remarks>
    /// Interceptors run in pipeline order: the outermost sees the request first and the response last.
    /// The client's chain is, from outermost to innermost: every registered plugin's
    /// <see cref="Outermost"/> contributions, then the configured interceptors, then every registered
    /// plugin's <see cref="Innermost"/> contributions. Within each of the two plugin bands, plugins keep
    /// their registration order (the plugin registered first sits outside the ones registered later; a
    /// plugin added by a concurrent registration counts from when its initialization completed), and one
    /// plugin's contributions keep the order of its calls. The order of the whole chain is validated
    /// against the <see cref="InterceptorRole"/> rules after placement, when the plugin registers; an
    /// unsafe order fails the registration. The numeric values are stable.
    /// </remarks>
    public enum InterceptorPlacement
    {
        /// <summary>Inside (after) the configured interceptors and the plugins registered earlier: it sees the request last and the response first. The placement of <see cref="PluginContext.RegisterInterceptor(IHttpInterceptor)"/>.</summary>
        Innermost = 0,

        /// <summary>Outside (before) the configured interceptors, and inside the <see cref="Outermost"/> contributions of the plugins registered earlier: for example an auth interceptor that must sit outside a configured cache.</summary>
        Outermost = 1
    }
}
