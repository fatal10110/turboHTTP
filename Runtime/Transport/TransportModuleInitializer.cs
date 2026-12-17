using System.Runtime.CompilerServices;
using TurboHTTP.Core;

namespace TurboHTTP.Transport
{
    /// <summary>
    /// Auto-registers <see cref="RawSocketTransport"/> with <see cref="HttpTransportFactory"/>
    /// when the TurboHTTP.Transport assembly is loaded, where the runtime runs module initializers.
    /// <para>
    /// Secondary path only: Unity 2021.3 does not run <c>[ModuleInitializer]</c> reliably, so the
    /// primary registration is the RuntimeInitializeOnLoadMethod bootstrap in TurboHTTP.Complete.
    /// Without either, call <see cref="RawSocketTransport.EnsureRegistered"/> at startup.
    /// </para>
    /// <para>
    /// It registers only when nothing is registered yet (#859). A runtime may run it late, at the
    /// first touch of this assembly, for example inside an application's own factory that constructs
    /// a <see cref="RawSocketTransport"/>; the replacing <see cref="RawSocketTransport.EnsureRegistered"/>
    /// would then silently overwrite that registration.
    /// </para>
    /// </summary>
    internal static class TransportModuleInitializer
    {
        [ModuleInitializer]
        internal static void Initialize()
        {
            HttpTransportFactory.RegisterIfNone(
                RawSocketTransport.Registration.Default,
                RawSocketTransport.Registration.WithBackend,
                RawSocketTransport.Registration.WithOptions,
                RawSocketTransport.Registration.Capabilities);
        }
    }
}
