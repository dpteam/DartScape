using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DartScape.Core.Cache;
using DartScape.Game;
using DartScape.Game.Definitions;

namespace DartScape.Tests
{
    /// <summary>
    /// Tests for reading the cache and for building collision from the real landscape.
    /// </summary>
    /// <remarks>
    /// These run against a synthetic cache buffer rather than the shipped one, so they work in
    /// CI where no cache is present. The format rules they encode are the ones that cost real
    /// debugging time: string terminators, one-based floor ids, and the object block's smart
    /// values.
    /// </remarks>
    public static class CacheTests
    {
        public static void Run()
        {
            Harness.Section("Cache format");

            BufferTests();
            FloorTests();
            ObjectTests();
            MapIndexTests();
            StoreTests();
            ArchiveTests();
            DefinitionTests();
        }

        private static void BufferTests()
        {
            Harness.Test("a cache string ends at a newline, not at zero", () =>
            {
                // This is the mistake that makes a whole floor table parse as two entries: the
                // terminator is 10, and stopping at 0 instead swallows the record's own
                // terminator and walks into the next definition.
                byte[] data = { (byte)'c', (byte)'l', (byte)'i', (byte)'f', (byte)'f', 10, 0, 0x42 };

                var buffer = new CacheBuffer(data);
                string name = buffer.GetString();

                Harness.Equal("cliff", name, "the name");
                Harness.Equal(6, buffer.Position, "the terminator was consumed, the next byte was not");

                // The zero that follows belongs to the enclosing record, not to the string.
                Harness.Equal(0, buffer.GetUnsignedByte(), "the record terminator is still there");
                Harness.Equal(0x42, buffer.GetUnsignedByte(), "reading continues after it");
            });

            Harness.Test("a smart value is one byte below 128", () =>
            {
                var buffer = new CacheBuffer(new byte[] { 0x7F });

                Harness.Equal(0x7F, buffer.GetSmart(), "one-byte form");
                Harness.Equal(1, buffer.Position, "one byte consumed");
            });

            Harness.Test("a smart value is two bytes from 128, offset by 0x8000", () =>
            {
                // 0x80 0x00 = 0x8000, minus 0x8000 = 0. This is the encoding object blocks
                // use, and it is NOT the signed variant used for model deltas.
                var buffer = new CacheBuffer(new byte[] { 0x80, 0x00 });

                Harness.Equal(0, buffer.GetSmart(), "0x8000 - 0x8000");
                Harness.Equal(2, buffer.Position, "two bytes consumed");
            });

            Harness.Test("the signed smart value uses different offsets", () =>
            {
                // The model-delta variant: one byte minus 64, or two bytes minus 0xC000.
                // Using it on an object block walks the ids backwards into negative numbers.
                var oneByte = new CacheBuffer(new byte[] { 0x40 });
                Harness.Equal(0, oneByte.GetSmartB(), "0x40 - 64");

                var twoByte = new CacheBuffer(new byte[] { 0xC0, 0x00 });
                Harness.Equal(0, twoByte.GetSmartB(), "0xC000 - 0xC000");
            });

            Harness.Test("reading past the end throws instead of returning zero", () =>
            {
                var buffer = new CacheBuffer(new byte[] { 1 });

                buffer.GetUnsignedByte();

                Harness.Throws(() => buffer.GetUnsignedByte(),
                    "a short read is an error, not a silent zero");
            });

            Harness.Test("smart reads on a truncated buffer throw the buffer's own exception", () =>
            {
                bool smartThrew = false;
                try
                {
                    new CacheBuffer(new byte[0]).GetSmart();
                }
                catch (InvalidOperationException)
                {
                    smartThrew = true;
                }
                catch (Exception)
                {
                }
                Harness.True(smartThrew, "GetSmart checks bounds before peeking");

                bool smartBThrew = false;
                try
                {
                    new CacheBuffer(new byte[0]).GetSmartB();
                }
                catch (InvalidOperationException)
                {
                    smartBThrew = true;
                }
                catch (Exception)
                {
                }
                Harness.True(smartBThrew, "GetSmartB checks bounds before peeking");
            });
        }

