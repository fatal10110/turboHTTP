namespace TurboHTTP.Core.Internal
{
    internal sealed partial class CapabilityEnforcedInterceptor
    {
        private sealed partial class InvocationGuard
        {
            private interface IObservedBodySignature
            {
                int ObservationStateHash { get; }
            }
        }
    }
}
