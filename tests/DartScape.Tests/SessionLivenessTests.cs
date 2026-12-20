using System;
using System.IO;
using System.Net.Sockets;
using DartScape.Client.Net;
using DartScape.Core.Protocol;
using DartScape.Game;
using DartScape.Server.Net;

namespace DartScape.Tests
{
    /// <summary>
    /// Pins down the idle-disconnect regression without needing a live server.
    /// </summary>
    /// <remarks>
    /// The old failure needed a real socket to reproduce: a 30-second receive timeout
    /// escaped ReadLoop and closed an otherwise healthy session. The decision is now a
    /// pure function on both sides, so the timing and the opcode can be checked directly.
    /// </remarks>
    public static class SessionLivenessTests
    {
        public static void Run()
        {
            Harness.Section("Session liveness");

            Harness.Test("the client heartbeats with the zero-length activity opcode", () =>
            {
                Harness.Equal(Protocol.InActivity, GameClient.KeepAliveOpcode, "opcode");
                Harness.Equal(0, GameClient.KeepAliveOpcode, "the 317 activity opcode");
                Harness.Equal(0, Protocol.InboundSizes[GameClient.KeepAliveOpcode], "empty payload");
                Harness.True(GameClient.KeepAliveOpcode != Protocol.InIdle,
                    "InIdle means the player is away, not connected");
                Harness.True(GameClient.KeepAliveOpcode != Protocol.InFocusChange,
                    "a focus change is not a heartbeat");
            });

            Harness.Test("the server deadline leaves room for several missed heartbeats", () =>
            {
                Harness.Equal(ServerConfig.DefaultIdleTimeoutMs, new ServerConfig().IdleTimeoutMs,
                    "compiled default");
                Harness.True(ServerConfig.DefaultIdleTimeoutMs > GameClient.KeepAliveIntervalMs * 3,
                    "three keep-alives fit inside the default deadline");
                Harness.True(ServerConfig.MinIdleTimeoutMs > GameClient.KeepAliveIntervalMs * 2,
                    "even the clamped minimum outlives two keep-alives");
            });

            Harness.Test("any outbound packet resets the keep-alive timer", () =>
            {
                int interval = GameClient.KeepAliveIntervalMs;
                Harness.False(GameClient.ShouldSendKeepAlive(1000, 1000 + interval - 1, interval),
                    "just before the interval");
                Harness.True(GameClient.ShouldSendKeepAlive(1000, 1000 + interval, interval),
                    "exactly at the interval");
                Harness.True(GameClient.ShouldSendKeepAlive(1000, 1000 + interval * 5, interval),
                    "long after the interval");
                Harness.False(GameClient.ShouldSendKeepAlive(1000, 999, interval),
                    "a fresh send suppresses the heartbeat");
                Harness.False(GameClient.ShouldSendKeepAlive(1000, 50000, 0),
                    "a non-positive interval disables it");
            });

            Harness.Test("a bounded silence is not a disconnect", () =>
            {
                Harness.False(SessionLiveness.ShouldClose(1000, 1000 + 59999, 60000), "just short");
                Harness.True(SessionLiveness.ShouldClose(1000, 1000 + 60000, 60000),
                    "exactly at the deadline");
                Harness.False(SessionLiveness.ShouldClose(1000, 1000 + 600000, 0),
                    "a non-positive timeout disables the check");
            });

            Harness.Test("each keep-alive pushes the idle deadline out", () =>
            {
                int timeout = 60000;
                long last = 0;

                for (int i = 1; i <= 12; i++)
                {
                    long now = i * GameClient.KeepAliveIntervalMs;
                    Harness.False(SessionLiveness.ShouldClose(last, now, timeout),
                        "still alive at " + now + " ms");
                    last = now;
                }

                Harness.True(SessionLiveness.ShouldClose(last, last + timeout, timeout),
                    "a real gap after the last packet still closes");
            });

            Harness.Test("only a socket timeout counts as silence", () =>
            {
                Harness.True(SessionLiveness.IsReadTimeout(new IOException("timed out",
                    new SocketException((int)SocketError.TimedOut))), "wrapped timeout");
                Harness.True(SessionLiveness.IsReadTimeout(
                    new SocketException((int)SocketError.TimedOut)), "direct timeout");

                Harness.False(SessionLiveness.IsReadTimeout(new IOException("reset",
                    new SocketException((int)SocketError.ConnectionReset))),
                    "a reset is a real disconnect");
                Harness.False(SessionLiveness.IsReadTimeout(new IOException("closed")),
                    "a plain I/O failure is not silence");
                Harness.False(SessionLiveness.IsReadTimeout(null), "null");
            });

            Harness.Test("receiving a keep-alive refreshes LastActivityUtc", () =>
            {
                var player = new Player { LastActivityUtc = DateTime.UtcNow.AddMinutes(-10) };
                DateTime before = player.LastActivityUtc;
                DateTime now = DateTime.UtcNow;

                SessionLiveness.RecordActivity(player, now);

                Harness.True(player.LastActivityUtc == now, "timestamp advanced");
                Harness.True(player.LastActivityUtc > before, "the player is no longer idle");
            });

            Harness.Test("a stale idleTimeoutMs in config.ini is clamped", () =>
            {
                string directory = Path.Combine(Path.GetTempPath(),
                    "dartscape-idle-" + Guid.NewGuid().ToString("N"));

                try
                {
                    Directory.CreateDirectory(directory);
                    File.WriteAllText(Path.Combine(directory, "config.ini"),
                        "[server]\nidleTimeoutMs = 30000\n");

                    ServerConfig config = ServerConfig.Load(directory);
                    Harness.Equal(ServerConfig.MinIdleTimeoutMs, config.IdleTimeoutMs,
                        "an old 30-second config cannot kick a live client");
                }
                finally
                {
                    try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                    catch (Exception) { }
                }
            });
        }
    }
}
