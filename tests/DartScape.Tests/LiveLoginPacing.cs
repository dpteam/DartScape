using System;
using System.Threading;

namespace DartScape.Tests
{
    /// <summary>
    /// Spaces live login probes beyond the server's default per-address login throttle
    /// (1500 ms) so the optional live suite does not trip the feature it is testing.
    /// </summary>
    /// <remarks>
    /// The live tests connect several times in a row from 127.0.0.1. With throttling now
    /// implemented, the second probe inside the window would be refused with LoginLimit
    /// (9) and reported as a failure. Waiting here keeps the suite honest without asking
    /// the server to special-case loopback.
    /// </remarks>
    public static class LiveLoginPacing
    {
        // Twice the default throttle (1500 ms) leaves room for scheduling jitter between
        // Wait returning and the server reading the preamble.
        private const int DefaultThrottleMs = 3000;
        private static readonly object Sync = new object();
        private static long _nextAllowedMs = 0;

        public static void Wait()
        {
            int delay;

            lock (Sync)
            {
                long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                long wait = _nextAllowedMs - now;
                delay = wait > 0 ? (int)wait : 0;
                _nextAllowedMs = now + delay + DefaultThrottleMs + 100;
            }

            if (delay > 0) Thread.Sleep(delay);
        }
    }
}
