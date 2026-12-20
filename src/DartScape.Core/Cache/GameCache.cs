using System;
using DartScape.Core.Diagnostics;
using System.Collections.Generic;

namespace DartScape.Core.Cache
{
    /// <summary>
    /// Everything the game needs from a 317 cache: the world map, floor colours and object
    /// definitions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The three live in different places and each needs its own dance to reach: the map is
    /// numbered by slot and needs the <c>map_index</c> table to be usable at all, and the
    /// configs are buried inside a named archive. This class hides all of that behind
    /// <see cref="TryGetRegion"/>, so nothing downstream has to know the cache's layout.
    /// </para>
    /// <para>
    /// Opening is best-effort. A missing or unreadable cache leaves the properties empty rather
    /// than throwing, because the game can still run on procedural terrain — it just does not
    /// look like RuneScape.
    /// </para>
    /// </remarks>
    public sealed class GameCache : IDisposable
    {
        private const int ConfigStore = 0;
        private const int MapStore = 4;

        private readonly FileStore _store;
        private readonly Dictionary<long, Landscape> _regions = new Dictionary<long, Landscape>(64);
        private readonly object _sync = new object();

        // Fast path for the last region asked for. The renderer resolves a region several
        // thousand times per frame (four corners per tile, plus the minimap), and taking a lock
        // for each of those is measurable. An immutable pair in a single volatile field keeps a
        // concurrent reader from pairing the new key with the previous region.
        private sealed class RegionCacheEntry
        {
            public readonly long Key;
            public readonly Landscape Region;

            public RegionCacheEntry(long key, Landscape region)
            {
                Key = key;
                Region = region;
            }
        }

        private volatile RegionCacheEntry _lastRegion;

        /// <summary>Region table, empty when the cache could not be read.</summary>
        public MapIndex Map { get; private set; }

        /// <summary>Floor and ground definitions, empty when unavailable.</summary>
        public FloorDefinitionSet Floors { get; private set; }

        /// <summary>Object definitions, empty when unavailable.</summary>
        public ObjectDefinitionSet Objects { get; private set; }


        /// <summary>True when the world map is available.</summary>
        public bool HasMap
        {
            get { return Map != null && Map.Count > 0; }
        }

        private GameCache(FileStore store)
        {
            _store = store;
            Map = new MapIndex();
            Floors = FloorDefinitionSet.Empty;
            Objects = ObjectDefinitionSet.Empty;
        }

        /// <summary>
        /// Opens a cache directory and loads its tables.
        /// </summary>
        /// <returns><c>null</c> when the directory holds no cache.</returns>
        public static GameCache Open(string directory)
        {
            FileStore store = FileStore.Open(directory);
            if (store == null) return null;

            var cache = new GameCache(store);
            cache.LoadConfigs();

            return cache;
        }