        private static void FloorTests()
        {
            Harness.Test("floor definitions parse from a stream of opcode records", () =>
            {
                // Two definitions: a grey floor with a name, then one with a colour and no
                // name. Written by hand to the format, including the newline terminators.
                var data = new List<byte>();

                data.Add(0); data.Add(2);                     // count = 2

                data.Add(1); data.Add(0xAA); data.Add(0xAA); data.Add(0xAA);   // colour
                data.Add(6); foreach (char c in "cliff") data.Add((byte)c);
                data.Add(10);                                  // string terminator
                data.Add(0);                                   // end of definition

                data.Add(1); data.Add(0x11); data.Add(0x22); data.Add(0x33);
                data.Add(2); data.Add(1);                      // texture 1 = water
                data.Add(0);

                FloorDefinitionSet floors = FloorDefinitionSet.Parse(data.ToArray());

                Harness.Equal(2, floors.Count, "two definitions");

                FloorDefinition cliff = floors.Get(0);
                Harness.NotNull(cliff, "first definition");
                Harness.Equal(0xAAAAAA, cliff.Colour, "colour");
                Harness.Equal("cliff", cliff.Name, "name");
                Harness.False(cliff.IsWater, "cliff is not water");

                FloorDefinition water = floors.Get(1);
                Harness.Equal(0x112233, water.Colour, "second colour");
                Harness.True(water.IsWater, "texture 1 is water");
            });

            Harness.Test("floor ids on tiles are one-based", () =>
            {
                // The client looks a tile's floor up as Flo.cache[id - 1], and 0 means "no
                // floor". Reading them zero-based shifts every surface by one entry, which is
                // invisible until it turns the grey road into the black dungeon stone.
                var data = new List<byte>();
                data.Add(0); data.Add(2);
                data.Add(1); data.Add(0x50); data.Add(0x50); data.Add(0x50); data.Add(0);  // road
                data.Add(1); data.Add(0x22); data.Add(0x22); data.Add(0x22); data.Add(0);  // darkstone

                FloorDefinitionSet floors = FloorDefinitionSet.Parse(data.ToArray());

                Harness.Equal(0x505050, floors.Get(0).Colour, "tile id 1 is entry 0");
                Harness.Equal(0x222222, floors.Get(1).Colour, "tile id 2 is entry 1");
            });

            Harness.Test("an unknown opcode stops the parse rather than guessing", () =>
            {
                var data = new List<byte>();
                data.Add(0); data.Add(3);
                data.Add(1); data.Add(0x01); data.Add(0x02); data.Add(0x03); data.Add(0);
                data.Add(99);                                  // not a real opcode
                data.Add(0);

                FloorDefinitionSet floors = FloorDefinitionSet.Parse(data.ToArray());

                Harness.Equal(3, floors.Count, "the array is still allocated");
                Harness.NotNull(floors.Get(0), "the valid definition survived");
                Harness.Null(floors.Get(1).Name, "the broken one has no name");
            });
        }

