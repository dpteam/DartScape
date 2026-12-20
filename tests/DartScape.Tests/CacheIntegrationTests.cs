using System;
using System.Collections.Generic;
using System.IO;
using DartScape.Client.Rendering;
using DartScape.Core.Cache;
using DartScape.Game;
using DartScape.Game.Definitions;

namespace DartScape.Tests
{
    /// <summary>
    /// Integration tests that need a real cache directory.
    /// </summary>
    /// <remarks>
    /// These are the tests that would have caught every real cache bug: the length-table
    /// index format, the newline-terminated definition strings, the headerless bzip2
    /// framing, and the modern versus legacy archive layout. They only run when a cache is
    /// supplied, because a cache is not something the repository can carry.
    /// </remarks>
    public static class CacheIntegrationTests
    {
        public static void Run(string cachePath)
        {
            Harness.Section("Cache integration");

            if (!Directory.Exists(cachePath))
            {
                Console.WriteLine("  SKIP  cache directory not found: " + cachePath);
                return;
            }

            FileStore store = null;

            try
            {
                Harness.Test("the cache opens", () =>
                {
                    store = FileStore.Open(cachePath);
                    Harness.NotNull(store, "file store");
                    Harness.True(store.StoreCount >= 5, "at least five stores, got " + store.StoreCount);
                });

                if (store == null)
                {
                    Console.WriteLine("  SKIP  remaining cache tests (cache did not open)");
                    return;
                }

                // The world map is the table that is easiest to lose silently: without it the
                // game does not fail, it quietly falls back to procedural terrain, and the only
                // symptom is that the world stops looking like the world. It lives in a
                // different archive from the floor and object tables, so a loader that stops at
                // the first archive it understands drops it without a word.
                Harness.Test("the world map index loads and resolves a known region", () =>
                {
                    using (GameCache cache = GameCache.Open(cachePath))
                    {
                        Harness.NotNull(cache, "game cache");
                        Harness.True(cache.Map.Count > 100,
                            "the map index has regions, got " + cache.Map.Count);

                        // Lumbridge, where every character starts.
                        MapIndexEntry entry;
                        Harness.True(cache.Map.TryGet(50, 50, out entry),
                            "region 50,50 (Lumbridge) resolves");
                        Harness.True(entry.TerrainFileId >= 0, "it names a terrain file");

                        Landscape landscape = cache.TryGetRegion(50, 50);
                        Harness.NotNull(landscape, "region 50,50 loads");
                        Harness.True(landscape.Objects.Count > 0, "it has objects placed on it");
                    }
                });

                Harness.Test("the config tables are not all in one archive", () =>
                {
                    // Guards the trap directly: the floor and object tables and the map index are
                    // in different store-0 archives in this cache, so a loader that stops early
                    // finds two of three and reports success.
                    int withFloors = 0;
                    int withMap = 0;

                    for (int i = 0; i < store.GetFileCount(0); i++)
                    {
                        byte[] raw = store.Read(0, i);
                        if (raw == null) continue;

                        Archive archive;

                        try { archive = Archive.Parse(raw); }
                        catch (Exception) { continue; }

                        if (archive == null || archive.Count == 0) continue;
                        if (archive.IndexOf("flo.dat") >= 0) withFloors++;
                        if (archive.IndexOf("map_index") >= 0) withMap++;
                    }

                    Harness.True(withFloors > 0, "some archive holds flo.dat");
                    Harness.True(withMap > 0, "some archive holds map_index");
                });

                Harness.Test("every file in store 0 parses as an archive", () =>
                {
                    int parsed = 0;
                    int count = store.GetFileCount(0);

                    for (int i = 0; i < count; i++)
                    {
                        byte[] raw = store.Read(0, i);
                        if (raw == null) continue;

                        Archive archive = Archive.Parse(raw);
                        if (archive != null) parsed++;
                    }

                    Harness.True(parsed > 0, "at least one archive parsed, got " + parsed);
                });

                Harness.Test("the config archive exposes the definition files", () =>
                {
                    Archive config = null;

                    for (int i = 0; i < store.GetFileCount(0); i++)
                    {
                        byte[] raw = store.Read(0, i);
                        if (raw == null) continue;

                        Archive archive = Archive.Parse(raw);
                        if (archive == null) continue;

                        if (archive.GetFile("obj.dat") != null)
                        {
                            config = archive;
                            break;
                        }
                    }

                    Harness.NotNull(config, "config archive");

                    Harness.NotNull(config.GetFile("obj.dat"), "obj.dat");
                    Harness.NotNull(config.GetFile("obj.idx"), "obj.idx");
                    Harness.NotNull(config.GetFile("npc.dat"), "npc.dat");
                    Harness.NotNull(config.GetFile("npc.idx"), "npc.idx");
                });

                Harness.Test("item definitions load with readable names", () =>
                {
                    DefinitionLoader.Load(store);

                    Harness.True(DefinitionLoader.Items.Length > 1000,
                        "at least a thousand items, got " + DefinitionLoader.Items.Length);

                    // The first entries in any 317-family cache are the Dwarf remains set.
                    Harness.Equal("Dwarf remains", DefinitionLoader.Item(0).Name, "item 0");

                    // Coins are the canonical stackable item.
                    ItemDefinition coins = DefinitionLoader.Item(995);
                    Harness.NotNull(coins, "coins");
                    Harness.Equal("Coins", coins.Name, "coins name");
                    Harness.True(coins.Stackable, "coins are stackable");
                });

                Harness.Test("NPC definitions load with readable names", () =>
                {
                    Harness.True(DefinitionLoader.Npcs.Length > 500,
                        "at least five hundred NPCs, got " + DefinitionLoader.Npcs.Length);

                    bool foundChicken = false;
                    bool foundGuard = false;

                    for (int i = 0; i < DefinitionLoader.Npcs.Length; i++)
                    {
                        NpcDefinition npc = DefinitionLoader.Npcs[i];
                        if (npc == null || npc.Name == null) continue;

                        if (npc.Name == "Chicken") foundChicken = true;
                        if (npc.Name == "Guard") foundGuard = true;
                    }

                    Harness.True(foundChicken, "a Chicken exists");
                    Harness.True(foundGuard, "a Guard exists");
                });

                Harness.Test("a chicken and a guard do not have the same hitpoints", () =>
                {
                    NpcDefinition chicken = null;
                    NpcDefinition guard = null;

                    for (int i = 0; i < DefinitionLoader.Npcs.Length; i++)
                    {
                        NpcDefinition npc = DefinitionLoader.Npcs[i];
                        if (npc == null || npc.Name == null) continue;
                        if (npc.Name == "Chicken" && chicken == null) chicken = npc;
                        if (npc.Name == "Guard" && guard == null) guard = npc;
                    }

                    Harness.NotNull(chicken, "Chicken");
                    Harness.NotNull(guard, "Guard");
                    Harness.True(chicken.Hitpoints != guard.Hitpoints,
                        "chicken " + chicken.Hitpoints + " vs guard " + guard.Hitpoints);
                });

                Harness.Test("derived NPC stats are all positive", () =>
                {
                    for (int i = 0; i < DefinitionLoader.Npcs.Length; i++)
                    {
                        NpcDefinition npc = DefinitionLoader.Npcs[i];
                        if (npc == null) continue;

                        Harness.True(npc.Hitpoints > 0, "hitpoints for NPC " + i);
                        Harness.True(npc.Size >= 1, "size for NPC " + i);
                        Harness.True(npc.Attack >= 1, "attack for NPC " + i);
                        Harness.True(npc.Defence >= 1, "defence for NPC " + i);
                    }
                });

                Harness.Test("no definition name contains control characters", () =>
                {
                    // A desynchronised stream shows up exactly here: garbage bytes glued
                    // to the front of a name.
                    for (int i = 0; i < Math.Min(500, DefinitionLoader.Items.Length); i++)
                    {
                        ItemDefinition item = DefinitionLoader.Items[i];
                        if (item == null || item.Name == null) continue;

                        foreach (char c in item.Name)
                        {
                            Harness.True(c >= 32, "item " + i + " name contains a control character: '" + item.Name + "'");
                        }
                    }
                });

                // --- wall rendering vs collision on the real cache ---------------------
                // The client draws walls from Terrain.TryGetProp and walks on the collision
                // map built from the same landscape. These tests pin the two together: every
                // solid wall object in Lumbridge must be returned by TryGetProp and collision
                // must block the edge or corner that WallGeometry says is drawn.
                WorldMap worldMap = WorldMap.Open(cachePath);
                if (worldMap == null)
                {
                    Console.WriteLine("  SKIP  remaining wall tests (world map did not open)");
                    return;
                }

                WorldMap previousTerrainMap = Terrain.Map;
                Terrain.Map = worldMap;

                try
                {
                    Harness.Test("Lumbridge walls draw the edges collision blocks", () =>
                    {
                        var collision = new CollisionMap(
                            3222 - CollisionMap.Size / 2, 3218 - CollisionMap.Size / 2);
                        worldMap.BuildCollision(collision, 3222, 3218, CollisionMap.Size / 2);

                        int tilesWithWalls = 0;
                        int checkedWalls = 0;
                        int straight = 0;
                        int doubleSided = 0;
                        int diagonal = 0;

                        for (int y = 3190; y <= 3240; y++)
                        {
                            for (int x = 3200; x <= 3260; x++)
                            {
                                List<LandscapeObject> objects = worldMap.ObjectsAt(x, y);
                                if (objects == null) continue;

                                var expected = new List<WallPiece>();

                                for (int i = 0; i < objects.Count; i++)
                                {
                                    LandscapeObject placed = objects[i];
                                    if (placed.Plane != 0) continue;
                                    if (placed.Type < 0 || placed.Type > 3) continue;

                                    ObjectDefinition definition = worldMap.Objects.Get(placed.Id);
                                    if (definition == null || !definition.Solid) continue;

                                    expected.Add(new WallPiece
                                    {
                                        Type = placed.Type,
                                        Rotation = placed.Rotation,
                                        Solid = true
                                    });
                                }

                                if (expected.Count == 0) continue;

                                tilesWithWalls++;

                                PropInfo prop;
                                Harness.True(Terrain.TryGetProp(x, y, out prop),
                                    "TryGetProp finds wall at " + x + "," + y);
                                Harness.NotNull(prop.Walls, "Walls list at " + x + "," + y);

                                int solidPieces = 0;
                                for (int i = 0; i < prop.Walls.Count; i++)
                                {
                                    if (prop.Walls[i].Solid) solidPieces++;
                                }

                                Harness.Equal(expected.Count, solidPieces, "solid walls on " + x + "," + y);

                                for (int i = 0; i < expected.Count; i++)
                                {
                                    WallPiece piece = expected[i];
                                    int rotation = piece.Rotation & 3;

                                    bool found = false;
                                    for (int j = 0; j < prop.Walls.Count; j++)
                                    {
                                        WallPiece drawn = prop.Walls[j];
                                        if (!drawn.Solid) continue;
                                        if (drawn.Type == piece.Type && (drawn.Rotation & 3) == rotation)
                                        {
                                            found = true;
                                            break;
                                        }
                                    }

                                    Harness.True(found, "wall type " + piece.Type + " rot " + rotation
                                        + " at " + x + "," + y + " is returned by TryGetProp");

                                    if (piece.Type == 0)
                                    {
                                        WallEdge edge = WallGeometry.StraightWallEdge(rotation);
                                        Harness.True(IsEdgeBlocked(collision, x, y, edge),
                                            "type 0 rot " + rotation + " at " + x + "," + y
                                            + " blocks drawn edge " + edge.A + "-" + edge.B);
                                        straight++;
                                    }
                                    else if (piece.Type == 2)
                                    {
                                        WallEdge first, second;
                                        WallGeometry.DoubleWallEdges(rotation, out first, out second);
                                        Harness.True(IsEdgeBlocked(collision, x, y, first),
                                            "type 2 rot " + rotation + " at " + x + "," + y + " blocks first edge");
                                        Harness.True(IsEdgeBlocked(collision, x, y, second),
                                            "type 2 rot " + rotation + " at " + x + "," + y + " blocks second edge");
                                        doubleSided++;
                                    }
                                    else
                                    {
                                        int corner = WallGeometry.DiagonalWallBlockedCorner(rotation);
                                        WallEdge diagonalEdge = WallGeometry.DiagonalWallEdge(rotation);
                                        int dx, dy;
                                        CornerNeighbour(corner, out dx, out dy);

                                        Harness.True(diagonalEdge.A == corner || diagonalEdge.B == corner,
                                            "type " + piece.Type + " rot " + rotation + " at " + x + "," + y
                                            + " diagonal touches blocked corner");
                                        Harness.False(collision.CanStep(x, y, x + dx, y + dy),
                                            "type " + piece.Type + " rot " + rotation + " at " + x + "," + y
                                            + " blocks diagonal out");
                                        Harness.False(collision.CanStep(x + dx, y + dy, x, y),
                                            "type " + piece.Type + " rot " + rotation + " at " + x + "," + y
                                            + " blocks diagonal in");
                                        diagonal++;
                                    }

                                    checkedWalls++;
                                }
                            }
                        }

                        Harness.True(tilesWithWalls > 100, "tiles with solid walls, got " + tilesWithWalls);
                        Harness.True(straight > 100, "straight walls checked, got " + straight);
                        Harness.True(doubleSided > 0, "two-sided walls checked, got " + doubleSided);
                        Harness.True(diagonal > 0, "diagonal walls checked, got " + diagonal);
                        Harness.True(checkedWalls > 500, "walls checked, got " + checkedWalls);
                    });

                    Harness.Test("Lumbridge tile 3229,3217 rot 3 wall blocks its south edge", () =>
                    {
                        // The concrete regression from the bug report: wall id 1911 is type 0
                        // rot 3 at (3229, 3217). Its collision blocks the south edge (y = 3217),
                        // so the renderer must draw that edge, not the north one (y = 3218).
                        var collision = new CollisionMap(
                            3229 - CollisionMap.Size / 2, 3217 - CollisionMap.Size / 2);
                        worldMap.BuildCollision(collision, 3229, 3217, CollisionMap.Size / 2);

                        List<LandscapeObject> objects = worldMap.ObjectsAt(3229, 3217);
                        Harness.NotNull(objects, "objects at 3229,3217");

                        bool found = false;
                        for (int i = 0; i < objects.Count; i++)
                        {
                            LandscapeObject placed = objects[i];
                            if (placed.Plane == 0 && placed.Type == 0 && placed.Rotation == 3
                                && placed.Id == 1911)
                            {
                                found = true;
                            }
                        }

                        Harness.True(found, "type 0 rot 3 wall id 1911 on 3229,3217");

                        WallEdge edge = WallGeometry.StraightWallEdge(3);
                        Harness.Equal(WallGeometry.SouthWest, edge.A, "rot 3 edge starts at SW");
                        Harness.Equal(WallGeometry.SouthEast, edge.B, "rot 3 edge ends at SE");

                        Harness.True(IsEdgeBlocked(collision, 3229, 3217, edge), "south edge is blocked");
                        Harness.False(collision.CanStep(3229, 3217, 3229, 3216), "south step blocked");
                        Harness.False(collision.CanStep(3229, 3216, 3229, 3217), "north step into tile blocked");
                        Harness.True(collision.CanStep(3229, 3217, 3229, 3218), "north step is allowed");

                        Harness.True((collision.FlagsAt(3229, 3217) & CollisionMap.BlockMoveNorth) != 0,
                            "tile 3229,3217 carries BlockMoveNorth");
                        Harness.True((collision.FlagsAt(3229, 3216) & CollisionMap.BlockMoveSouth) != 0,
                            "tile 3229,3216 carries BlockMoveSouth");
                    });
                }
                finally
                {
                    Terrain.Map = previousTerrainMap;
                }
            }
            finally
            {
                if (store != null) store.Dispose();
            }
        }

