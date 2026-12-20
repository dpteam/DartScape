using System;
using System.Collections.Generic;
using DartScape.Client;
using DartScape.Client.Net;
using DartScape.Core.Protocol;
using DartScape.Game;
using DartScape.Server.Net;

namespace DartScape.Tests
{
    /// <summary>
    /// Round-trip tests for the server encoder and the client decoder.
    /// </summary>
    /// <remarks>
    /// The update protocol is a bit stream with no self-description, so testing each side
    /// against hand-written expected bytes only proves the test author made the same
    /// mistake twice. These tests encode with the real server and decode with the real
    /// client, then assert what the player would actually see: the tile they stand on,
    /// the amount in their inventory, the combat level above another player's head, and
    /// which entities are still tracked after one leaves the middle of the view.
    /// </remarks>
    public static class ProtocolTests
    {
        public static void Run()
        {
            Harness.Section("Update protocol");

            PositionAndContainerTests();
            AppearanceTests();
            EntityListTests();
            GroundItemTests();
            TickFlagTests();
            PendingCancelTests();
        }

        private sealed class CaptureEndpoint : IPlayerEndpoint
        {
            public readonly List<KeyValuePair<int, byte[]>> Packets = new List<KeyValuePair<int, byte[]>>();

            public void Send(int opcode, Action<PacketBuffer> writer)
            {
                var buffer = new PacketBuffer(128);
                if (writer != null) writer(buffer);
                Packets.Add(new KeyValuePair<int, byte[]>(opcode, buffer.ToArray()));
            }

            public void SendMessage(string text) { }
            public void Disconnect(string reason) { }

            public byte[] Last(int opcode)
            {
                for (int i = Packets.Count - 1; i >= 0; i--)
                {
                    if (Packets[i].Key == opcode) return Packets[i].Value;
                }

                throw new InvalidOperationException("no packet with opcode " + opcode + " was sent");
            }
        }

        private static Player AddViewer(World world, CaptureEndpoint endpoint)
        {
            return AddPlayer(world, endpoint, "Viewer");
        }

        private static Player AddPlayer(World world, CaptureEndpoint endpoint, string name)
        {
            var player = new Player
            {
                Name = name,
                NameKey = name.ToLowerInvariant(),
                Endpoint = endpoint
            };

            world.AddPlayer(player);
            player.RestoreStats();
            player.RegionLoaded = true;
            player.AppearanceDirty = false;
            return player;
        }

        private static ClientWorld NewClient(int myIndex, int x, int y, int plane)
        {
            var client = new ClientWorld();
            var me = new ClientPlayer { Index = myIndex, Name = "Viewer", IsLocal = true };
            client.Players[myIndex] = me;
            client.MyIndex = myIndex;
            client.ForceLocalPosition(x, y, plane);
            return client;
        }

        private static void DecodePlayer(ClientWorld client, byte[] packet)
        {
            PacketDecoder.Handle(client, Protocol.OutPlayerUpdate, new PacketBuffer(packet));
        }

        private static void DecodeNpc(ClientWorld client, byte[] packet)
        {
            PacketDecoder.Handle(client, Protocol.OutNpcUpdate, new PacketBuffer(packet));
        }

        private static void PositionAndContainerTests()
        {
            Harness.Test("a type-3 teleport carries the full 14-bit world coordinate", () =>
            {
                var world = new World(new ServerConfig());
                var endpoint = new CaptureEndpoint();
                Player player = AddViewer(world, endpoint);

                player.Position = new Position(3222, 3218, 2);
                player.LastPosition = player.Position;
                player.Teleported = true;

                UpdateEncoder.SendUpdates(world);
                byte[] packet = endpoint.Last(Protocol.OutPlayerUpdate);

                PacketDecoder.Reset();
                var client = new ClientWorld();
                client.ForceLocalPosition(100, 200, 0);

                DecodePlayer(client, packet);

                Harness.Equal(3222, client.MyX, "x survived the round trip");
                Harness.Equal(3218, client.MyY, "y survived the round trip");
                Harness.Equal(2, client.MyPlane, "plane");
                Harness.Equal(3222, client.ServerX, "shadow x");
                Harness.Equal(3218, client.ServerY, "shadow y");
            });

            Harness.Test("container amounts at and above the 255 marker round-trip", () =>
            {
                var world = new World(new ServerConfig());
                var endpoint = new CaptureEndpoint();
                var player = new Player { Name = "Dart", NameKey = "dart", Endpoint = endpoint };

                player.Inventory.Set(0, 995, 100000);
                player.Inventory.Set(3, 526, 254);
                player.Inventory.Set(4, 314, 255);
                player.Inventory.Set(5, 1511, 42);

                world.SendInventory(player);
                byte[] packet = endpoint.Last(Protocol.OutUpdateItem);

                PacketDecoder.Reset();
                var client = new ClientWorld();
                PacketDecoder.Handle(client, Protocol.OutUpdateItem, new PacketBuffer(packet));

                Harness.Equal(995, client.Inventory[0].Id, "slot 0 id");
                Harness.Equal(100000, client.Inventory[0].Amount, "slot 0 amount");
                Harness.Equal(526, client.Inventory[3].Id, "slot 3 id");
                Harness.Equal(254, client.Inventory[3].Amount, "slot 3 amount below the marker");
                Harness.Equal(255, client.Inventory[4].Amount, "slot 4 amount exactly 255");
                Harness.Equal(42, client.Inventory[5].Amount, "slot 5 amount");
            });
        }

