using System;
using System.Threading;
using System.Threading.Tasks;

namespace TurboHTTP.Core
{
    /// <summary>
    /// A handler that turns one dispatch into a response task. The first outcome wins: the members declared
    /// here do nothing once the response task has been resolved.
    /// </summary>
    internal interface IDispatchCollector : IHttpHandler
    {
        /// <summary>
        /// The request body held for this dispatch. Storage of <see cref="DispatchCompletion"/>, which writes it
        /// before the dispatch starts and releases it when the dispatch ends; it is here so that the hold
        /// allocates nothing.
        /// </summary>
        UHttpRequestBody HeldRequestBody { get; set; }

        /// <summary>Fails the response task with the classified <paramref name="ex"/>.</summary>
        void Fail(Exception ex);

        /// <summary>Cancels the response task.</summary>
        void Cancel();

        /// <summary>The dispatch ended normally: fails the response task if no response was delivered.</summary>
        void EnsureCompleted();
    }

    /// <summary>
    /// The one place that runs a dispatch into a collector and classifies its failure and cancellation, shared
    /// by <see cref="BufferedDispatchBridge"/> and <see cref="StreamingDispatchBridge"/> (#560).
    /// </summary>
    internal static class DispatchCompletion
    {
        /// <summary>Validates the arguments of a dispatch and tells the transport which response it is for.</summary>
        internal static void Prepare(
            DispatchFunc dispatch,
            UHttpRequest request,
            RequestContext context,
            bool streaming)
        {
            if (dispatch == null)
                throw new ArgumentNullException(nameof(dispatch));
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            if (context == null)
                throw new ArgumentNullException(nameof(context));

            context.SetState(Internal.TransportBehaviorFlags.StreamingResponseRequested, streaming);
        }

        /// <summary>
        /// Starts the dispatch. Its synchronous throw, fault, cancellation or end without a response resolves
        /// <paramref name="collector"/>. The request body is held from before the dispatch starts until its
        /// task has ended: an upload may outlive the response, and the caller may dispose the request as soon
        /// as it has the response or an error (#1686).
        /// </summary>
        internal static void Run<TCollector>(
            DispatchFunc dispatch,
            UHttpRequest request,
            TCollector collector,
            RequestContext context,
            CancellationToken cancellationToken)
            where TCollector : class, IDispatchCollector
        {
            var safeCollector = HandlerCallbackSafetyWrapper.Wrap(collector, context);
            collector.HeldRequestBody = request.HoldContentForDispatch();
            Task dispatchTask;
            try
            {
                dispatchTask = dispatch(request, safeCollector, context, cancellationToken);
            }
            catch (Exception ex)
            {
                ReleaseRequestBody(collector);
                collector.Fail(ex);
                return;
            }

            AttachCompletion(dispatchTask, collector);
        }

        /// <summary>The exception the response task fails with when the dispatch throws or faults.</summary>
        internal static Exception ClassifyFailure(Exception ex, CancellationToken callerToken)
        {
            if (ex is HandlerCallbackException handlerCallback && handlerCallback.InnerException != null)
                ex = handlerCallback.InnerException;

            if (ex is OperationCanceledException)
                return ex;

            if (Internal.CancellationClassification.TryGetCallerCancellation(ex, callerToken, out var canceled))
                return canceled;

            return ex as UHttpException
                ?? new UHttpException(new UHttpError(UHttpErrorType.Unknown, ex?.Message ?? "Dispatch failed.", ex));
        }

        /// <summary>
        /// The exception the response task fails with when the dispatch reports <paramref name="error"/> through
        /// <see cref="IHttpHandler.OnResponseError"/>.
        /// </summary>
        internal static Exception ClassifyReportedError(UHttpException error, CancellationToken callerToken)
        {
            error ??= new UHttpException(
                new UHttpError(
                    UHttpErrorType.Unknown,
                    "IHttpHandler.OnResponseError received a null error."));

            return Internal.CancellationClassification.TryGetCallerCancellation(error, callerToken, out var canceled)
                ? canceled
                : (Exception)error;
        }

        private static void AttachCompletion<TCollector>(Task dispatchTask, TCollector collector)
            where TCollector : class, IDispatchCollector
        {
            if (dispatchTask == null)
            {
                ReleaseRequestBody(collector);
                throw new ArgumentNullException(nameof(dispatchTask));
            }

            // The collector travels as the state object, so the static lambda allocates no closure.
            _ = dispatchTask.ContinueWith(
                static (task, state) => Complete(task, (TCollector)state),
                collector,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        // Before the collector is resolved, so a caller that then disposes the request releases the body itself.
        private static void ReleaseRequestBody<TCollector>(TCollector collector)
            where TCollector : class, IDispatchCollector
        {
            var body = collector.HeldRequestBody;
            collector.HeldRequestBody = null;
            body?.ReleaseDispatchHold();
        }

        private static void Complete<TCollector>(Task task, TCollector collector)
            where TCollector : class, IDispatchCollector
        {
            ReleaseRequestBody(collector);

            if (task.IsFaulted)
            {
                // Read even when the response is already delivered (a late fault), so it is observed.
                collector.Fail(task.Exception.GetBaseException());
                return;
            }

            if (!task.IsCanceled)
            {
                collector.EnsureCompleted();
                return;
            }

            try
            {
                task.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException ex)
                when (!(ex is TaskCanceledException) && ex.GetType() != typeof(OperationCanceledException))
            {
                // A subtype carries information the caller can act on: keep it.
                collector.Fail(ex);
                return;
            }
            catch (OperationCanceledException)
            {
                // Plain cancellation: a canceled response task says the same.
            }

            collector.Cancel();
        }
    }
}