        /// <summary>
        /// Reads the config tables: <c>map_index</c>, <c>flo.dat</c> and <c>loc.dat</c>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Each table sits inside a named archive in store 0, and the archive is addressed by a
        /// hash of its file name rather than by position. The store-0 slot holding a given table
        /// is not fixed across cache revisions, so every archive is probed instead of assuming
        /// one — and in this cache the tables are <em>not all in the same archive</em>: the
        /// landscape table lives in one slot and the floor and object tables in another.
        /// </para>
        /// <para>
        /// That is why the loop must run to the end of the store rather than stopping at the
        /// first archive that yields something. Stopping early looks harmless and silently costs
        /// the whole world map: the first archive provides floors and objects, the loop exits,
        /// and <c>map_index</c> is never read, so the game falls back to procedural terrain with
        /// no error anywhere. Each table is therefore filled once — the first successful parse of
        /// that table wins — and the loop continues until all three are found.
        /// </para>
        /// </remarks>
        private void LoadConfigs()
        {
            int count = _store.GetFileCount(ConfigStore);

            bool haveMap = false;
            bool haveFloors = false;
            bool haveObjects = false;

            for (int slot = 0; slot < count; slot++)
            {
                if (haveMap && haveFloors && haveObjects) break;

                byte[] payload = _store.Read(ConfigStore, slot);
                if (payload == null || payload.Length < 16) continue;

                Archive archive;

                try
                {
                    archive = Archive.Parse(payload);
                }
                catch (Exception)
                {
                    continue;
                }

                if (archive == null || archive.Count == 0) continue;

                if (!haveMap)
                {
                    byte[] mapIndex = GetFromArchive(archive, "map_index");

                    if (mapIndex != null)
                    {
                        try
                        {
                            MapIndex parsed = MapIndex.Parse(mapIndex);

                            if (parsed != null && parsed.Count > 0)
                            {
                                Map = parsed;
                                haveMap = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warning("Cache", "map_index is malformed: {0}", ex.Message);
                        }
                    }
                }

                if (!haveFloors)
                {
                    byte[] floors = GetFromArchive(archive, "flo.dat");

                    if (floors != null)
                    {
                        try
                        {
                            FloorDefinitionSet parsed = FloorDefinitionSet.Parse(floors);

                            if (parsed != null && parsed.Count > 0)
                            {
                                Floors = parsed;
                                haveFloors = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warning("Cache", "flo.dat is malformed: {0}", ex.Message);
                        }
                    }
                }

                if (!haveObjects)
                {
                    byte[] locIndex = GetFromArchive(archive, "loc.idx");
                    byte[] locData = GetFromArchive(archive, "loc.dat");

                    if (locIndex != null && locData != null)
                    {
                        try
                        {
                            ObjectDefinitionSet parsed = ObjectDefinitionSet.Parse(locIndex, locData);

                            if (parsed != null && parsed.Count > 0)
                            {
                                Objects = parsed;
                                haveObjects = true;
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Warning("Cache", "loc.idx/loc.dat is malformed: {0}", ex.Message);
                        }
                    }
                }
            }

            Log.Info("Cache", "Map regions: {0}, floors: {1}, objects: {2}.",
                Map.Count, Floors.Count, Objects.Count);
        }

        private static byte[] GetFromArchive(Archive archive, string name)
        {
            int index = archive.IndexOf(name);
            if (index < 0) return null;

            try
            {
                return archive.GetFile(index);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The underlying file store, for loaders that need raw access.
        /// </summary>
        /// <remarks>
        /// Exposed so the game layer's definition loader can read the config archives itself
        /// rather than this class duplicating every format it parses.
        /// </remarks>
        public FileStore Store
        {
            get { return _store; }
        }

        /// <summary>
        /// Loads a 64x64 region, or returns <c>null</c> when the cache does not have it.
        /// </summary>
        /// <remarks>
        /// Regions are cached: a player standing still asks for the same one every frame, and
        /// decompressing a landscape file is not cheap. The cache is bounded by
        /// <see cref="ClearRegions"/>, which the caller can call after a region change.
        /// </remarks>
        public Landscape TryGetRegion(int regionX, int regionY)
        {
            // Unambiguous key: unlike the old (regionX << 8) | (regionY & 0xFF), a negative
            // regionY cannot alias a real region row 255. Region coordinates are small, but
            // WorldMap.RegionOf uses a signed shift, so negative coordinates do occur.
            long key = ((long)regionX << 32) | (uint)regionY;

            RegionCacheEntry last = _lastRegion;
            if (last != null && last.Key == key) return last.Region;

            lock (_sync)
            {
                Landscape cached;
                if (_regions.TryGetValue(key, out cached))
                {
                    _lastRegion = new RegionCacheEntry(key, cached);
                    return cached;
                }
            }

            MapIndexEntry entry;
            if (!Map.TryGet(regionX, regionY, out entry)) return null;

            byte[] terrain = Gzip.Decompress(_store.Read(MapStore, entry.TerrainFileId));
            if (terrain == null) return null;

            byte[] objects = Gzip.Decompress(_store.Read(MapStore, entry.ObjectFileId));

            Landscape landscape = Landscape.Parse(terrain, objects, regionX, regionY);
            if (landscape == null) return null;

            lock (_sync)
            {
                // Bounded so a long session that walks the whole world does not hold every
                // region in memory for ever. Clearing wholesale is crude but the reload is a
                // decompress, not a network fetch.
                if (_regions.Count >= 64)
                {
                    _regions.Clear();
                    _lastRegion = null;
                }

                _regions[key] = landscape;
            }

            _lastRegion = new RegionCacheEntry(key, landscape);

            return landscape;
        }

        /// <summary>Drops every cached region.</summary>
        public void ClearRegions()
        {
            lock (_sync)
            {
                _regions.Clear();
                _lastRegion = null;
            }
        }

        /// <summary>Releases the underlying files.</summary>
        public void Dispose()
        {
            if (_store != null) _store.Dispose();
        }
    }
}