        private static void AppearanceTests()
        {
            Harness.Test("the appearance block's combat level is not the weapon id", () =>
            {
                var world = new World(new ServerConfig());
                var endpoint = new CaptureEndpoint();
                Player player = AddViewer(world, endpoint);

                player.AppearanceDirty = true;
                player.EquipmentVisual[3] = new ItemStack(1279, 1);

                UpdateEncoder.SendUpdates(world);
                byte[] packet = endpoint.Last(Protocol.OutPlayerUpdate);

                PacketDecoder.Reset();
                ClientWorld client = NewClient(player.Index, player.Position.X, player.Position.Y, player.Position.Plane);
                DecodePlayer(client, packet);

                Harness.True(client.Me.AppearanceReceived, "appearance applied");
                Harness.Equal(player.CombatLevel, client.Me.CombatLevel, "combat level");
                Harness.Equal(1279, client.Me.EquipmentIds[3], "weapon equipment visual");
            });
        }

        private static void EntityListTests()
        {
            Harness.Test("a player list shrinks by truncating before appending new entries", () =>
            {
                var world = new World(new ServerConfig());
                var endpoint = new CaptureEndpoint();
                Player viewer = AddViewer(world, endpoint);
                int baseX = viewer.Position.X;
                int baseY = viewer.Position.Y;

                Player a = AddPlayer(world, new CaptureEndpoint(), "Alpha");
                a.RegionLoaded = false;
                a.Position = new Position(baseX + 1, baseY, 0);

                Player b = AddPlayer(world, new CaptureEndpoint(), "Bravo");
                b.RegionLoaded = false;
                b.Position = new Position(baseX + 2, baseY, 0);

                Player c = AddPlayer(world, new CaptureEndpoint(), "Charlie");
                c.RegionLoaded = false;
                c.Position = new Position(baseX + 3, baseY, 0);

                PacketDecoder.Reset();
                ClientWorld client = NewClient(viewer.Index, baseX, baseY, 0);

                UpdateEncoder.SendUpdates(world);
                DecodePlayer(client, endpoint.Last(Protocol.OutPlayerUpdate));

                Harness.NotNull(client.Players[a.Index], "first player added");
                Harness.NotNull(client.Players[b.Index], "second player added");
                Harness.NotNull(client.Players[c.Index], "third player added");

                // Remove the middle player: the server resyncs with count 0 and re-adds
                // the survivors as new. The client must drop its old list first.
                b.Position = new Position(baseX + 30, baseY, 0);
                UpdateEncoder.SendUpdates(world);
                DecodePlayer(client, endpoint.Last(Protocol.OutPlayerUpdate));

                Harness.NotNull(client.Players[a.Index], "survivor a");
                Harness.Null(client.Players[b.Index], "removed player is gone");
                Harness.NotNull(client.Players[c.Index], "survivor c");

                // A movement bit intended for c must land on c, proving the local list
                // is [a, c] rather than a stale [a, b, c, a, c].
                c.Position = new Position(c.Position.X + 1, c.Position.Y, 0);
                c.StepsThisTick = 1;
                c.FirstStepDirection = 2;

                UpdateEncoder.SendUpdates(world);
                DecodePlayer(client, endpoint.Last(Protocol.OutPlayerUpdate));

                Harness.Equal(c.Position.X, client.Players[c.Index].X, "c moved east");
                Harness.Null(client.Players[b.Index], "b did not come back");

                // Tail removal uses a non-zero count; the client must truncate to it.
                c.Position = new Position(baseX + 30, c.Position.Y, 0);
                c.StepsThisTick = 0;
                c.FirstStepDirection = -1;

                UpdateEncoder.SendUpdates(world);
                DecodePlayer(client, endpoint.Last(Protocol.OutPlayerUpdate));

                Harness.NotNull(client.Players[a.Index], "a remains");
                Harness.Null(client.Players[c.Index], "tail player dropped");
            });

            Harness.Test("an NPC list shrinks by truncating before appending new entries", () =>
            {
                var world = new World(new ServerConfig());
                var endpoint = new CaptureEndpoint();
                Player viewer = AddViewer(world, endpoint);
                int baseX = viewer.Position.X;
                int baseY = viewer.Position.Y;

                Npc a = MakeNpc(1, baseX + 1, baseY);
                Npc b = MakeNpc(2, baseX + 2, baseY);
                Npc c = MakeNpc(3, baseX + 3, baseY);
                world.Npcs[a.Index] = a;
                world.Npcs[b.Index] = b;
                world.Npcs[c.Index] = c;

                PacketDecoder.Reset();
                ClientWorld client = NewClient(viewer.Index, baseX, baseY, 0);

                UpdateEncoder.SendUpdates(world);
                DecodeNpc(client, endpoint.Last(Protocol.OutNpcUpdate));

                Harness.NotNull(client.Npcs[a.Index], "first NPC added");
                Harness.NotNull(client.Npcs[b.Index], "second NPC added");
                Harness.NotNull(client.Npcs[c.Index], "third NPC added");

                // Remove the middle NPC: resync sends count 0 and re-adds a and c.
                b.Position = new Position(baseX + 30, baseY, 0);
                UpdateEncoder.SendUpdates(world);
                DecodeNpc(client, endpoint.Last(Protocol.OutNpcUpdate));

                Harness.NotNull(client.Npcs[a.Index], "survivor a");
                Harness.Null(client.Npcs[b.Index], "removed NPC is gone");
                Harness.NotNull(client.Npcs[c.Index], "survivor c");

                // The move belongs to c, which only works if the list was truncated.
                c.Position = new Position(c.Position.X + 1, c.Position.Y, 0);
                c.MovedThisTick = true;
                c.FirstStepDirection = 2;

                UpdateEncoder.SendUpdates(world);
                DecodeNpc(client, endpoint.Last(Protocol.OutNpcUpdate));

                Harness.Equal(c.Position.X, client.Npcs[c.Index].X, "c moved east");
                Harness.Null(client.Npcs[b.Index], "b did not come back");

                // Tail removal leaves count 2; the client must still drop the stale tail.
                c.Position = new Position(baseX + 30, c.Position.Y, 0);
                c.MovedThisTick = false;
                c.FirstStepDirection = -1;

                UpdateEncoder.SendUpdates(world);
                DecodeNpc(client, endpoint.Last(Protocol.OutNpcUpdate));

                Harness.NotNull(client.Npcs[a.Index], "a remains");
                Harness.Null(client.Npcs[c.Index], "tail NPC dropped");
            });
        }

