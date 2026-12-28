using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using TurboHTTP.Transport.Http1;

namespace TurboHTTP.Tests.Transport.Http1
{
    /// <summary>
    /// The steps of one <see cref="Http11Exchange"/> in the order <see cref="Http11Dispatcher"/> takes them, for tests
    /// that drive an exchange without a pool or a lease.
    /// </summary>
    internal static class Http11ExchangeRunner
    {
        internal static async Task<ParsedResponseHead> SendAsync(
            Stream stream,
            BufferedStreamReader reader,
            UHttpRequest request,
            Http11ExchangeOptions options,
            RequestContext context,
            Http11RequestWriteState writeState,
            CancellationToken ct)
        {
            var head = await Http11Exchange.SendRequestAsync(stream, reader, request, options, context, writeState, ct)
                .ConfigureAwait(false);
            if (head != null)
                return head;

            Exception waitFailure = null;
            try
            {
                await Http11Exchange.WaitForFirstByteAsync(reader, options, writeState, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                waitFailure = ex;
            }

            return await Http11Exchange.ReadHeadAsync(
                    stream, reader, request, options, context, writeState, waitFailure, ct)
                .ConfigureAwait(false);
        }
    }
}
