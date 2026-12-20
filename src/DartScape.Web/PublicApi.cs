using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using DartScape.Core;
using DartScape.Core.Diagnostics;
using DartScape.Game;
using DartScape.Game.Data;
using DartScape.Game.Definitions;
using DartScape.Web.Http;

namespace DartScape.Web
{
    /// <summary>
    /// The public JSON API, served on the status port.
    /// </summary>
    /// <remarks>
    /// Nothing here exposes anything an anonymous visitor should not see: no addresses, no
    /// account identifiers, no session data. The player list is capped and contains only
    /// what the status page renders. Every endpoint is read-only and answers 405 to
    /// anything but GET/HEAD.
    /// </remarks>
    public static class PublicApi
    {
        private const int MaxPlayersListed = 50;
        private const int MaxEventsListed = 20;
        private const int RecentLoginWindow = 100;

        private static readonly string[] NoNews = new string[0];
        private static readonly object NewsSync = new object();
        private static string[] _newsItems;
        private static DateTime _newsStampUtc = DateTime.MinValue;
        private static long _newsLength = -1;
        private static string _newsPath;

        /// <summary>Handles a public API request. Returns <c>false</c> when the path is unknown.</summary>
        public static bool Handle(World world, ServerConfig config, PlayerStore store,
            HttpRequest request, HttpResponse response, string clientIp,
            Func<bool> relayOnline = null, Func<string> restartReason = null)
        {
            if (!IsReadMethod(request.Method))
            {
                response.SetHeader("Allow", "GET, HEAD");
                response.Error(405, "bad-request", "This endpoint is read-only; use GET.");
                return true;
            }

            string path = request.Path.ToLowerInvariant();

            switch (path)
            {
                case "/api/health":
                    Health(world, config, response);
                    return true;

                case "/api/status":
                    Status(world, config, store, response, relayOnline, restartReason);
                    return true;

                case "/api/worlds":
                    Worlds(world, config, response);
                    return true;

                case "/api/hiscore":
                    Hiscore(world, request, response);
                    return true;

                case "/api/news":
                    News(config, response);
                    return true;

                default:
                    return false;
            }
        }

        private static bool IsReadMethod(string method)
        {
            return string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
        }

        private static void Health(World world, ServerConfig config, HttpResponse response)
        {
            var json = new JsonBuilder(200);
            json.BeginObject()
                .Prop("ok", true)
                .Prop("name", config.Name)
                .Prop("version", "0.1.0")
                .Prop("role", "public")
                .Prop("uptimeSec", (long)world.Uptime.TotalSeconds)
                .EndObject();

            response.Json(json.ToString());
        }

        private static void Status(World world, ServerConfig config, PlayerStore store, HttpResponse response,
            Func<bool> relayOnline, Func<string> restartReason)
        {
            List<Player> online = world.OnlinePlayers();

            bool relayUp;
            try { relayUp = relayOnline != null ? relayOnline() : false; }
            catch (Exception) { relayUp = false; }

            string restart;
            try { restart = restartReason != null ? restartReason() : null; }
            catch (Exception) { restart = null; }

            if (restart == null) restart = "unknown";

            var json = new JsonBuilder(4096);

            json.BeginObject()
                .Prop("ok", true)
                .Prop("name", config.Name)
                .Prop("version", "0.1.0")
                .Prop("revision", config.Revision)
                .Prop("startedAt", TimeUtil.ToUnix(world.StartedUtc))
                .Prop("uptimeSec", (long)world.Uptime.TotalSeconds);

            // --- world -------------------------------------------------------
            json.Name("world").BeginObject()
                .Prop("name", config.Name)
                .Prop("region", config.Region)
                .Prop("members", config.Members)
                .Prop("playersOnline", online.Count)
                .Prop("playersMax", config.MaxPlayers)
                .Prop("accountsTotal", store == null ? 0 : store.AccountCount)
                .Prop("ticksPerSecond", Math.Round(world.TicksPerSecond, 3))
                .Prop("averageTickMs", Math.Round(world.AverageTickMs, 2))
                .EndObject();

            // --- server ------------------------------------------------------
            json.Name("server").BeginObject()
                .Prop("online", true)
                .Prop("gamePort", config.Port)
                .Prop("webPort", config.WebPort)
                .Prop("relayPort", config.RelayPort)
                .Prop("relayOnline", relayUp)
                .Prop("publicAddress", config.PublicHost)
                .Prop("lastRestartReason", restart)
                .EndObject();

            // --- players -----------------------------------------------------
            json.Name("players").BeginArray();

            int listed = Math.Min(online.Count, MaxPlayersListed);
            for (int i = 0; i < listed; i++)
            {
                Player player = online[i];
                json.BeginObject()
                    .Prop("name", player.Name)
                    .Prop("combat", player.CombatLevel)
                    .Prop("totalLevel", player.TotalLevel)
                    .Prop("world", 1)
                    .Prop("privilege", player.Privilege)
                    .EndObject();
            }

            json.EndArray();

            // --- skill totals ------------------------------------------------
            json.Name("skillTotals").BeginArray();

            var totals = new long[Skills.Count];
            for (int i = 0; i < online.Count; i++)
            {
                for (int skill = 0; skill < Skills.Count; skill++) totals[skill] += online[i].BaseLevel[skill];
            }

            for (int skill = 0; skill < Skills.Count; skill++)
            {
                json.BeginObject()
                    .Prop("skill", Skills.Names[skill])
                    .Prop("total", totals[skill])
                    .EndObject();
            }

            json.EndArray();

            // --- events ------------------------------------------------------
            json.Name("events").BeginArray();

            World.WorldEvent[] events = world.RecentEvents(MaxEventsListed);
            foreach (World.WorldEvent entry in events)
            {
                json.BeginObject()
                    .Prop("seq", entry.Seq)
                    .Prop("at", entry.At)
                    .Prop("kind", entry.Kind)
                    .Prop("text", entry.Text)
                    .EndObject();
            }

            json.EndArray();

            // The name says what the number is: count of login events in the rolling
            // recent-events feed (at most 100 entries), not a 24-hour counter. A real
            // 24-hour figure needs a counter in the world, not a sample of the feed.
            json.Prop("recentLogins", CountRecentLogins(world));
            json.EndObject();

            response.Json(json.ToString());
        }