        private static void ObjectTests()
        {
            Harness.Test("object definitions parse with their sizes and options", () =>
            {
                // loc.idx: count, then one length per definition.
                var index = new List<byte> { 0, 1, 0, 11 };

                // loc.dat: a two-byte header, then one definition — 2x2, named, with a
                // "Chop down" option. The offsets in loc.idx are absolute into this file, so
                // the first definition starts at 2, not 0.
                var data = new List<byte>();
                data.Add(0); data.Add(0);                      // header
                data.Add(14); data.Add(2);                     // sizeX
                data.Add(15); data.Add(2);                     // sizeY
                data.Add(2); foreach (char c in "Tree") data.Add((byte)c); data.Add(10);
                data.Add(30); foreach (char c in "Chop down") data.Add((byte)c); data.Add(10);
                data.Add(19); data.Add(1);                     // has actions
                data.Add(0);

                ObjectDefinitionSet objects =
                    ObjectDefinitionSet.Parse(index.ToArray(), data.ToArray());

                ObjectDefinition tree = objects.Get(0);

                Harness.NotNull(tree, "the definition");
                Harness.Equal(2, tree.SizeX, "width");
                Harness.Equal(2, tree.SizeY, "depth");
                Harness.Equal("Tree", tree.Name, "name");
                Harness.True(tree.HasActions, "has actions");
                Harness.Equal("Chop down", tree.Actions[0], "first option");
            });

            Harness.Test("an object is solid and walkable unless it says otherwise", () =>
            {
                // The defaults are the trap: forgetting opcode 17 turns every flower and patch
                // of grass into a wall, which makes the world impassable and looks like a
                // pathfinding failure.
                var index = new List<byte> { 0, 1, 0, 3 };
                var data = new List<byte> { 0, 0, 0 };         // header, then an empty definition

                ObjectDefinitionSet objects =
                    ObjectDefinitionSet.Parse(index.ToArray(), data.ToArray());

                ObjectDefinition definition = objects.Get(0);

                Harness.True(definition.Solid, "solid by default");
                Harness.True(definition.Walkable, "walkable by default");
                Harness.Equal(1, definition.SizeX, "one tile wide");
            });

            Harness.Test("opcode 17 makes an object non-solid", () =>
            {
                var index = new List<byte> { 0, 1, 0, 3 };
                var data = new List<byte> { 0, 0, 17, 0 };     // header, then opcode 17, end

                ObjectDefinitionSet objects =
                    ObjectDefinitionSet.Parse(index.ToArray(), data.ToArray());

                Harness.False(objects.Get(0).Solid, "grass is not solid");
            });
        }

        private static void MapIndexTests()
        {
            Harness.Test("the map index maps region coordinates to file slots", () =>
            {
                // Seven bytes per row: packed coordinate, terrain slot, object slot, members.
                var data = new List<byte>();
                data.Add(0x32); data.Add(0x32);                 // region 50,50
                data.Add(0x01); data.Add(0x7E);                 // terrain 382
                data.Add(0x01); data.Add(0x7F);                 // objects 383
                data.Add(0);                                    // free

                MapIndex index = MapIndex.Parse(data.ToArray());

                Harness.Equal(1, index.Count, "one region");

                MapIndexEntry entry;
                Harness.True(index.TryGet(50, 50, out entry), "found 50,50");
                Harness.Equal(382, entry.TerrainFileId, "terrain slot");
                Harness.Equal(383, entry.ObjectFileId, "object slot");
                Harness.False(entry.Members, "free region");
            });

            Harness.Test("an unknown region is not found", () =>
            {
                MapIndex index = MapIndex.Parse(new byte[] { 0x32, 0x32, 0, 1, 0, 2, 0 });

                MapIndexEntry entry;
                Harness.False(index.TryGet(51, 51, out entry), "region 51,51 is not in the table");
            });

            Harness.Test("negative region coordinates do not alias a real row", () =>
            {
                // Region (0, 255) is a real row; signed RegionOf(-64) is -1 and used to map to
                // the same packed key (regionY & 0xFF) as 255.
                MapIndex index = MapIndex.Parse(new byte[] { 0x00, 0xFF, 0, 1, 0, 2, 0 });

                MapIndexEntry entry;
                Harness.True(index.TryGet(0, 255, out entry), "region 0,255 is present");
                Harness.False(index.TryGet(0, -1, out entry), "region 0,-1 is not region 0,255");
                Harness.False(index.TryGet(-1, 255, out entry), "region -1,255 is not region 0,255");
            });
        }