        private static Npc MakeNpc(int index, int x, int y)
        {
            return new Npc
            {
                Index = index,
                Position = new Position(x, y, 0),
                DefinitionId = 10 + index,
                DisplayedDefinitionId = 10 + index,
                Hitpoints = 10,
                MaxHitpoints = 10
            };
        }

        private static void GroundItemTests()
        {
            Harness.Test("a ground item spawns relative to the server position, not the prediction", () =>
            {
                var world = new World(new ServerConfig());
                var endpoint = new CaptureEndpoint();
                Player player = AddViewer(world, endpoint);

                Position drop = new Position(player.Position.X + 3, player.Position.Y + 1, player.Position.Plane);
                world.AddGroundItem(995, 1, drop);
                byte[] packet = endpoint.Last(Protocol.OutGroundItemAdd);

                PacketDecoder.Reset();
                var client = new ClientWorld();
                client.ForceLocalPosition(player.Position.X, player.Position.Y, player.Position.Plane);

                // Simulate local prediction leading the server by two tiles.
                client.MyX = player.Position.X + 2;
                client.MyY = player.Position.Y + 2;

                PacketDecoder.Handle(client, Protocol.OutGroundItemAdd, new PacketBuffer(packet));

                Harness.Equal(1, client.GroundItems.Count, "one ground item");
                Harness.Equal(drop.X, client.GroundItems[0].X, "x");
                Harness.Equal(drop.Y, client.GroundItems[0].Y, "y");
                Harness.Equal(drop.Plane, client.GroundItems[0].Plane, "plane");
            });

            Harness.Test("a ground item removal matches the plane as well as the tile", () =>
            {
                PacketDecoder.Reset();
                var client = new ClientWorld();
                client.ForceLocalPosition(3222, 3218, 0);

                var otherPlane = new ClientGroundItem { ItemId = 995, Amount = 1, X = 3223, Y = 3218, Plane = 1 };
                client.GroundItems.Add(otherPlane);

                int localX = 3223 - (3222 - 8);
                int localY = 3218 - (3218 - 8);
                PacketDecoder.Handle(client, Protocol.OutGroundItemRemove, RemovePacket(995, localX, localY));

                Harness.Equal(1, client.GroundItems.Count, "other-plane item was not removed");

                var here = new ClientGroundItem { ItemId = 995, Amount = 1, X = 3223, Y = 3218, Plane = 0 };
                client.GroundItems.Add(here);
                PacketDecoder.Handle(client, Protocol.OutGroundItemRemove, RemovePacket(995, localX, localY));

                Harness.Equal(1, client.GroundItems.Count, "one item left");
                Harness.True(client.GroundItems[0] == otherPlane, "the local-plane item was removed");
            });
        }