        /// <summary>Counts login entries in the rolling event feed.</summary>
        private static int CountRecentLogins(World world)
        {
            World.WorldEvent[] events = world.RecentEvents(RecentLoginWindow);
            int count = 0;

            foreach (World.WorldEvent entry in events)
            {
                if (entry.Kind == "login") count++;
            }
            return count;
        }

        private static void Worlds(World world, ServerConfig config, HttpResponse response)
        {
            var json = new JsonBuilder(512);

            json.BeginObject().Prop("ok", true).Name("worlds").BeginArray();

            json.BeginObject()
                .Prop("id", 1)
                .Prop("name", config.Name)
                .Prop("address", config.PublicHost)
                .Prop("port", config.Port)
                .Prop("players", world.PlayerCount)
                .Prop("max", config.MaxPlayers)
                .Prop("members", config.Members)
                .Prop("region", config.Region)
                .Prop("online", true)
                .Prop("pingMs", 0)
                .EndObject();

            json.EndArray().EndObject();

            response.Json(json.ToString());
        }

        private static void Hiscore(World world, HttpRequest request, HttpResponse response)
        {
            string skillName = request.QueryString("skill", "overall");
            int limit = request.QueryInt("limit", 25);

            if (limit < 1) limit = 1;
            if (limit > 100) limit = 100;

            int skill = -1;
            if (!string.Equals(skillName, "overall", StringComparison.OrdinalIgnoreCase))
            {
                skill = Skills.IndexOf(skillName);
                if (skill < 0)
                {
                    response.Error(400, "bad-request", "Unknown skill: " + skillName);
                    return;
                }
            }

            // Rank online players only. A persistent hiscore table is a pipeline item;
            // until then this is honest about what it is.
            List<Player> online = world.OnlinePlayers();
            online.Sort((a, b) =>
            {
                if (skill < 0)
                {
                    long xpA = a.TotalExperience;
                    long xpB = b.TotalExperience;
                    return xpB.CompareTo(xpA);
                }
                return b.Experience[skill].CompareTo(a.Experience[skill]);
            });

            var json = new JsonBuilder(1024);
            json.BeginObject()
                .Prop("ok", true)
                .Prop("skill", skillName.ToLowerInvariant())
                .Name("entries").BeginArray();

            int count = Math.Min(limit, online.Count);
            for (int i = 0; i < count; i++)
            {
                Player player = online[i];

                json.BeginObject()
                    .Prop("rank", i + 1)
                    .Prop("name", player.Name)
                    .Prop("level", skill < 0 ? player.TotalLevel : player.BaseLevel[skill])
                    .Prop("xp", skill < 0 ? player.TotalExperience : player.Experience[skill])
                    .EndObject();
            }

            json.EndArray().EndObject();
            response.Json(json.ToString());
        }

        // -- news -------------------------------------------------------------

        private static void News(ServerConfig config, HttpResponse response)
        {
            string[] items = LoadNews(config);

            var json = new JsonBuilder(2048);
            json.BeginObject().Prop("ok", true).Name("items").BeginArray();

            for (int i = 0; i < items.Length; i++) json.Raw(items[i]);

            json.EndArray().EndObject();
            response.Json(json.ToString());
        }

