using System;
using System.Threading;
using DartScape.Client;
using DartScape.Client.Net;

namespace DartScape.Tests
{
    /// <summary>
    /// End-to-end test of the client's own networking code against a live server.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The live probe in <see cref="LiveServerTests"/> reimplements the handshake, so it
    /// proves the server is correct but says nothing about the client. This one drives the
    /// real <see cref="GameClient"/>: the same login, the same ISAAC setup, the same packet
    /// reader thread.
    /// </para>
    /// <para>
    /// That distinction matters. A bug that set <c>NetworkStream.ReadTimeout</c> to zero
    /// killed the connection the instant login succeeded, and the handshake-only probe
    /// could never have seen it: the server logged a successful login and the client was
    /// already dead.
    /// </para>
    /// </remarks>
    public static class ClientConnectionTests
    {
        public static void Run(string address)
        {
            Harness.Section("Client connection");

            string host;
            int port;

            if (!SplitAddress(address, out host, out port))
            {
                Console.WriteLine("  SKIP  could not parse the server address: " + address);
                return;
            }

            Harness.Test("the real client logs in and reaches the connected state", () =>
            {
                var config = new ClientConfig { Host = host, Port = port };
                var world = new ClientWorld();
                var client = new GameClient(config, world);

                try
                {
                    LiveLoginPacing.Wait();
                    client.Connect(host, port, "Probe" + Rng(), "probe-password");

                    // The whole login happens on a background thread; wait for it to land.
                    ConnectionState state = WaitForState(client, TimeSpan.FromSeconds(20));

                    Harness.Equal((int)ConnectionState.Connected, (int)state,
                        "connection state (failure reason: " + (client.LastError ?? "none") + ")");

                    // The reader thread only frames packets now; the UI thread (or this test
                    // loop) has to Pump to decode them into the world.
                    Harness.True(WaitFor(client, () => world.MyIndex >= 0, TimeSpan.FromSeconds(5)),
                        "the server told us our player index");

                    Harness.True(WaitFor(client, () => world.BaseLevel[0] > 0, TimeSpan.FromSeconds(5)),
                        "the skill block arrived");

                    Harness.True(WaitFor(client, () => world.Chat.Count > 0, TimeSpan.FromSeconds(5)),
                        "the welcome message arrived");

                    Harness.True(world.MyX > 0 && world.MyY > 0,
                        "the position arrived (" + world.MyX + "," + world.MyY + ")");

                    // The local player must be a real object in the player list: movement,
                    // rendering and every interaction read it through ClientWorld.Me.
                    Harness.NotNull(world.Me, "the local player object");
                    Harness.True(world.Me.IsLocal, "the local player is marked local");
                    Harness.True(world.Me.Name.Length > 0, "the local player has a name");
                }
                finally
                {
                    client.Disconnect();
                }
            });

            Harness.Test("the client can walk and the server moves it", () =>
            {
                var config = new ClientConfig { Host = host, Port = port };
                var world = new ClientWorld();
                var client = new GameClient(config, world);

                try
                {
                    LiveLoginPacing.Wait();
                    client.Connect(host, port, "Probe" + Rng(), "probe-password");

                    ConnectionState state = WaitForState(client, TimeSpan.FromSeconds(20));
                    Harness.Equal((int)ConnectionState.Connected, (int)state,
                        "connected (reason: " + (client.LastError ?? "none") + ")");

                    Harness.True(WaitFor(client, () => world.Me != null, TimeSpan.FromSeconds(5)), "local player");

                    int startX = world.MyX;
                    int startY = world.MyY;

                    // Ask to walk a few tiles. The server paths and moves; the client sees
                    // the result in the update packets, which is the whole round trip.
                    client.WalkTo(startX + 4, startY);

                    bool moved = WaitFor(client, () => world.MyX != startX || world.MyY != startY,
                        TimeSpan.FromSeconds(10));

                    Harness.True(moved, "the player moved from " + startX + "," + startY +
                        " (now " + world.MyX + "," + world.MyY + ")");
                }
                finally
                {
                    client.Disconnect();
                }
            });

            Harness.Test("the client and the server agree on where the player is", () =>
            {
                // The client walks itself, so the two positions can drift apart without either
                // side noticing. This is the end-to-end check that the reconciliation works:
                // after walking and settling, both sides must name the same tile.
                var config = new ClientConfig { Host = host, Port = port };
                var world = new ClientWorld();
                var client = new GameClient(config, world);

                try
                {
                    LiveLoginPacing.Wait();
                    client.Connect(host, port, "Probe" + Rng(), "probe-password");

                    ConnectionState state = WaitForState(client, TimeSpan.FromSeconds(20));
                    Harness.Equal((int)ConnectionState.Connected, (int)state,
                        "connected (reason: " + (client.LastError ?? "none") + ")");

                    Harness.True(WaitFor(client, () => world.Me != null, TimeSpan.FromSeconds(5)), "local player");

                    client.WalkTo(world.MyX + 4, world.MyY);

                    Harness.True(WaitFor(client, () => world.IsLocalWalking, TimeSpan.FromSeconds(5)),
                        "the client started walking on the click");

                    // The window normally advances the local player every frame; there is no
                    // window here, so the test drives it. Without this the client never finishes
                    // its path and the check below would be meaningless. Pump stands in for the
                    // window tick's packet decode as well.
                    DateTime deadline = DateTime.UtcNow.AddSeconds(15);

                    while (world.IsLocalWalking && DateTime.UtcNow < deadline)
                    {
                        client.Pump();
                        world.AdvanceLocal(DartScape.Core.TimeUtil.MonotonicMs());
                        Thread.Sleep(15);
                    }

                    Harness.False(world.IsLocalWalking, "the client finished walking");

                    // Two ticks of silence is enough for the server to catch up and for the
                    // client to reconcile against its final position. Keep pumping so the
                    // update packets are actually decoded.
                    DateTime settle = DateTime.UtcNow.AddSeconds(3);
                    while (DateTime.UtcNow < settle &&
                           (world.ServerX != world.MyX || world.ServerY != world.MyY))
                    {
                        client.Pump();
                        Thread.Sleep(15);
                    }

                    Harness.True(world.ServerX >= 0, "the server position is known");
                    Harness.Equal(world.ServerX, world.MyX, "x agrees");
                    Harness.Equal(world.ServerY, world.MyY, "y agrees");
                }
                finally
                {
                    client.Disconnect();
                }
            });

            Harness.Test("the client survives an idle connection without dropping it", () =>
            {
                // This is the specific regression: a zero read timeout throws the moment
                // the first blocking read is set up, and a too-short one kills an idle
                // session. Two seconds of silence is enough to catch both.
                var config = new ClientConfig { Host = host, Port = port };
                var world = new ClientWorld();
                var client = new GameClient(config, world);

                try
                {
                    LiveLoginPacing.Wait();
                    client.Connect(host, port, "Probe" + Rng(), "probe-password");

                    ConnectionState state = WaitForState(client, TimeSpan.FromSeconds(20));
                    Harness.Equal((int)ConnectionState.Connected, (int)state, "connected");

                    Thread.Sleep(2000);
                    client.Pump();

                    Harness.Equal((int)ConnectionState.Connected, (int)client.State,
                        "still connected after two seconds of silence");
                }
                finally
                {
                    client.Disconnect();
                }
            });
        }

        private static ConnectionState WaitForState(GameClient client, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                if (client.State == ConnectionState.Connected) return client.State;
                if (client.State == ConnectionState.Failed) return client.State;
                if (client.State == ConnectionState.Disconnected && client.LastError != null) return client.State;

                Thread.Sleep(50);
            }

            return client.State;
        }

        private static bool WaitFor(GameClient client, Func<bool> condition, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                client.Pump();
                if (condition()) return true;
                Thread.Sleep(50);
            }

            client.Pump();
            return condition();
        }

        private static string Rng()
        {
            // A fresh account each run so the probe never collides with real data.
            return (Math.Abs(Environment.TickCount) % 100000).ToString();
        }

        private static bool SplitAddress(string text, out string host, out int port)
        {
            host = null;
            port = 43594;

            if (string.IsNullOrEmpty(text)) return false;

            int colon = text.LastIndexOf(':');
            if (colon > 0)
            {
                host = text.Substring(0, colon);

                int parsed;
                if (int.TryParse(text.Substring(colon + 1), out parsed)) port = parsed;
                return host.Length > 0;
            }

            host = text;
            return true;
        }
    }
}
