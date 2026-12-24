using System;

namespace TurboHTTP.Core.Internal
{
    internal sealed partial class CapabilityEnforcedInterceptor : IHttpInterceptor, IInterceptorRole
    {
        private readonly string _pluginName;
        private readonly IHttpInterceptor _inner;
        private readonly PluginCapabilities _capabilities;
        private readonly bool _canMutateRequest;
        private readonly bool _canMutateResponse;
        private readonly bool _canHandleErrors;

        public CapabilityEnforcedInterceptor(
            string pluginName,
            IHttpInterceptor inner,
            PluginCapabilities capabilities,
            bool canMutateRequest,
            bool canMutateResponse,
            bool canHandleErrors)
        {
            _pluginName = pluginName ?? string.Empty;
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _capabilities = capabilities;
            _canMutateRequest = canMutateRequest;
            _canMutateResponse = canMutateResponse;
            _canHandleErrors = canHandleErrors;
        }

        // The wrapper takes the wrapped interceptor's place, so it carries its ordering role (#55).
        InterceptorRole IInterceptorRole.Role => InterceptorOrdering.GetRole(_inner);

        public DispatchFunc Wrap(DispatchFunc next)
        {
            if (next == null)
                throw new ArgumentNullException(nameof(next));

            return new GuardedLink(this, next).DispatchAsync;
        }

        // Shared by the request and the response signature. HttpHeaders stores a null value as "".
        private static int ComputeHeadersHash(HttpHeaders headers)
        {
            if (headers == null || headers.Count == 0)
                return 0;

            unchecked
            {
                var hash = 17;
                foreach (var field in headers.Fields)
                {
                    hash = (hash * 31) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(field.Name);
                    var values = field.Values;
                    for (int i = 0; i < values.Count; i++)
                        hash = (hash * 31) ^ StringComparer.Ordinal.GetHashCode(values[i]);
                }

                return hash;
            }
        }
    }
}