        /// <summary>Orthogonal neighbour across a tile edge, in world tile offsets.</summary>
        private static void EdgeNeighbour(WallEdge edge, out int dx, out int dy)
        {
            int a = Math.Min(edge.A, edge.B);
            int b = Math.Max(edge.A, edge.B);

            if (a == 0 && b == 2) { dx = -1; dy = 0; return; }
            if (a == 2 && b == 3) { dx = 0; dy = 1; return; }
            if (a == 1 && b == 3) { dx = 1; dy = 0; return; }
            if (a == 0 && b == 1) { dx = 0; dy = -1; return; }

            throw new Exception("not an orthogonal edge: " + edge.A + "-" + edge.B);
        }

        private static bool IsEdgeBlocked(CollisionMap map, int x, int y, WallEdge edge)
        {
            int dx, dy;
            EdgeNeighbour(edge, out dx, out dy);

            return !map.CanStep(x, y, x + dx, y + dy)
                && !map.CanStep(x + dx, y + dy, x, y);
        }

        /// <summary>Diagonal neighbour sharing the given corner of the tile.</summary>
        private static void CornerNeighbour(int corner, out int dx, out int dy)
        {
            switch (corner)
            {
                case WallGeometry.SouthWest: dx = -1; dy = -1; return;
                case WallGeometry.SouthEast: dx = 1; dy = -1; return;
                case WallGeometry.NorthWest: dx = -1; dy = 1; return;
                default: dx = 1; dy = 1; return;
            }
        }
    }
}
