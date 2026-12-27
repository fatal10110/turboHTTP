using System;
using System.Collections.Generic;

namespace TurboHTTP.Tests.WebSocket
{
    /// <summary>
    /// The Pings, their Pongs and the process freezes of a suspend run (#1132), and whether the run proves
    /// anything (#2002). All times are Stopwatch timestamps. Every member takes the lock: the peer's pump,
    /// the heartbeat thread and the main thread call it.
    /// </summary>
    internal sealed class SuspendPingRecord
    {
        private readonly object _gate = new object();
        private readonly List<(long Ping, long Pong)> _pings = new List<(long Ping, long Pong)>();
        private readonly List<(long Start, long End)> _freezes = new List<(long Start, long End)>();

        /// <summary>Records a Ping the peer received; returns its number, from 1.</summary>
        internal int AddPing(long received)
        {
            lock (_gate)
            {
                _pings.Add((received, 0));
                return _pings.Count;
            }
        }

        /// <summary>Records when the Pong of Ping <paramref name="number"/> was sent.</summary>
        internal void SetPong(int number, long sent)
        {
            lock (_gate)
                _pings[number - 1] = (_pings[number - 1].Ping, sent);
        }

        /// <summary>Records a freeze: the last time before and the first time after it at which a thread ran.</summary>
        internal void AddFreeze(long start, long end)
        {
            lock (_gate)
                _freezes.Add((start, end));
        }

        /// <summary>
        /// The number of freezes, the longest one, and how many of those longer than <paramref name="pongTimeout"/>
        /// started with a Ping outstanding.
        /// </summary>
        internal (int Freezes, int WithPingOutstanding, long Longest) Count(long pongTimeout)
        {
            lock (_gate)
            {
                int outstanding = 0;
                long longest = 0;
                foreach (var freeze in _freezes)
                {
                    long length = freeze.End - freeze.Start;
                    longest = Math.Max(longest, length);
                    // The observer sleeps between two looks, so the process stops a little after Start and runs
                    // again a little before End: a Ping can still be sent after Start, and the overdue Pong be
                    // sent before End. Nothing ran in the middle, so what was outstanding there was at the stop.
                    long middle = freeze.Start + length / 2;
                    if (length > pongTimeout
                        && _pings.Exists(ping => ping.Ping < middle && (ping.Pong == 0 || ping.Pong > middle)))
                        outstanding++;
                }

                return (_freezes.Count, outstanding, longest);
            }
        }

        /// <summary>
        /// Null when a freeze longer than <paramref name="pongTimeout"/> started with a Ping outstanding. Otherwise
        /// why the run is no evidence about the keep-alive on resume.
        /// </summary>
        internal string InconclusiveReason(long pongTimeout)
        {
            var count = Count(pongTimeout);
            if (count.WithPingOutstanding > 0)
                return null;
            string missing = count.Longest <= pongTimeout
                ? "the process never froze for longer than the pong timeout in the background (the OS kept it running)"
                : "no process freeze longer than the pong timeout started with a Ping outstanding";
            return missing + ", so this run shows neither a pass nor a product failure";
        }
    }
}