        private static void StoreTests()
        {
            Harness.Test("a file whose first sector is sector 0 is readable", () =>
            {
                byte[] payload = Encoding.ASCII.GetBytes("hello");
                string dir = CreateSyntheticCache(payload);

                try
                {
                    FileStore store = FileStore.Open(dir);
                    Harness.NotNull(store, "store");

                    try
                    {
                        byte[] data = store.Read(0, 0);
                        Harness.NotNull(data, "sector-0 file");
                        Harness.Equal(payload, data, "sector-0 payload");
                    }
                    finally
                    {
                        store.Dispose();
                    }
                }
                finally
                {
                    DeleteDirectory(dir);
                }
            });

            Harness.Test("a first sector at or past the end of the data file is rejected", () =>
            {
                byte[] payload = Encoding.ASCII.GetBytes("hello");
                string dir = CreateSyntheticCache(payload);

                try
                {
                    // Replace idx0 with an entry pointing at sector 1 in a one-sector data file.
                    byte[] badIndex = BuildIndexEntry(payload.Length, 1);
                    File.WriteAllBytes(Path.Combine(dir, "main_file_cache.idx0"), badIndex);

                    FileStore store = FileStore.Open(dir);
                    Harness.NotNull(store, "store");

                    try
                    {
                        Harness.Null(store.Read(0, 0), "out-of-range sector");
                    }
                    finally
                    {
                        store.Dispose();
                    }
                }
                finally
                {
                    DeleteDirectory(dir);
                }
            });
        }

        private static void ArchiveTests()
        {
            Harness.Test("a legacy archive parses when its header is not a modern length pair", () =>
            {
                // First bytes are the 2-byte count plus the first hash byte, which does not look
                // like equal 3-byte modern lengths. The fallback to ParseLegacy must be reachable.
                byte[] payload = BuildLegacyArchive(
                    new[] { "hello.txt" },
                    new[] { Encoding.ASCII.GetBytes("body") });

                Archive archive = Archive.Parse(payload);

                Harness.NotNull(archive, "legacy archive parsed");
                Harness.Equal(1, archive.Count, "one file");
                Harness.True(archive.HasNames, "legacy archive has names");
                Harness.Equal("hello.txt", archive.GetName(0), "name");
                Harness.Equal(Encoding.ASCII.GetBytes("body"), archive.GetFile(0), "file body");
            });

            Harness.Test("a malformed flo.dat does not escape GameCache.Open", () =>
            {
                // Count = 1, then opcode 1 with its three colour bytes missing.
                byte[] malformedFloors = { 0x00, 0x01, 0x01 };
                byte[] archive = BuildLegacyArchive(new[] { "flo.dat" }, new[] { malformedFloors });
                string dir = CreateSyntheticCache(archive);

                try
                {
                    GameCache cache = GameCache.Open(dir);
                    Harness.NotNull(cache, "cache opened despite malformed flo.dat");

                    try
                    {
                        Harness.Equal(0, cache.Floors.Count, "floors left empty");
                    }
                    finally
                    {
                        cache.Dispose();
                    }
                }
                finally
                {
                    DeleteDirectory(dir);
                }
            });

            Harness.Test("later store-0 archives do not overwrite loaded config tables", () =>
            {
                byte[] firstFloors = { 0x00, 0x01, 0x01, 0x11, 0x22, 0x33, 0x00 };
                byte[] secondFloors = { 0x00, 0x01, 0x01, 0x44, 0x55, 0x66, 0x00 };
                byte[] first = BuildLegacyArchive(new[] { "flo.dat" }, new[] { firstFloors });
                byte[] second = BuildLegacyArchive(new[] { "flo.dat" }, new[] { secondFloors });
                string dir = CreateSyntheticCache(first, second);

                try
                {
                    GameCache cache = GameCache.Open(dir);
                    Harness.NotNull(cache, "cache");

                    try
                    {
                        Harness.Equal(1, cache.Floors.Count, "one floor");
                        Harness.Equal(0x112233, cache.Floors.Get(0).Colour, "first archive won");
                    }
                    finally
                    {
                        cache.Dispose();
                    }
                }
                finally
                {
                    DeleteDirectory(dir);
                }
            });
        }