        /// <summary>
        /// Reads <c>data/news.json</c>, validating and sorting it, with a stat-based cache.
        /// </summary>
        /// <remarks>
        /// The file used to be read on every request and its contents spliced between the
        /// nearest brackets, so a malformed or non-array file produced broken JSON and a
        /// valid file came out in whatever order it was written. Parsing once per file
        /// change and ordering by <c>at</c> descending fixes both and stops a poll from
        /// hitting the disk each time.
        /// </remarks>
        private static string[] LoadNews(ServerConfig config)
        {
            string path;
            DateTime stamp;
            long length;

            try
            {
                path = config.Resolve(Path.Combine(config.DataDir, "news.json"));
                var info = new FileInfo(path);
                if (!info.Exists) return NoNews;

                stamp = info.LastWriteTimeUtc;
                length = info.Length;
            }
            catch (Exception ex)
            {
                Log.Debug("Web", "Could not stat news: {0}", ex.Message);
                return NoNews;
            }

            lock (NewsSync)
            {
                if (_newsItems != null &&
                    string.Equals(_newsPath, path, StringComparison.OrdinalIgnoreCase) &&
                    _newsStampUtc == stamp &&
                    _newsLength == length)
                {
                    return _newsItems;
                }
            }

            string text;
            try
            {
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Log.Warning("Web", "Could not read news: {0}", ex.Message);
                return NoNews;
            }

            string[] parsed = ParseNews(text);

            if (parsed.Length == 0 && text.Trim() != "[]")
            {
                Log.Warning("Web", "Ignoring malformed {0}: expected a JSON array of objects.", path);
            }

            lock (NewsSync)
            {
                _newsPath = path;
                _newsStampUtc = stamp;
                _newsLength = length;
                _newsItems = parsed;
            }

            return parsed;
        }

        /// <summary>
        /// Parses a JSON array of objects, newest first (by <c>at</c>).
        /// Returns an empty array when <paramref name="text"/> is not a valid array.
        /// </summary>
        /// <remarks>
        /// The items are passed through verbatim, so they are only accepted after the
        /// scanner has verified that each one is a complete JSON object with proper
        /// strings; anything else could close the array and inject fields into the
        /// response. Ordering is by <c>at</c> descending with file order as tie-break.
        /// </remarks>
        public static string[] ParseNews(string text)
        {
            if (string.IsNullOrEmpty(text)) return NoNews;

            List<string> items;
            if (!TrySplitArray(text, out items)) return NoNews;
            if (items.Count == 0) return NoNews;

            int count = items.Count;
            var ats = new long[count];
            var order = new int[count];

            for (int i = 0; i < count; i++)
            {
                ats[i] = ReadAt(items[i]);
                order[i] = i;
            }

            Array.Sort(order, (a, b) =>
            {
                int byTime = ats[b].CompareTo(ats[a]);
                return byTime != 0 ? byTime : a.CompareTo(b);
            });

            var sorted = new string[count];
            for (int i = 0; i < count; i++) sorted[i] = items[order[i]];
            return sorted;
        }

        private static long ReadAt(string item)
        {
            string raw = JsonReader.GetString(item, "at", null);
            long at;
            return raw != null && long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out at)
                ? at
                : 0;
        }

        /// <summary>
        /// Verifies that <paramref name="text"/> is a JSON array of objects and returns
        /// each top-level object's raw source.
        /// </summary>
        private static bool TrySplitArray(string text, out List<string> items)
        {
            items = new List<string>();

            int i = 0;
            SkipWhitespace(text, ref i);

            if (i >= text.Length || text[i] != '[') return false;
            i++;

            SkipWhitespace(text, ref i);

            if (i < text.Length && text[i] == ']')
            {
                i++;
                SkipWhitespace(text, ref i);
                return i == text.Length;
            }

            while (true)
            {
                SkipWhitespace(text, ref i);
                if (i >= text.Length || text[i] != '{') return false;

                int start = i;
                if (!SkipObject(text, ref i)) return false;

                items.Add(text.Substring(start, i - start));

                SkipWhitespace(text, ref i);
                if (i >= text.Length) return false;

                if (text[i] == ',')
                {
                    i++;
                    continue;
                }

                if (text[i] == ']')
                {
                    i++;
                    break;
                }

                return false;
            }

            SkipWhitespace(text, ref i);
            return i == text.Length;
        }

        private static bool SkipObject(string text, ref int i)
        {
            if (i >= text.Length || text[i] != '{') return false;

            int depth = 0;

            while (i < text.Length)
            {
                char c = text[i];

                if (c == '"')
                {
                    if (!SkipString(text, ref i)) return false;
                    continue;
                }

                if (c < 0x20) return false;      // raw control characters are invalid in JSON

                if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']')
                {
                    depth--;
                    if (depth < 0) return false;
                    if (depth == 0)
                    {
                        i++;
                        return c == '}';
                    }
                }

                i++;
            }

            return false;
        }

        private static bool SkipString(string text, ref int i)
        {
            i++;      // opening quote

            while (i < text.Length)
            {
                char c = text[i];

                if (c == '\\')
                {
                    i += 2;
                    continue;
                }

                if (c < 0x20) return false;

                if (c == '"')
                {
                    i++;
                    return true;
                }

                i++;
            }

            return false;
        }

        private static void SkipWhitespace(string text, ref int i)
        {
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t' || text[i] == '\r' || text[i] == '\n'))
            {
                i++;
            }
        }
    }
}