        private static PacketBuffer RemovePacket(int itemId, int localX, int localY)
        {
            var packet = new PacketBuffer(16);
            packet.WriteByteC(0);
            packet.WriteShortA(itemId);
            packet.WriteShortLE(localX);
            packet.WriteShortLE(localY);
            return packet;
        }

        private static void TickFlagTests()
        {
            Harness.Test("flags set by queued input reach the sender and clear afterwards", () =>
            {
                var world = new World(new ServerConfig());
                var endpoint = new CaptureEndpoint();
                Player player = AddViewer(world, endpoint);

                int maskAtSender = -1;
                string chatAtSender = null;
                bool teleportedAtSender = false;

                world.UpdateSender = w =>
                {
                    maskAtSender = player.UpdateMask;
                    chatAtSender = player.ChatText;
                    teleportedAtSender = player.Teleported;
                };

                world.Enqueue(() =>
                {
                    player.ChatText = "hello";
                    player.UpdateMask |= PlayerUpdateFlags.Chat;
                    player.Teleported = true;
                });

                world.Tick();

                Harness.True((maskAtSender & PlayerUpdateFlags.Chat) != 0,
                    "chat flag was still set when the encoder ran");
                Harness.Equal("hello", chatAtSender, "chat text was still set when the encoder ran");
                Harness.True(teleportedAtSender, "Teleported was still set when the encoder ran");
                Harness.Equal(0, player.UpdateMask, "flags cleared after sending");
                Harness.Null(player.ChatText, "chat text cleared after sending");
                Harness.False(player.Teleported, "Teleported cleared after sending");
            });
        }

        private static void PendingCancelTests()
        {
            Harness.Test("a new walk cancels a queued action", () =>
            {
                var world = new World(new ServerConfig());
                var player = new Player { Name = "Dart", NameKey = "dart" };
                world.AddPlayer(player);
                player.RestoreStats();

                player.Pending = new PendingAction
                {
                    Kind = PendingActionKind.Npc,
                    NpcIndex = 999,
                    Option = 0,
                    Target = new Position(3222, 3218, 0)
                };

                var buffer = new PacketBuffer(16);
                buffer.WriteShortLEA(player.Position.X + 1);
                buffer.WriteShortLE(player.Position.Y);
                buffer.WriteByteC(0);

                PacketHandlers.Handle(world, player, Protocol.InWalkMap, buffer);

                Harness.False(player.HasPending, "the walk replaced the queued action");
            });

            Harness.Test("picking up on the current tile cancels a queued action", () =>
            {
                var world = new World(new ServerConfig());
                var player = new Player { Name = "Dart", NameKey = "dart" };
                world.AddPlayer(player);
                player.RestoreStats();

                player.Pending = new PendingAction
                {
                    Kind = PendingActionKind.Npc,
                    NpcIndex = 999,
                    Option = 0,
                    Target = new Position(3222, 3218, 0)
                };

                var buffer = new PacketBuffer(16);
                buffer.WriteShort(123);
                buffer.WriteShortA(player.Position.Y);
                buffer.WriteShortA(player.Position.X);

                PacketHandlers.Handle(world, player, Protocol.InPickupItem, buffer);

                Harness.False(player.HasPending, "the pickup replaced the queued action");
            });
        }
    }
}
