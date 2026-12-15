using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using TurboHTTP.Core;
using TurboHTTP.Testing;
using TurboHTTP.Tests.Mobile;
using TurboHTTP.Unity;
using TurboHTTP.Unity.Mobile;
using UnityEngine;
using UnityEngine.TestTools;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Faults reach the caller of <see cref="CoroutineWrapper.SendCoroutine"/>: an exception thrown by
    /// onSuccess is logged and not routed to onError (#955), and a background expiry of an unqueued
    /// request reaches onError instead of vanishing as a cancellation (#985).
    /// </summary>
    public class CoroutineWrapperCallbackFaultTests
    {
        [UnityTest]
        public IEnumerator SendCoroutine_ThrowingOnSuccess_IsLoggedAndNotRoutedToOnError()
        {
            var transport = new MockTransport(HttpStatusCode.OK, body: Encoding.UTF8.GetBytes("ok"));
            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = transport,
                DisposeTransport = true
            });

            var successCalls = 0;
            Exception error = null;
            LogAssert.Expect(LogType.Exception, new Regex("onSuccess callback fault 955"));

            yield return client
                .Get("https://example.test/success-throws")
                .SendCoroutine(
                    onSuccess: response =>
                    {
                        successCalls++;
                        response.Dispose();
                        throw new InvalidOperationException("onSuccess callback fault 955");
                    },
                    onError: ex => error = ex);

            Assert.AreEqual(1, successCalls);
            Assert.IsNull(error, "A callback fault is not a request failure and must not reach onError.");
        }

        [UnityTest]
        public IEnumerator SendCoroutine_BackgroundExpiryOfUnqueuedRequest_InvokesOnError()
        {
            var interceptor = new BackgroundNetworkingInterceptor(new BackgroundNetworkingPolicy
            {
                Enable = true,
                QueueOnAppPause = false
            }, new BackgroundExpiryUnqueuedFaultTests.ExpiredScopeBridge());

            using var client = new UHttpClient(new UHttpClientOptions
            {
                Transport = new MockTransport(
                    (request, context, ct) => new ValueTask<UHttpResponse>(
                        Task.FromException<UHttpResponse>(new OperationCanceledException(ct))),
                    preferValueTaskHandler: true),
                DisposeTransport = true,
                Interceptors = new List<IHttpInterceptor> { interceptor }
            });

            var successCalled = false;
            Exception error = null;

            yield return client
                .Get("https://example.test/background-expired")
                .SendCoroutine(
                    onSuccess: response =>
                    {
                        successCalled = true;
                        response.Dispose();
                    },
                    onError: ex => error = ex);

            Assert.IsFalse(successCalled);
            Assert.IsInstanceOf<UHttpException>(error);
            var failure = (UHttpException)error;
            Assert.AreEqual(UHttpErrorType.Cancelled, failure.HttpError.Type);
            Assert.IsInstanceOf<OperationCanceledException>(failure.InnerException);
        }
    }
}
