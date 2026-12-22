using System;
using System.Threading;
using System.Threading.Tasks;
using TurboHTTP.Core;
using UnityEngine;

namespace TurboHTTP.Samples.CustomInterceptor
{
    /// <summary>
    /// Registers <see cref="AttemptRetryInterceptor"/>, an interceptor written with the public API only,
    /// and sends requests that make it retry.
    /// </summary>
    public class CustomInterceptorExample : MonoBehaviour
    {
        private UHttpClient _client;
        private CancellationTokenSource _cts;

        void Start()
        {
            var options = new UHttpClientOptions { BaseUrl = "https://httpbin.org" };
            options.Interceptors.Add(new AttemptRetryInterceptor(
                maxAttempts: 3,
                attemptTimeout: TimeSpan.FromSeconds(3),
                baseDelay: TimeSpan.FromSeconds(0.5),
                maxDelay: TimeSpan.FromSeconds(5)));

            _client = new UHttpClient(options);
            _cts = new CancellationTokenSource();

            RunExamples();
        }

        // async void is only the Unity entry point: everything that can throw is caught here.
        async void RunExamples()
        {
            try
            {
                await Example1_RetryableStatus();
                await Example2_AttemptTimeout();
            }
            catch (UHttpException ex)
            {
                Debug.LogError($"Request failed: {ex.HttpError.Type} - {ex.Message}");
            }
            catch (OperationCanceledException)
            {
                // Destroyed while a request was in flight.
            }
            finally
            {
                // The entry point owns disposal, so no continuation can touch a disposed client.
                _cts?.Dispose();
                _cts = null;
                _client?.Dispose();
                _client = null;
            }
        }

        async Task Example1_RetryableStatus()
        {
            Debug.Log("=== Example 1: Retryable status ===");

            // Every attempt gets a 503: two are retried, the third is handed to the caller.
            using var response = await _client.Get("/status/503").SendBufferedAsync(_cts.Token);
            Debug.Log($"Final status: {response.StatusCode}, Time: {response.ElapsedTime.TotalMilliseconds:F0}ms");
        }

        async Task Example2_AttemptTimeout()
        {
            Debug.Log("=== Example 2: Attempt timeout ===");

            try
            {
                // The answer takes 10 seconds, each attempt may take 3: every attempt times out.
                using var response = await _client.Get("/delay/10").SendBufferedAsync(_cts.Token);
                Debug.Log($"Slow endpoint: {response.StatusCode}");
            }
            catch (UHttpException ex)
            {
                Debug.Log($"Slow endpoint: {ex.HttpError.Type} after all attempts");
            }
        }

        void OnDestroy()
        {
            _cts?.Cancel();
        }
    }
}
