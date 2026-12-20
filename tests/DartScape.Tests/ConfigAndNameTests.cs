using System;
using System.IO;
using System.Text;
using DartScape.Client;
using DartScape.Core.Configuration;
using DartScape.Core.Protocol;
using DartScape.Game;
using DartScape.Game.Data;

namespace DartScape.Tests
{
    /// <summary>
    /// Regression tests for the split configuration files (server-config.ini /
    /// client-config.ini) and for preserving a player's display-name casing.
    /// </summary>
    public static class ConfigAndNameTests
    {
        public static void Run()
        {
            Harness.Section("Config split and name casing");
            ConfigSplitTests();
            NameCasingTests();
        }

        private static string TempDirectory(string prefix)
        {
            string dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDelete(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception) { }
        }

        private static void ConfigSplitTests()
        {
            Harness.Test("server reads server-config.ini and ignores legacy config.ini when both exist", () =>
            {
                string dir = TempDirectory("dartscape-cfg-server");
                try
                {
                    File.WriteAllText(Path.Combine(dir, "config.ini"), "[server]\nport = 44440\n", Encoding.UTF8);
                    File.WriteAllText(Path.Combine(dir, "server-config.ini"), "[server]\nport = 44441\n", Encoding.UTF8);

                    ServerConfig config = ServerConfig.Load(dir);
                    Harness.Equal(44441, config.Port, "new server-config.ini wins");
                    Harness.True(config.ConfigPath.EndsWith("server-config.ini", StringComparison.OrdinalIgnoreCase),
                        "config path points at the split file");
                }
                finally { TryDelete(dir); }
            });

            Harness.Test("server falls back to legacy config.ini when server-config.ini is absent", () =>
            {
                string dir = TempDirectory("dartscape-cfg-server-legacy");
                try
                {
                    File.WriteAllText(Path.Combine(dir, "config.ini"), "[server]\nport = 44442\n", Encoding.UTF8);

                    ServerConfig config = ServerConfig.Load(dir);
                    Harness.Equal(44442, config.Port, "legacy port is still read");
                    Harness.True(config.ConfigPath.EndsWith("config.ini", StringComparison.OrdinalIgnoreCase),
                        "config path points at the legacy file");
                    Harness.False(File.Exists(Path.Combine(dir, "server-config.ini")),
                        "loading does not silently create a second file");
                }
                finally { TryDelete(dir); }
            });

            Harness.Test("client reads client-config.ini and falls back to legacy config.ini", () =>
            {
                string dir = TempDirectory("dartscape-cfg-client");
                try
                {
                    File.WriteAllText(Path.Combine(dir, "client-config.ini"),
                        "[client]\nhost = play.example\nport = 44001\ntheme = dark\nwidth = 800\nheight = 600\n",
                        Encoding.UTF8);
                    File.WriteAllText(Path.Combine(dir, "config.ini"),
                        "[client]\nhost = legacy.example\nport = 44002\n", Encoding.UTF8);

                    ClientConfig config = ClientConfig.Load(dir);
                    Harness.Equal("play.example", config.Host, "new client-config.ini wins");
                    Harness.Equal(44001, config.Port, "client port from split file");
                    Harness.Equal("dark", config.Theme, "theme from split file");
                    Harness.Equal(800, config.Width, "width from split file");
                    Harness.Equal(600, config.Height, "height from split file");
                }
                finally { TryDelete(dir); }

                string legacy = TempDirectory("dartscape-cfg-client-legacy");
                try
                {
                    File.WriteAllText(Path.Combine(legacy, "config.ini"),
                        "[client]\nhost = legacy.example\nport = 44002\ntheme = oled\n", Encoding.UTF8);

                    ClientConfig config = ClientConfig.Load(legacy);
                    Harness.Equal("legacy.example", config.Host, "legacy host is still read");
                    Harness.Equal(44002, config.Port, "legacy client port");
                    Harness.Equal("oled", config.Theme, "legacy theme");
                }
                finally { TryDelete(legacy); }
            });
        }

        private static void NameCasingTests()
        {
            Harness.Test("DisplayName preserves the case the player typed", () =>
            {
                Harness.Equal("DartPower", TextEncoding.DisplayName("DartPower"), "mixed case");
                Harness.Equal("DartPower", TextEncoding.DisplayName("  DartPower  "), "trimmed");
                Harness.Equal("dartpower", TextEncoding.NormaliseName("DartPower"), "lookup key stays lowercase");
            });

            Harness.Test("login keeps entered casing and corrects an old stored display name", () =>
            {
                string dir = TempDirectory("dartscape-name-case");
                try
                {
                    var config = new ServerConfig { DataDir = dir, StartX = 3222, StartY = 3218, StartPlane = 0 };
                    var store = new PlayerStore(config);

                    bool created;
                    AccountFailure failure;
                    Player player = store.LoadOrCreate("DartPower", "secret", out created, out failure);
                    Harness.NotNull(player, "registered player");
                    Harness.True(created, "account created");
                    Harness.Equal("DartPower", player.Name, "display name keeps case");
                    Harness.Equal("dartpower", player.NameKey, "lookup key is lowercase");

                    // Mimic a character saved by the old title-casing code.
                    player.Name = "Dartpower";
                    Harness.True(store.Save(player), "saved old-cased character");
                    string charPath = Path.Combine(dir, "characters", "dartpower.ini");
                    string accountPath = Path.Combine(dir, "accounts", "dartpower.ini");
                    Harness.Equal("Dartpower", IniConfig.Load(charPath).GetString("character.name", null),
                        "precondition: file stores old casing");

                    Player loaded = store.LoadOrCreate("DartPower", "secret", out created, out failure);
                    Harness.NotNull(loaded, "existing account loads");
                    Harness.False(created, "login does not re-register");
                    Harness.True(loaded.HasSavedCharacter, "character loaded from disk");
                    Harness.Equal("DartPower", loaded.Name, "loaded display keeps entered case");
                    Harness.Equal("dartpower", loaded.NameKey, "key unchanged");
                    Harness.Equal("DartPower", IniConfig.Load(charPath).GetString("character.name", null),
                        "stored character name was corrected");
                    Harness.Equal("DartPower", IniConfig.Load(accountPath).GetString("account.name", null),
                        "stored account name was corrected");

                    // Lookup stays case-insensitive and the same character is returned.
                    Player again = store.LoadOrCreate("dartpower", "secret", out created, out failure);
                    Harness.NotNull(again, "case-insensitive login succeeds");
                    Harness.True(again.HasSavedCharacter, "same character");
                    Harness.Equal("dartpower", again.NameKey, "same key");
                    Harness.Equal("dartpower", again.Name, "display takes the newly entered case");

                    // Launcher passes --name through untouched.
                    var clientConfig = new ClientConfig();
                    DartScape.Client.Program.ApplyArguments(new[] { "--name", "DartPower" }, clientConfig);
                    Harness.Equal("DartPower", clientConfig.Name, "--name is passed through as typed");
                }
                finally { TryDelete(dir); }
            });
        }
    }
}