        private static void DefinitionTests()
        {
            Harness.Test("one corrupt item offset does not lose the item table", () =>
            {
                byte[] name = Encoding.ASCII.GetBytes("Test item\n");
                var dat = new List<byte> { 0, 0 };           // two-byte .dat header
                dat.Add(2);
                dat.AddRange(name);
                dat.Add(0);
                // A definition that starts inside the file and then runs off the end.
                dat.Add(2);
                dat.Add((byte)'X');

                // Three entries: valid 12-byte definition, a truncated one, and an offset far
                // past the end of the file.
                var idx = new List<byte> { 0x00, 0x03 };
                idx.AddRange(new byte[] { 0x00, 12 });
                idx.AddRange(new byte[] { 0x00, 2 });
                idx.AddRange(new byte[] { 0xFF, 0xFF });

                byte[] archive = BuildLegacyArchive(
                    new[] { "obj.dat", "obj.idx" },
                    new[] { dat.ToArray(), idx.ToArray() });
                string dir = CreateSyntheticCache(archive);

                ItemDefinition[] oldItems = DefinitionLoader.Items;
                NpcDefinition[] oldNpcs = DefinitionLoader.Npcs;

                try
                {
                    FileStore store = FileStore.Open(dir);
                    Harness.NotNull(store, "store");

                    try
                    {
                        bool ok = DefinitionLoader.Load(store);
                        Harness.True(ok, "load completed");

                        Harness.Equal(3, DefinitionLoader.Items.Length, "all three slots allocated");
                        Harness.NotNull(DefinitionLoader.Items[0], "first item survived");
                        Harness.Equal("Test item", DefinitionLoader.Items[0].Name, "first item name");
                        Harness.Null(DefinitionLoader.Items[1], "corrupt second offset skipped");
                        Harness.Null(DefinitionLoader.Items[2], "out-of-range third offset skipped");
                    }
                    finally
                    {
                        store.Dispose();
                    }
                }
                finally
                {
                    DefinitionLoader.Items = oldItems;
                    DefinitionLoader.Npcs = oldNpcs;
                    DeleteDirectory(dir);
                }
            });

            Harness.Test("NPC hitpoints are derived from combat level", () =>
            {
                byte[] chickenDat = BuildNpc("Chicken", 1);
                byte[] guardDat = BuildNpc("Guard", 21);

                var dat = new List<byte> { 0, 0 };           // two-byte .dat header
                dat.AddRange(chickenDat);
                dat.AddRange(guardDat);

                var idx = new List<byte> { 0x00, 0x02 };
                idx.AddRange(new byte[] { 0x00, (byte)chickenDat.Length });
                idx.AddRange(new byte[] { 0x00, (byte)guardDat.Length });

                byte[] archive = BuildLegacyArchive(
                    new[] { "npc.dat", "npc.idx" },
                    new[] { dat.ToArray(), idx.ToArray() });
                string dir = CreateSyntheticCache(archive);

                ItemDefinition[] oldItems = DefinitionLoader.Items;
                NpcDefinition[] oldNpcs = DefinitionLoader.Npcs;

                try
                {
                    FileStore store = FileStore.Open(dir);
                    Harness.NotNull(store, "store");

                    try
                    {
                        DefinitionLoader.Load(store);

                        NpcDefinition chicken = DefinitionLoader.Npcs[0];
                        NpcDefinition guard = DefinitionLoader.Npcs[1];

                        Harness.NotNull(chicken, "chicken");
                        Harness.NotNull(guard, "guard");
                        Harness.Equal(1, chicken.CombatLevel, "chicken combat level");
                        Harness.Equal(21, guard.CombatLevel, "guard combat level");
                        Harness.True(chicken.Hitpoints != guard.Hitpoints,
                            "chicken " + chicken.Hitpoints + " vs guard " + guard.Hitpoints);
                        Harness.Equal(3, chicken.Hitpoints, "chicken hitpoints");
                        Harness.Equal(22, guard.Hitpoints, "guard hitpoints");
                    }
                    finally
                    {
                        store.Dispose();
                    }
                }
                finally
                {
                    DefinitionLoader.Items = oldItems;
                    DefinitionLoader.Npcs = oldNpcs;
                    DeleteDirectory(dir);
                }
            });
        }

