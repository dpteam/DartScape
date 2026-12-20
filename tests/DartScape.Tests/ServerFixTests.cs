using System;
using System.Collections.Generic;
using System.IO;
using DartScape.Core.Protocol;
using DartScape.Game;
using DartScape.Game.Data;
using DartScape.Game.Definitions;
using DartScape.Server.Net;

namespace DartScape.Tests
{
    /// <summary>
    /// Regression tests for the server-side correctness pass: persistence, movement
    /// validation, reach rules, ground items, hitpoints and login result codes.
    /// </summary>
    public static class ServerFixTests
    {
        public static void Run()
        {
            Harness.Section("Server fixes");
            PersistenceTests();
            MovementAndCombatTests();
            GroundItemTests();
            LoginTests();
        }

        private static ServerConfig TempConfig(string directory)
        {
            return new ServerConfig
            {
                DataDir = directory,
                StartX = 3222,
                StartY = 3218,
                StartPlane = 0
            };
        }

        private static string CharacterFile(string directory, string safeName)
        {
            return Path.Combine(directory, "characters", safeName + ".ini");
        }

        private static void DeleteDirectory(string directory)
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            catch (Exception)
            {
            }
        }

        private static void PersistenceTests()
        {
            Harness.Test("saved position round-trips and survives login", () =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "dartscape-store-" + Guid.NewGuid().ToString("N"));

                try
                {
                    ServerConfig config = TempConfig(directory);
                    var store = new PlayerStore(config);

                    bool created;
                    AccountFailure failure;
                    Player player = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    Harness.NotNull(player, "created player");
                    Harness.Equal((int)AccountFailure.None, (int)failure, "no failure");

                    player.Position = new Position(3250, 3275, 0);
                    Harness.True(store.Save(player), "save succeeded");

                    Player loaded = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    Harness.NotNull(loaded, "loaded player");
                    Harness.True(loaded.HasSavedCharacter, "loaded from disk");
                    Harness.True(loaded.Position == new Position(3250, 3275, 0),
                        "saved position restored, got " + loaded.Position);

                    var world = new World(config);
                    Harness.Null(world.AddPlayer(loaded), "login error");
                    Harness.True(loaded.Position == new Position(3250, 3275, 0),
                        "AddPlayer kept the saved position, got " + loaded.Position);
                }
                finally
                {
                    DeleteDirectory(directory);
                }
            });

            Harness.Test("saved current hitpoints round-trip instead of healing to max", () =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "dartscape-store-" + Guid.NewGuid().ToString("N"));

                try
                {
                    ServerConfig config = TempConfig(directory);
                    var store = new PlayerStore(config);

                    bool created;
                    AccountFailure failure;
                    Player player = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    player.Hitpoints = 4;
                    Harness.Equal(4, player.CurrentLevel[Skills.Hitpoints], "skill synced on assignment");
                    Harness.True(store.Save(player), "save succeeded");

                    Player loaded = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    Harness.NotNull(loaded, "loaded player");
                    Harness.Equal(4, loaded.Hitpoints, "current hitpoints restored");
                    Harness.Equal(4, loaded.CurrentLevel[Skills.Hitpoints], "hitpoints skill matches");
                    Harness.Equal(10, loaded.MaxHitpoints, "max hitpoints from experience");
                }
                finally
                {
                    DeleteDirectory(directory);
                }
            });

            Harness.Test("a failed save leaves the previous character file intact", () =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "dartscape-store-" + Guid.NewGuid().ToString("N"));

                try
                {
                    ServerConfig config = TempConfig(directory);
                    var store = new PlayerStore(config);

                    bool created;
                    AccountFailure failure;
                    Player player = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    player.Position = new Position(3230, 3231, 0);
                    Harness.True(store.Save(player), "initial save succeeded");

                    string path = CharacterFile(directory, "probe");
                    string temporary = path + ".tmp";

                    bool saved;
                    using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        player.Position = new Position(3300, 3300, 0);
                        saved = store.Save(player);
                    }

                    Harness.False(saved, "save must report failure when the target is locked");
                    Harness.True(File.Exists(path), "old character file still exists");
                    Harness.False(File.Exists(temporary), "temporary file cleaned up");

                    Player loaded = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    Harness.NotNull(loaded, "old character still loads");
                    Harness.True(loaded.Position == new Position(3230, 3231, 0),
                        "old position preserved, got " + loaded.Position);
                }
                finally
                {
                    DeleteDirectory(directory);
                }
            });

            Harness.Test("an unreadable character file is refused, not replaced by defaults", () =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "dartscape-store-" + Guid.NewGuid().ToString("N"));

                try
                {
                    ServerConfig config = TempConfig(directory);
                    var store = new PlayerStore(config);

                    bool created;
                    AccountFailure failure;
                    Player player = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    player.Position = new Position(3244, 3255, 0);
                    Harness.True(store.Save(player), "initial save succeeded");

                    string path = CharacterFile(directory, "probe");
                    Player refused;
                    using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        refused = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    }

                    Harness.Null(refused, "unreadable character must not log in as an empty character");
                    Harness.Equal((int)AccountFailure.Unreadable, (int)failure, "reported as unreadable");

                    Player loaded = store.LoadOrCreate("Probe", "secret", out created, out failure);
                    Harness.NotNull(loaded, "loads once readable again");
                    Harness.True(loaded.Position == new Position(3244, 3255, 0),
                        "original data intact, got " + loaded.Position);
                }
                finally
                {
                    DeleteDirectory(directory);
                }
            });

            Harness.Test("names differing only by separators map to distinct character files", () =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "dartscape-store-" + Guid.NewGuid().ToString("N"));

                try
                {
                    ServerConfig config = TempConfig(directory);
                    var store = new PlayerStore(config);

                    string[] names = { "dart power", "dart_power", "dart-power" };
                    for (int i = 0; i < names.Length; i++)
                    {
                        bool created;
                        AccountFailure failure;
                        Player player = store.LoadOrCreate(names[i], "secret", out created, out failure);
                        Harness.NotNull(player, "created " + names[i]);
                        player.Position = new Position(3230 + i, 3220, 0);
                        Harness.True(store.Save(player), "saved " + names[i]);
                    }

                    string[] files = Directory.GetFiles(Path.Combine(directory, "characters"), "*.ini");
                    Harness.Equal(3, files.Length, "three distinct character files");

                    for (int i = 0; i < names.Length; i++)
                    {
                        bool created;
                        AccountFailure failure;
                        Player loaded = store.LoadOrCreate(names[i], "secret", out created, out failure);
                        Harness.NotNull(loaded, "loaded " + names[i]);
                        Harness.Equal(3230 + i, loaded.Position.X, "position for " + names[i]);
                    }
                }
                finally
                {
                    DeleteDirectory(directory);
                }
            });

            Harness.Test("a wrong password is reported separately from a missing account", () =>
            {
                string directory = Path.Combine(Path.GetTempPath(), "dartscape-store-" + Guid.NewGuid().ToString("N"));

                try
                {
                    ServerConfig config = TempConfig(directory);
                    var store = new PlayerStore(config);

                    bool created;
                    AccountFailure failure;
                    store.LoadOrCreate("Probe", "secret", out created, out failure);

                    Player refused = store.LoadOrCreate("Probe", "wrong", out created, out failure);
                    Harness.Null(refused, "wrong password refused");
                    Harness.Equal((int)AccountFailure.BadPassword, (int)failure, "reported as bad password");
                }
                finally
                {
                    DeleteDirectory(directory);
                }
            });
        }

        private static CollisionMap EmptyMap(int baseX, int baseY)
        {
            var map = new CollisionMap(baseX, baseY);
            for (int y = baseY; y < baseY + CollisionMap.Size; y++)
            {
                for (int x = baseX; x < baseX + CollisionMap.Size; x++) map.MarkFloor(x, y);
            }
            return map;
        }

        private static NpcDefinition Def(string name, int combat, int size)
        {
            var def = new NpcDefinition { Name = name, CombatLevel = combat, Size = size };
            return def;
        }

        private static void MovementAndCombatTests()
        {
            Harness.Test("large NPC reach is asymmetric and matches IsInReach", () =>
            {
                var npc = new Npc { Position = new Position(3222, 3218, 0), Definition = Def("Cow", 2, 2) };
                var player = new Player { Position = new Position(3224, 3218, 0) };

                Harness.True(npc.IsAdjacentTo(player.Position), "east edge of a 2x2 footprint");
                Harness.True(NpcActions.IsInReach(player, npc), "IsInReach agrees");

                player.Position = new Position(3221, 3218, 0);
                Harness.True(npc.IsAdjacentTo(player.Position), "one tile west is adjacent");

                player.Position = new Position(3220, 3218, 0);
                Harness.False(npc.IsAdjacentTo(player.Position), "two tiles west is too far");
                Harness.False(NpcActions.IsInReach(player, npc), "IsInReach agrees on too far");

                player.Position = new Position(3224, 3216, 0);
                Harness.False(npc.IsAdjacentTo(player.Position), "two tiles south is too far");
            });

            Harness.Test("WalkTo with a pathfinder does not draw a straight line when no path exists", () =>
            {
                var player = new Player { Position = new Position(100, 100, 0) };
                var finder = new PathFinder(EmptyMap(3200, 3200));

                // Start is outside the pathfinder's window, so Find returns nothing.
                player.WalkTo(new Position(105, 105, 0), finder);

                Harness.Equal(0, player.Waypoints.Count, "no straight-line fallback");
                Harness.False(player.HasWalkDestination, "the impossible destination is cleared");
            });

            Harness.Test("NPC hit flags reach the update sender before being cleared", () =>
            {
                var world = new World(new ServerConfig());
                var npc = new Npc
                {
                    Index = 1,
                    Position = new Position(3225, 3218, 0),
                    Hitpoints = 10,
                    MaxHitpoints = 10,
                    Definition = Def("Guard", 21, 1)
                };
                world.Npcs[1] = npc;

                int maskAtSender = -1;
                world.UpdateSender = w => { maskAtSender = npc.UpdateMask; };

                world.Enqueue(() => world.ApplyDamageToNpc(npc, 3, 1));
                world.Tick();

                Harness.True((maskAtSender & NpcUpdateFlags.HitUpdate) != 0,
                    "hit flag was still set when the encoder ran");
                Harness.Equal(0, npc.UpdateMask, "cleared after sending");
            });

            Harness.Test("a hit on a later-slot player survives that player's tick step", () =>
            {
                var world = new World(new ServerConfig());
                var first = new Player { Name = "First", NameKey = "first" };
                var second = new Player { Name = "Second", NameKey = "second" };
                world.AddPlayer(first);
                world.AddPlayer(second);
                first.RestoreStats();
                second.RestoreStats();

                int maskAtSender = -1;
                world.UpdateSender = w => { maskAtSender = second.UpdateMask; };

                // Damage is applied during DrainInputs, before the player loop reaches
                // second's slot; its flags must not be cleared before sender(this).
                world.Enqueue(() => world.ApplyDamageToPlayer(second, 2, 1));
                world.Tick();

                Harness.True((maskAtSender & PlayerUpdateFlags.HitUpdate) != 0,
                    "hit flag was still set when the encoder ran");
                Harness.Equal(0, second.UpdateMask, "cleared after sending");
                Harness.Equal(8, second.Hitpoints, "damage applied");
                Harness.Equal(8, second.CurrentLevel[Skills.Hitpoints], "hitpoints skill in step");
            });

            Harness.Test("talking to an NPC clears the old combat target", () =>
            {
                var world = new World(new ServerConfig());
                var player = new Player { Name = "Dart", NameKey = "dart" };
                player.RestoreStats();
                player.CombatTargetNpc = 5;

                var npc = new Npc
                {
                    Index = 7,
                    Position = new Position(3222, 3218, 0),
                    Definition = Def("Man", 2, 1)
                };
                npc.Definition.Actions[0] = "Talk-to";

                NpcActions.Run(world, player, npc, 0);
                Harness.Equal(-1, player.CombatTargetNpc, "old target cleared");
            });

            Harness.Test("one player's collision window does not replace another's", () =>
            {
                var world = new World(new ServerConfig());
                var first = new Player { Name = "First", NameKey = "first" };
                var second = new Player { Name = "Second", NameKey = "second" };
                world.AddPlayer(first);
                world.AddPlayer(second);

                second.Position = first.Position.Translate(200, 0);
                second.LastPosition = second.Position;

                PathFinder firstFinder = world.PathFinderFor(first, first.Position.Translate(1, 0));
                PathFinder secondFinder = world.PathFinderFor(second, second.Position.Translate(1, 0));

                Harness.False(ReferenceEquals(firstFinder, secondFinder), "each player has its own window");
            });

            Harness.Test("hitpoints and the hitpoints skill stay in step", () =>
            {
                var player = new Player();
                player.Hitpoints = 4;
                Harness.Equal(4, player.CurrentLevel[Skills.Hitpoints], "assignment mirrors to skill");
                Harness.False(player.IsDead, "still alive");

                player.Hitpoints = 0;
                Harness.Equal(0, player.CurrentLevel[Skills.Hitpoints], "zero mirrors to skill");
                Harness.True(player.IsDead, "death check agrees");

                player.Hitpoints = 10;
                int toLevel11 = Skills.ExperienceAt(11) - Skills.ExperienceAt(10);
                player.AddExperience(Skills.Hitpoints, toLevel11, 1.0);
                Harness.Equal(11, player.MaxHitpoints, "new max hitpoints");
                Harness.Equal(11, player.Hitpoints, "topped up on level-up");
                Harness.Equal(11, player.CurrentLevel[Skills.Hitpoints], "SKILL current matches");
            });
        }

        private static void GroundItemTests()
        {
            Harness.Test("a full inventory still picks up an item that stacks into an existing slot", () =>
            {
                ItemDefinition[] original = DefinitionLoader.Items;
                try
                {
                    var defs = new ItemDefinition[996];
                    defs[995] = new ItemDefinition { Id = 995, Name = "Coins", Stackable = true };
                    DefinitionLoader.Items = defs;

                    var world = new World(new ServerConfig());
                    var player = new Player { Name = "Dart", NameKey = "dart" };
                    player.RestoreStats();
                    player.Position = new Position(3222, 3218, 0);

                    player.Inventory.Set(0, 995, 10);
                    for (int i = 1; i < player.Inventory.Size; i++) player.Inventory.Set(i, 2000 + i, 1);
                    Harness.True(player.Inventory.IsFull, "inventory is full before pickup");

                    world.AddGroundItem(995, 5, player.Position);
                    bool picked = world.PickupGroundItem(player, player.Position, 995);

                    Harness.True(picked, "stacking pickup succeeds with a full inventory");
                    Harness.Equal(15, player.Inventory.Count(995), "amount stacked");
                }
                finally
                {
                    DefinitionLoader.Items = original;
                }
            });

            Harness.Test("a pickup click must be in range and name an item that exists", () =>
            {
                var world = new World(new ServerConfig());
                var player = new Player { Name = "Dart", NameKey = "dart" };
                player.RestoreStats();
                world.AddPlayer(player);

                // Far away: refused outright, no pending walk.
                PacketBuffer far = new PacketBuffer(16);
                far.WriteShort(995);
                far.WriteShortA(player.Position.Y + 50);
                far.WriteShortA(player.Position.X + 50);
                PacketHandlers.Handle(world, player, Protocol.InPickupItem, far);
                Harness.False(player.HasPending, "out-of-range pickup is ignored");

                // Nearby tile with no item: no pending walk either.
                PacketBuffer empty = new PacketBuffer(16);
                empty.WriteShort(995);
                empty.WriteShortA(player.Position.Y);
                empty.WriteShortA(player.Position.X + 2);
                PacketHandlers.Handle(world, player, Protocol.InPickupItem, empty);
                Harness.False(player.HasPending, "pickup of a missing item is ignored");

                // Nearby tile with the item: the walk-then-pickup action is queued.
                Position target = player.Position.Translate(2, 0);
                world.AddGroundItem(995, 1, target);
                PacketBuffer real = new PacketBuffer(16);
                real.WriteShort(995);
                real.WriteShortA(target.Y);
                real.WriteShortA(target.X);
                PacketHandlers.Handle(world, player, Protocol.InPickupItem, real);
                Harness.True(player.HasPending, "real ground item queues the pickup");
            });
        }

        private static void LoginTests()
        {
            Harness.Test("login result codes are distinct and match the client table", () =>
            {
                Harness.True(LoginResult.BadRevision != LoginResult.AlreadyOnline,
                    "bad revision and already online must not share a status code");
                Harness.Equal(5, (int)LoginResult.BadRevision, "client maps 5 to out-of-date");
                Harness.Equal(6, (int)LoginResult.AlreadyOnline, "client maps 6 to already logged in");
                Harness.Equal(4, (int)LoginResult.BadPassword, "client maps 4 to wrong password");
            });
        }
    }
}
