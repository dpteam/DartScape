using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using DartScape.Client.Rendering;
using DartScape.Core.Diagnostics;
using DartScape.Game;

namespace DartScape.Client
{
    /// <summary>
    /// Client entry point.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The client accepts the same positional argument the launcher passes to the game:
    /// <c>--server host:port --name NAME --cache PATH</c>. Anything absent falls back to
    /// <c>client-config.ini</c>, so a user can double-click the exe and still log in by typing.
    /// </para>
    /// <para>
    /// A single-instance guard prevents the classic double-launch, where a second copy
    /// connects and kicks the first one off the world.
    /// </para>
    /// </remarks>
    public static class Program
    {
        private static Mutex _instanceMutex;

        [STAThread]
        public static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;

            Log.Configure("client", new LogOptions
            {
                Directory = Path.Combine(baseDir, "logs"),
                EchoToConsole = false,
                MinimumLevel = LogLevel.Information
            });
            Log.InstallCrashHandlers();

            try
            {
                return Run(args, baseDir);
            }
            catch (Exception ex)
            {
                Log.Exception("Client", ex, "Fatal client error");
                MessageBox.Show(
                    "DartScape could not start.\n\n" + ex.Message +
                    "\n\nDetails were written to the logs folder.",
                    "DartScape", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            finally
            {
                Log.Shutdown();
            }
        }

        private static int Run(string[] args, string baseDir)
        {
            // Single instance: a second client would fight the first for the session.
            bool created;
            _instanceMutex = new Mutex(true, "DartScape.Client.SingleInstance", out created);
            if (!created)
            {
                MessageBox.Show("DartScape is already running.", "DartScape",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }

            ClientConfig config = ClientConfig.Load(baseDir);
            ApplyArguments(args, config);

            LoadMap(config, baseDir);

            // Offline render mode: draw one frame and exit. Kept in the shipped binary
            // because it is the only way to inspect the renderer without a display, and
            // because CI uses it to prove the renderer does not throw.
            string shotPath = Environment.GetEnvironmentVariable("DARTSCAPE_SHOT");
            if (!string.IsNullOrEmpty(shotPath))
            {
                return RenderScreenshot(config, shotPath);
            }

            Log.Info("Client", "Starting against {0}:{1}.", config.Host, config.Port);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Keep an unhandled UI exception from killing the process silently.
            Application.ThreadException += (s, e) =>
            {
                Log.Exception("Client", e.Exception, "Unhandled UI exception");
                MessageBox.Show(
                    "An unexpected error occurred.\n\n" + e.Exception.Message +
                    "\n\nThe client will keep running; details are in the logs folder.",
                    "DartScape", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };

            using (var window = new GameWindow(config))
            {
                Application.Run(window);
            }

            Log.Info("Client", "Exited cleanly.");
            return 0;
        }

        /// <summary>
        /// Loads the world map from the cache, or leaves the procedural fallback in place.
        /// </summary>
        /// <remarks>
        /// The client reads the same cache the server does, from its own copy on disk. That is
        /// how both sides agree about where the walls are without the server sending map data:
        /// the map is part of the game, not part of the session.
        /// </remarks>
        private static void LoadMap(ClientConfig config, string baseDir)
        {
            string directory = string.IsNullOrEmpty(config.CacheDir)
                ? System.IO.Path.Combine(baseDir, "cache")
                : System.IO.Path.IsPathRooted(config.CacheDir)
                    ? config.CacheDir
                    : System.IO.Path.Combine(baseDir, config.CacheDir);

            try
            {
                DartScape.Game.WorldMap map = DartScape.Game.WorldMap.Open(directory);

                if (map == null)
                {
                    Log.Warning("Client", "No usable map in {0}; using procedural terrain.", directory);
                    return;
                }

                Rendering.Terrain.Map = map;
                ClientWorld.Definitions = map;

                // The client needs the same NPC and item definitions the server uses, because
                // it is the client that decides which menu option a click means. Loading them
                // from its own copy of the cache keeps the two in step without a protocol.
                DartScape.Game.Definitions.DefinitionLoader.Load(map.Store);

                Log.Info("Client", "Loaded {0} map regions from {1}.", map.RegionCount, directory);
            }
            catch (Exception ex)
            {
                Log.Exception("Client", ex, "Could not load the map from " + directory);
            }
        }

        /// <summary>
        /// Renders one frame of the world to a PNG and exits.
        /// </summary>
        /// <remarks>
        /// Uses a synthetic world rather than a live connection: the point is to exercise the
        /// renderer, so it needs terrain, props, entities and the interface all present, and
        /// it must work with no server running.
        /// </remarks>
        private static int RenderScreenshot(ClientConfig config, string path)
        {
            try
            {
                int startX = 3222;
                int startY = 3218;

                string at = Environment.GetEnvironmentVariable("DARTSCAPE_AT");
                if (!string.IsNullOrEmpty(at))
                {
                    int comma = at.IndexOf(',');
                    int ax, ay;

                    if (comma > 0
                        && int.TryParse(at.Substring(0, comma), out ax)
                        && int.TryParse(at.Substring(comma + 1), out ay))
                    {
                        startX = ax;
                        startY = ay;
                    }
                }

                var world = new ClientWorld();
                var me = new ClientPlayer
                {
                    Index = 1,
                    Name = "DartPower",
                    IsLocal = true,
                    X = startX,
                    Y = startY,
                    LastX = startX,
                    LastY = startY,
                    CombatLevel = 42,
                    Hitpoints = 34,
                    MaxHitpoints = 43,
                    AppearanceReceived = true
                };

                me.Colours[0] = 2;
                me.Colours[1] = 10;
                me.Colours[2] = 21;
                me.Colours[4] = 3;
                me.EquipmentIds[3] = 1;

                world.Players[1] = me;
                world.MyIndex = 1;
                world.ForceLocalPosition(startX, startY, 0);

                // Camera overrides for rendering fixtures: DARTSCAPE_ANGLE is degrees clockwise
                // from the default view, DARTSCAPE_ZOOM is the zoom factor. Without them the
                // screenshot uses the default camera, which is what the smoke test expects.
                string angleText = Environment.GetEnvironmentVariable("DARTSCAPE_ANGLE");
                double angleDegrees;
                if (!string.IsNullOrEmpty(angleText)
                    && double.TryParse(angleText, NumberStyles.Float, CultureInfo.InvariantCulture, out angleDegrees))
                {
                    world.CameraAngle = WorldInteraction.WrapAngle(angleDegrees * Math.PI / 180.0);
                }

                string zoomText = Environment.GetEnvironmentVariable("DARTSCAPE_ZOOM");
                double zoomFactor;
                if (!string.IsNullOrEmpty(zoomText)
                    && double.TryParse(zoomText, NumberStyles.Float, CultureInfo.InvariantCulture, out zoomFactor))
                {
                    world.CameraZoom = ClientWorld.ClampZoom(zoomFactor);
                }

                // A few NPCs at plausible offsets so the sorting and occlusion are exercised.
                int[] offsets = { 3, -2, -4, 5, 2, 6, -3, 4 };
                string[] names = { "Man", "Guard", "Chicken", "Goblin", "Farmer", "Woman", "Cow", "Guard" };
                int[] levels = { 0, 21, 1, 2, 0, 0, 0, 21 };

                for (int i = 0; i < offsets.Length; i++)
                {
                    int nx = startX + offsets[i];
                    int ny = startY + offsets[(i + 3) % offsets.Length];

                    // The screenshot is a fixture, not a live world, but it still has to obey
                    // the same rule: nothing stands in the river. A demo frame with people
                    // walking on water is a bug report waiting to happen.
                    if (!Rendering.Terrain.IsWater(nx, ny) && !Rendering.Terrain.IsWater(nx + 1, ny))
                    {
                        // Keep it.
                    }
                    else
                    {
                        nx = startX + offsets[i];
                        ny = startY - offsets[i];
                        if (Rendering.Terrain.IsWater(nx, ny)) continue;
                    }

                    var npc = new ClientNpc
                    {
                        Index = 100 + i,
                        Name = names[i],
                        CombatLevel = levels[i],
                        X = nx,
                        Y = ny,
                        LastX = nx,
                        LastY = ny,
                        Hitpoints = 10,
                        MaxHitpoints = 10
                    };

                    world.Npcs[npc.Index] = npc;
                }

                world.GroundItems.Add(new ClientGroundItem
                {
                    ItemId = 995, Amount = 12, X = startX - 2, Y = startY + 2, Plane = 0
                });

                for (int i = 0; i < 21; i++)
                {
                    world.BaseLevel[i] = 1;
                    world.CurrentLevel[i] = 1;
                }
                world.BaseLevel[3] = 43;
                world.BaseLevel[0] = 42;
                world.CurrentLevel[3] = 34;

                world.AddChatMessage("Welcome to DartScape.", 2);
                world.AddChatMessage("Type ::help for a list of commands.", 2);

                using (var framebuffer = new Framebuffer(GameWindow.CanvasWidth, GameWindow.CanvasHeight))
                using (var text = new FontRenderer())
                {
                    var renderer = new WorldRenderer(text);
                    var hud = new Hud(text);

                    // Interface fixtures: DARTSCAPE_UI=options opens the Options tab,
                    // =pause draws the game menu overlay, =menu draws a context menu,
                    // =login draws the login screen on its own (no world state needed).
                    // DARTSCAPE_ACTION sets the hover action shown in the top bar.
                    string ui = Environment.GetEnvironmentVariable("DARTSCAPE_UI") ?? string.Empty;
                    string actionText = Environment.GetEnvironmentVariable("DARTSCAPE_ACTION");

                    if (ui == "login")
                    {
                        framebuffer.FillRect(0, 0, GameWindow.CanvasWidth, GameWindow.CanvasHeight,
                            Framebuffer.Rgb(0, 0, 0));

                        // The name is rendered with enough characters to show the caret and
                        // cursor hint without pretending to hold a real session.
                        hud.DrawLogin(framebuffer, GameWindow.CanvasWidth, GameWindow.CanvasHeight,
                            "DartPower", "hunter2", "Welcome back.", false);

                        framebuffer.SavePng(path);
                        Console.WriteLine("Rendered " + path);
                        return 0;
                    }

                    int viewWidth = GameWindow.CanvasWidth - Hud.SidebarWidth;
                    int viewHeight = GameWindow.CanvasHeight - Hud.ChatHeight;

                    framebuffer.FillRect(0, 0, GameWindow.CanvasWidth, GameWindow.CanvasHeight,
                        Framebuffer.Rgb(20, 26, 20));

                    if (ui == "options") world.Tab = 5;

                    // Pose fixture: walk / run / idle put the local player mid-stride so the
                    // animator can be inspected. DARTSCAPE_INTERP chooses where in the step the
                    // sprite is frozen (0.25 shows the legs at full stride).
                    double interp = 0.5;
                    string interpText = Environment.GetEnvironmentVariable("DARTSCAPE_INTERP");
                    double interpValue;
                    if (!string.IsNullOrEmpty(interpText)
                        && double.TryParse(interpText, NumberStyles.Float, CultureInfo.InvariantCulture, out interpValue))
                    {
                        if (interpValue < 0) interpValue = 0;
                        if (interpValue > 1) interpValue = 1;
                        interp = interpValue;
                    }

                    string pose = Environment.GetEnvironmentVariable("DARTSCAPE_POSE") ?? string.Empty;
                    if (pose == "walk" || pose == "run")
                    {
                        if (pose == "run")
                        {
                            world.RunEnabled = true;
                            world.RunEnergy = 8000;
                        }

                        // Two tiles so the player is genuinely mid-path, never at rest.
                        world.SetLocalPath(new List<Position>
                        {
                            new Position(startX + 1, startY, 0),
                            new Position(startX + 2, startY, 0)
                        }, DartScape.Core.TimeUtil.MonotonicMs());
                    }

                    // Feedback fixture: DARTSCAPE_OVERLAY draws one of the interaction states —
                    // hover / blocked / marker / blockedmarker / path / entity — on top of the
                    // scene so the pixels can be inspected without a live cursor.
                    WorldOverlay overlay = null;
                    string overlayName = Environment.GetEnvironmentVariable("DARTSCAPE_OVERLAY") ?? string.Empty;

                    if (overlayName.Length > 0)
                    {
                        overlay = new WorldOverlay();

                        switch (overlayName)
                        {
                            case "hover":
                                overlay.HoverVisible = true;
                                overlay.HoverTileX = startX + 2;
                                overlay.HoverTileY = startY - 1;
                                overlay.HoverBlocked = false;
                                break;

                            case "blocked":
                                overlay.HoverVisible = true;
                                overlay.HoverTileX = startX + 2;
                                overlay.HoverTileY = startY - 1;
                                overlay.HoverBlocked = true;
                                break;

                            case "marker":
                                overlay.MarkerVisible = true;
                                overlay.MarkerTileX = startX + 2;
                                overlay.MarkerTileY = startY + 2;
                                overlay.MarkerBlocked = false;
                                overlay.MarkerAgeSeconds = 0.25;
                                break;

                            case "blockedmarker":
                                overlay.MarkerVisible = true;
                                overlay.MarkerTileX = startX + 2;
                                overlay.MarkerTileY = startY + 2;
                                overlay.MarkerBlocked = true;
                                overlay.MarkerAgeSeconds = 0.6;
                                break;

                            case "path":
                                overlay.Path = new List<Position>
                                {
                                    new Position(startX + 1, startY, 0),
                                    new Position(startX + 2, startY, 0),
                                    new Position(startX + 3, startY, 0),
                                    new Position(startX + 4, startY, 0),
                                    new Position(startX + 5, startY - 1, 0)
                                };
                                break;

                            case "entity":
                                overlay.HoverVisible = true;
                                overlay.HoverTileX = startX + 2;
                                overlay.HoverTileY = startY - 1;
                                overlay.HoverEntity = world.Npcs[100];
                                break;
                        }
                    }

                    renderer.Draw(framebuffer, world, 0, 0, viewWidth, viewHeight, interp, overlay);
                    LoginRect minimapBounds = Hud.MinimapBounds(viewWidth);
                    renderer.DrawMinimap(framebuffer, world, minimapBounds.X, minimapBounds.Y, minimapBounds.Width);
                    hud.Draw(framebuffer, world, GameWindow.CanvasWidth, GameWindow.CanvasHeight, null,
                        string.IsNullOrEmpty(actionText) ? null : actionText);

                    if (ui == "pause")
                    {
                        hud.DrawPause(framebuffer, GameWindow.CanvasWidth, GameWindow.CanvasHeight);
                    }
                    else if (ui == "menu")
                    {
                        var entries = new List<MenuEntry>
                        {
                            new MenuEntry { Text = "Talk-to Man", Kind = MenuKind.NpcAction },
                            MenuEntry.Walk(startX + 1, startY),
                            MenuEntry.Cancel()
                        };

                        ContextMenuGeometry geometry = hud.MeasureContextMenu(entries, 300, 140,
                            GameWindow.CanvasWidth, GameWindow.CanvasHeight);
                        hud.DrawContextMenu(framebuffer, entries, geometry, 320,
                            140 + geometry.HeaderHeight + 4);
                    }

                    framebuffer.SavePng(path);
                }

                Console.WriteLine("Rendered " + path);
                return 0;
            }
            catch (Exception ex)
            {
                Log.Exception("Client", ex, "Screenshot render failed");
                Console.Error.WriteLine("Render failed: " + ex.Message);
                return 1;
            }
        }

        /// <summary>Applies <c>--flag value</c> pairs over the config file.</summary>
        internal static void ApplyArguments(string[] args, ClientConfig config)
        {
            if (args == null) return;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                string value = i + 1 < args.Length ? args[i + 1] : null;

                switch (arg.ToLowerInvariant())
                {
                    case "--server":
                    case "-s":
                        if (value == null) break;
                        int colon = value.LastIndexOf(':');
                        if (colon > 0)
                        {
                            config.Host = value.Substring(0, colon);
                            int port;
                            if (int.TryParse(value.Substring(colon + 1), out port)) config.Port = port;
                        }
                        else
                        {
                            config.Host = value;
                        }
                        i++;
                        break;

                    case "--name":
                    case "-n":
                        if (value != null) { config.Name = value; i++; }
                        break;

                    case "--password":
                    case "-p":
                        if (value != null) { config.Password = value; i++; }
                        break;

                    case "--cache":
                        if (value != null) { config.CacheDir = value; i++; }
                        break;

                    case "--theme":
                        // Theme stays a choice of three; anything else is a config typo.
                        if (value != null) { config.Theme = ClientConfig.NormaliseTheme(value); i++; }
                        break;

                    case "--sound":
                        if (value != null) { bool b; if (TryParseFlag(value, out b)) config.SoundEnabled = b; i++; }
                        break;

                    case "--music":
                        if (value != null) { bool b; if (TryParseFlag(value, out b)) config.MusicEnabled = b; i++; }
                        break;

                    case "--width":
                        if (value != null) { int w; if (int.TryParse(value, out w)) config.Width = Math.Max(640, w); i++; }
                        break;

                    case "--height":
                        if (value != null) { int h; if (int.TryParse(value, out h)) config.Height = Math.Max(480, h); i++; }
                        break;

                    case "--at":
                        // Renders the screenshot at a specific tile instead of the spawn point.
                        // The only way to inspect an arbitrary part of the world without walking
                        // there, which matters when the bug is a cliff three regions away.
                        if (value != null)
                        {
                            int comma = value.IndexOf(',');
                            int ax, ay;

                            if (comma > 0
                                && int.TryParse(value.Substring(0, comma), out ax)
                                && int.TryParse(value.Substring(comma + 1), out ay))
                            {
                                Environment.SetEnvironmentVariable("DARTSCAPE_AT", ax + "," + ay);
                            }

                            i++;
                        }
                        break;

                    case "--smoke":
                        // Used by CI: draw one frame and exit 0. It is an alias of the offline
                        // screenshot path; the old DARTSCAPE_SMOKE variable was read nowhere,
                        // so the flag opened a normal window and hung.
                        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DARTSCAPE_SHOT")))
                        {
                            Environment.SetEnvironmentVariable("DARTSCAPE_SHOT",
                                Path.Combine(Path.GetTempPath(), "dartscape-smoke.png"));
                        }
                        break;

                    case "--screenshot":
                        // Renders one frame offline and writes it to a PNG. Used to inspect the
                        // renderer without a display, and by CI to catch a renderer that throws.
                        if (value != null) { Environment.SetEnvironmentVariable("DARTSCAPE_SHOT", value); i++; }
                        break;

                    case "--version":
                        Console.WriteLine("DartScape client 0.1.0");
                        Environment.Exit(0);
                        break;
                }
            }
        }

        /// <summary>Parses the <c>true</c>/<c>false</c>/<c>1</c>/<c>0</c> spellings the launcher uses.</summary>
        private static bool TryParseFlag(string value, out bool result)
        {
            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                result = true;
                return true;
            }

            if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                result = false;
                return true;
            }

            result = false;
            return false;
        }
    }
}
