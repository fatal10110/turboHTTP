using System;
using System.Collections.Generic;

namespace TurboHTTP.Core
{
    /// <summary>
    /// Represents a composed chain of HTTP interceptors terminating at an HTTP transport.
    /// </summary>
    public sealed class InterceptorPipeline
    {
        private readonly DispatchFunc _pipeline;

        /// <summary>
        /// Initializes a new instance of the <see cref="InterceptorPipeline"/> class, composing
        /// the provided interceptors around the terminal transport dispatch function.
        /// </summary>
        /// <param name="interceptors">The list of interceptors to compose.</param>
        /// <param name="transport">The terminal transport used to send the request.</param>
        /// <exception cref="ArgumentNullException"><paramref name="interceptors"/> or <paramref name="transport"/> is null.</exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="interceptors"/> contains a null element, or an interceptor's
        /// <see cref="IHttpInterceptor.Wrap"/> returned null.
        /// </exception>
        public InterceptorPipeline(IReadOnlyList<IHttpInterceptor> interceptors, IHttpTransport transport)
        {
            if (interceptors == null)
                throw new ArgumentNullException(nameof(interceptors));
            if (transport == null)
                throw new ArgumentNullException(nameof(transport));

            DispatchFunc terminal = transport.DispatchAsync;
            for (int i = interceptors.Count - 1; i >= 0; i--)
            {
                var interceptor = interceptors[i];
                if (interceptor == null)
                    throw new ArgumentException("Interceptor list cannot contain null elements.", nameof(interceptors));

                var next = terminal;
                terminal = interceptor.Wrap(next);
                if (terminal == null)
                {
                    // A null chain would only fail later, at dispatch; reject it while composing (#558).
                    throw new ArgumentException(
                        "Interceptor '" + interceptor.GetType().FullName + "' returned a null dispatch function from Wrap.",
                        nameof(interceptors));
                }
            }

            _pipeline = terminal;
        }

        /// <summary>
        /// Gets the composed dispatch function representing the entire pipeline.
        /// </summary>
        public DispatchFunc Pipeline => _pipeline;
    }
}
