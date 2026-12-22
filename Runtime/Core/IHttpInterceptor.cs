namespace TurboHTTP.Core
{
    /// <summary>
    /// Wraps a downstream dispatch function.
    /// </summary>
    public interface IHttpInterceptor
    {
        /// <summary>
        /// Wraps the next link in the interceptor chain.
        /// </summary>
        /// <remarks>
        /// A client may call <see cref="Wrap"/> more than once for the same interceptor: the
        /// constructor validates the chain before it creates a transport, and every plugin
        /// registration or unregistration recomposes the pipeline. Implementations must therefore
        /// be side-effect free and return an equivalent dispatch function on every call.
        /// The task of the returned dispatch function must not complete before every dispatch it started
        /// through <paramref name="next"/> has: the request body is released once it completes.
        /// </remarks>
        /// <param name="next">The next dispatch function in the pipeline.</param>
        /// <returns>
        /// A new dispatch function that wraps the <paramref name="next"/> dispatch. Must not be
        /// <see langword="null"/>: pipeline composition rejects a <see langword="null"/> result
        /// with an <see cref="System.ArgumentException"/>.
        /// </returns>
        DispatchFunc Wrap(DispatchFunc next);
    }
}
