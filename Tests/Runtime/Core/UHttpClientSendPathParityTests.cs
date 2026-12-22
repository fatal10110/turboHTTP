using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;

namespace TurboHTTP.Tests.Core
{
    /// <summary>
    /// #560: a buffered and a streaming send report the same failure the same way: exception type, error
    /// type, message, cancellation token and cause, and the request context is cleared.
    /// </summary>
    [TestFixture]
    public class UHttpClientSendPathParityTests
    {
        public enum Failure
        {
            ThrowsUHttp,
            ThrowsOther,
            FaultsUHttp,
            FaultsOther,
            ReportsError,
            ReportsNullError,
            ReportsWrappedCancelAfterCallerCancel,
            FaultsWrappedCancelAfterCallerCancel,
            FaultsWrappedCancelWithoutCallerCancel,
            CanceledTask,
            ThrowsPlainCancel,
            FaultsCancelSubtype,
            CompletesWithoutResponse,
            ReturnsNullTask,
        }

        [TestCase(Failure.ThrowsUHttp, typeof(UHttpException), UHttpErrorType.NetworkError)]
        [TestCase(Failure.ThrowsOther, typeof(UHttpException), UHttpErrorType.Unknown)]
        [TestCase(Failure.FaultsUHttp, typeof(UHttpException), UHttpErrorType.NetworkError)]
        [TestCase(Failure.FaultsOther, typeof(UHttpException), UHttpErrorType.Unknown)]
        [TestCase(Failure.ReportsError, typeof(UHttpException), UHttpErrorType.NetworkError)]
        [TestCase(Failure.ReportsNullError, typeof(UHttpException), UHttpErrorType.Unknown)]
        [TestCase(Failure.ReportsWrappedCancelAfterCallerCancel, typeof(OperationCanceledException), null)]
        [TestCase(Failure.FaultsWrappedCancelAfterCallerCancel, typeof(OperationCanceledException), null)]
        [TestCase(Failure.FaultsWrappedCancelWithoutCallerCancel, typeof(UHttpException), UHttpErrorType.Timeout)]
        [TestCase(Failure.CanceledTask, typeof(TaskCanceledException), null)]
        [TestCase(Failure.ThrowsPlainCancel, typeof(OperationCanceledException), null)]
        [TestCase(Failure.FaultsCancelSubtype, typeof(QueuedCancellation), null)]
        [TestCase(Failure.CompletesWithoutResponse, typeof(UHttpException), UHttpErrorType.Unknown)]
        [TestCase(Failure.ReturnsNullTask, typeof(UHttpException), UHttpErrorType.Unknown)]
        public void Send_SameFailure_IsReportedTheSameWay(
            Failure failure,
            Type exceptionType,
            UHttpErrorType? errorType)
        {
            AssertAsync.Run(async () =>
            {
                var buffered = await SendAsync(failure, streaming: false);
                var streaming = await SendAsync(failure, streaming: true);

                Assert.AreEqual(exceptionType, buffered.Error.GetType());
                Assert.AreEqual(errorType, (buffered.Error as UHttpException)?.HttpError.Type);
                Assert.IsTrue(buffered.ContextCleared, "a failed send clears its context");
                Assert.AreEqual(Describe(buffered), Describe(streaming));
            });
        }

        private static string Describe(Outcome outcome)
        {
            var http = outcome.Error as UHttpException;
            var canceled = outcome.Error as OperationCanceledException;
            var cause = http != null ? http.HttpError.InnerException : outcome.Error.InnerException;
            return string.Join("\n", new[]
            {
                "type: " + outcome.Error.GetType(),
                "error type: " + http?.HttpError.Type,
                "message: " + outcome.Error.Message,
                "caller's token: " + (canceled != null && canceled.CancellationToken == outcome.CallerToken),
                "cause: " + cause?.GetType(),
                "context cleared: " + outcome.ContextCleared,
            });
        }

