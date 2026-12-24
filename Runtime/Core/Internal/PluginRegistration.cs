using System;
using System.Collections.Generic;

namespace TurboHTTP.Core.Internal
{
    internal sealed class PluginRegistration
    {
        public IHttpPlugin Plugin { get; }
        public string Name { get; }
        public string Version { get; }
        public PluginCapabilities Capabilities { get; }
        // InterceptorPlacement.Innermost contributions, placed after the configured interceptors.
        public IReadOnlyList<IHttpInterceptor> Interceptors { get; }
        // InterceptorPlacement.Outermost contributions, placed before the configured interceptors (#562).
        public IReadOnlyList<IHttpInterceptor> OutermostInterceptors { get; }
        public PluginLifecycleState State { get; set; }

        public PluginRegistration(
            IHttpPlugin plugin,
            IReadOnlyList<IHttpInterceptor> interceptors,
            IReadOnlyList<IHttpInterceptor> outermostInterceptors,
            PluginLifecycleState state)
        {
            Plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            Name = string.IsNullOrWhiteSpace(plugin.Name) ? plugin.GetType().FullName : plugin.Name;
            Version = plugin.Version ?? string.Empty;
            Capabilities = plugin.Capabilities;
            Interceptors = interceptors ?? Array.Empty<IHttpInterceptor>();
            OutermostInterceptors = outermostInterceptors ?? Array.Empty<IHttpInterceptor>();
            State = state;
        }

        public PluginDescriptor ToDescriptor()
        {
            return new PluginDescriptor(Name, Version, Capabilities, State);
        }
    }
}
