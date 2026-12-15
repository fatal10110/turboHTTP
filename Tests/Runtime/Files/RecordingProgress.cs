using System;
using System.Collections.Generic;

namespace TurboHTTP.Tests.Files
{
    /// <summary>
    /// A synchronous <see cref="IProgress{T}"/> that records every report under a lock, in order (#884, #895).
    /// Unlike <see cref="Progress{T}"/> it never posts to a SynchronizationContext or the thread pool, so the
    /// reports of an awaited operation are all visible once it returns.
    /// </summary>
    internal sealed class RecordingProgress<T> : IProgress<T>
    {
        private readonly object _gate = new object();
        private readonly List<T> _reports = new List<T>();

        public void Report(T value)
        {
            lock (_gate)
                _reports.Add(value);
        }

        public T Last
        {
            get
            {
                lock (_gate)
                    return _reports.Count == 0 ? default : _reports[_reports.Count - 1];
            }
        }

        public List<T> Snapshot()
        {
            lock (_gate)
                return new List<T>(_reports);
        }
    }
}