        private static async Task<Outcome> SendAsync(Failure failure, bool streaming)
        {
            using var cts = new CancellationTokenSource();
            var interceptor = new FailingInterceptor(failure, cts);
            var options = new UHttpClientOptions { Transport = new UnreachableTransport(), FollowRedirects = false };
            options.Interceptors.Add(interceptor);
            using var client = new UHttpClient(options);
            var request = new UHttpRequest(HttpMethod.GET, new Uri("https://example.test/parity"));

            Exception error = null;
            try
            {
                if (streaming)
                    (await client.SendStreamingAsync(request, cts.Token)).Dispose();
                else
                    (await client.SendBufferedAsync(request, cts.Token)).Dispose();
            }
            catch (Exception ex)
            {
                error = ex;
            }

            Assert.IsNotNull(error, "the send must fail");
            return new Outcome
            {
                Error = error,
                CallerToken = cts.Token,
                ContextCleared = interceptor.Context.Timeline.Count == 0 && interceptor.Context.State.Count == 0,
            };
        }

        private sealed class Outcome
        {
            public Exception Error;
            public CancellationToken CallerToken;
            public bool ContextCleared;
        }

        private sealed class FailingInterceptor : IHttpInterceptor
        {
            private readonly Failure _failure;
            private readonly CancellationTokenSource _caller;

            public FailingInterceptor(Failure failure, CancellationTokenSource caller)
            {
                _failure = failure;
                _caller = caller;
            }

            public RequestContext Context { get; private set; }

            public DispatchFunc Wrap(DispatchFunc next)
            {
                return (request, handler, context, cancellationToken) =>
                {
                    Context = context;
                    handler.OnRequestStart(request, context);
                    return Fail(handler, context);
                };
            }

            private Task Fail(IHttpHandler handler, RequestContext context)
            {
                switch (_failure)
                {
                    case Failure.ThrowsUHttp:
                        throw NetworkError();
                    case Failure.ThrowsOther:
                        throw new FormatException("bad");
                    case Failure.FaultsUHttp:
                        return Task.FromException(NetworkError());
                    case Failure.FaultsOther:
                        return Task.FromException(new FormatException("bad"));
                    case Failure.ReportsError:
                        handler.OnResponseError(NetworkError(), context);
                        return Task.CompletedTask;
                    case Failure.ReportsNullError:
                        handler.OnResponseError(null, context);
                        return Task.CompletedTask;
                    case Failure.ReportsWrappedCancelAfterCallerCancel:
                        _caller.Cancel();
                        handler.OnResponseError(WrappedCancel(), context);
                        return Task.CompletedTask;
                    case Failure.FaultsWrappedCancelAfterCallerCancel:
                        _caller.Cancel();
                        return Task.FromException(WrappedCancel());
                    case Failure.FaultsWrappedCancelWithoutCallerCancel:
                        return Task.FromException(WrappedCancel());
                    case Failure.CanceledTask:
                        _caller.Cancel();
                        return Task.FromCanceled(_caller.Token);
                    case Failure.ThrowsPlainCancel:
                        throw new OperationCanceledException("stopped");
                    case Failure.FaultsCancelSubtype:
                        return FaultAsync(new QueuedCancellation());
                    case Failure.CompletesWithoutResponse:
                        return Task.CompletedTask;
                    default:
                        return null;
                }
            }

            // An async method that ends with an OperationCanceledException is a canceled task that keeps it.
            private static async Task FaultAsync(Exception ex)
            {
                await Task.Yield();
                throw ex;
            }

            private static UHttpException NetworkError() =>
                new UHttpException(new UHttpError(UHttpErrorType.NetworkError, "boom"));

            private static UHttpException WrappedCancel() =>
                new UHttpException(new UHttpError(
                    UHttpErrorType.Timeout, "A task was canceled.", new TaskCanceledException()));
        }

        private sealed class QueuedCancellation : OperationCanceledException
        {
            public QueuedCancellation()
                : base("queued")
            {
            }
        }

        private sealed class UnreachableTransport : IHttpTransport
        {
            public Task DispatchAsync(
                UHttpRequest request,
                IHttpHandler handler,
                RequestContext context,
                CancellationToken cancellationToken = default)
            {
                throw new InvalidOperationException("The interceptor must answer first.");
            }

            public void Dispose()
            {
            }
        }
    }
}
