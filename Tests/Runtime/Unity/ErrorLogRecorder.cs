using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// Records the Error, Exception and Assert log messages raised on any thread while it is alive
    /// (<see cref="Application.logMessageReceivedThreaded"/>), for tests that assert "no error was logged".
    /// Unlike <c>LogAssert.NoUnexpectedReceived</c> it ignores Log and Warning messages, so an unrelated
    /// line such as the device runner's heartbeat (Tools~/unity/run-device-tests.sh) cannot fail the test
    /// (#1306). LogAssert keeps failing a test on an unexpected error as before.
    /// </summary>
    internal sealed class ErrorLogRecorder : IDisposable
    {
        private readonly object _gate = new object();
        private readonly List<string> _errors = new List<string>();
        private int _observed;
        private bool _disposed;

        public ErrorLogRecorder()
        {
            Application.logMessageReceivedThreaded += OnLog;
        }

        /// <summary>Every message seen while subscribed, of any type.</summary>
        public int ObservedCount
        {
            get
            {
                lock (_gate)
                    return _observed;
            }
        }

        /// <summary>A copy of the recorded Error/Exception/Assert messages, in arrival order.</summary>
        public List<string> Errors
        {
            get
            {
                lock (_gate)
                    return new List<string>(_errors);
            }
        }

        public void AssertNone(string because)
        {
            var errors = Errors;
            Assert.IsEmpty(errors, because + ": " + string.Join(" | ", errors));
        }

        internal void OnLog(string condition, string stackTrace, LogType type)
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _observed++;
                if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
                    _errors.Add(type + ": " + condition);
            }
        }

        public void Dispose()
        {
            Application.logMessageReceivedThreaded -= OnLog;
            lock (_gate)
                _disposed = true;
        }
    }
}
