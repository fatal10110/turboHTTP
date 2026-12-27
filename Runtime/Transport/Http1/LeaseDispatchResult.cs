namespace TurboHTTP.Transport.Http1
{
    /// <summary>How <see cref="Http11Dispatcher"/> left its lease.</summary>
    internal enum LeaseDispatchResult
    {
        /// <summary>The response reached the handler; its body source owns the lease.</summary>
        ResponseDelivered,

        /// <summary>
        /// A 407 response reached the handler (its body source owns the lease): the proxy did not
        /// accept the credentials the request carried, if any (#829).
        /// </summary>
        ProxyAuthenticationRequiredDelivered,

        /// <summary>A Basic 407 was consumed and its body drained; the lease can be pooled.</summary>
        ProxyChallengeDrained,

        /// <summary>A Basic 407 was consumed but the connection cannot carry another request.</summary>
        ProxyChallengeConnectionUnusable
    }
}