        private static byte[] BuildNpc(string name, int combatLevel)
        {
            var data = new List<byte>();
            data.Add(95);
            data.Add((byte)(combatLevel >> 8));
            data.Add((byte)combatLevel);
            data.Add(2);
            foreach (char c in name) data.Add((byte)c);
            data.Add(10);
            data.Add(0);
            return data.ToArray();
        }

        private static byte[] BuildLegacyArchive(string[] names, byte[][] files)
        {
            var data = new List<byte>();
            int count = names.Length;
            data.Add((byte)(count >> 8));
            data.Add((byte)count);

            int offset = 0;
            for (int i = 0; i < count; i++)
            {
                AddIntBE(data, Archive.NameHash(names[i]));
                AddIntBE(data, files[i].Length);
                AddIntBE(data, offset);
                offset += files[i].Length;
            }

            for (int i = 0; i < count; i++) data.AddRange(files[i]);

            for (int i = 0; i < count; i++)
            {
                foreach (char c in names[i]) data.Add((byte)c);
                data.Add(0);
            }

            return data.ToArray();
        }

        private static void AddIntBE(List<byte> data, int value)
        {
            data.Add((byte)(value >> 24));
            data.Add((byte)(value >> 16));
            data.Add((byte)(value >> 8));
            data.Add((byte)value);
        }

        private static byte[] BuildIndexEntry(int length, int firstSector)
        {
            return new byte[]
            {
                (byte)(length >> 16), (byte)(length >> 8), (byte)length,
                (byte)(firstSector >> 16), (byte)(firstSector >> 8), (byte)firstSector
            };
        }

        private static string CreateSyntheticCache(params byte[][] files)
        {
            string dir = Path.Combine(Path.GetTempPath(),
                "dartscape-cache-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);

            int totalSectors = 0;
            foreach (byte[] file in files) totalSectors += (file.Length + 511) / 512;

            var dat = new byte[totalSectors * FileStore.SectorSize];
            var idx = new List<byte>();
            int sector = 0;

            for (int fileId = 0; fileId < files.Length; fileId++)
            {
                byte[] payload = files[fileId];
                int fileSectors = (payload.Length + 511) / 512;

                for (int part = 0; part < fileSectors; part++)
                {
                    int currentSector = sector + part;
                    int offset = currentSector * FileStore.SectorSize;

                    dat[offset] = (byte)(fileId >> 8);
                    dat[offset + 1] = (byte)fileId;
                    dat[offset + 2] = (byte)(part >> 8);
                    dat[offset + 3] = (byte)part;

                    int next = part + 1 < fileSectors ? currentSector + 1 : 0;
                    dat[offset + 4] = (byte)(next >> 16);
                    dat[offset + 5] = (byte)(next >> 8);
                    dat[offset + 6] = (byte)next;
                    dat[offset + 7] = 0;

                    int take = Math.Min(FileStore.PayloadSize, payload.Length - part * FileStore.PayloadSize);
                    Buffer.BlockCopy(payload, part * FileStore.PayloadSize, dat, offset + 8, take);
                }

                idx.AddRange(BuildIndexEntry(payload.Length, sector));
                sector += fileSectors;
            }

            File.WriteAllBytes(Path.Combine(dir, "main_file_cache.dat"), dat);
            File.WriteAllBytes(Path.Combine(dir, "main_file_cache.idx0"), idx.ToArray());
            return dir;
        }

        private static void DeleteDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception)
            {
            }
        }
    }
}
