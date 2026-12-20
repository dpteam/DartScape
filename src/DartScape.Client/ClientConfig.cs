using System;
using System.Collections.Generic;
using DartScape.Core.Diagnostics;

namespace DartScape.Client
{
    /// <summary>Client-side configuration, loaded from <c>client-config.ini</c> next to the exe.</summary>
    public sealed class ClientConfig
    {
        public string Host = "127.0.0.1";
        public int Port = 43594;
        public string Name = "";
        public string Password = "";
        public string CacheDir = "cache";
        public int Width = 765;
        public int Height = 503;
        public int Revision = 317;
        public bool MusicEnabled;
        public bool SoundEnabled = true;
        public string Theme = "light";

        /// <summary>
        /// Maps a theme value to the three the client knows; anything else becomes light.
        /// </summary>
        /// <remarks>
        /// The launcher sends the theme it saved, so the value arrives already whitelisted.
        /// The normalisation still belongs here: a hand-edited <c>client-config.ini</c> is the one
        /// input the launcher does not control, and an unknown theme must not silently
        /// render as whatever the first palette lookup happens to be.
        /// </remarks>
        public static string NormaliseTheme(string theme)
        {
            if (theme == "dark" || theme == "oled") return theme;
            return "light";
        }

        public static ClientConfig Load(string baseDir)
        {
            var config = new ClientConfig();
            string path = System.IO.Path.Combine(baseDir, "client-config.ini");
            string legacyPath = System.IO.Path.Combine(baseDir, "config.ini");

            // Older installations only have config.ini. Keep reading it when the split
            // file is absent so an upgraded client still finds its server and theme;
            // the build script migrates the legacy file on the next build.
            if (!System.IO.File.Exists(path) && System.IO.File.Exists(legacyPath))
            {
                Log.Warning("Config", "client-config.ini not found; using legacy config.ini. Rename it to client-config.ini.");
                path = legacyPath;
            }

            var ini = Core.Configuration.IniConfig.Load(path, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "client.host", "127.0.0.1" },
                { "client.port", "43594" },
                { "client.cacheDir", "cache" },
                { "client.width", "765" },
                { "client.height", "503" },
                { "client.music", "false" },
                { "client.sound", "true" },
                { "client.theme", "light" }
            });

            config.Host = ini.GetString("client.host", config.Host);
            config.Port = ini.GetInt("client.port", config.Port);
            config.CacheDir = ini.GetString("client.cacheDir", config.CacheDir);
            config.Width = Math.Max(640, ini.GetInt("client.width", config.Width));
            config.Height = Math.Max(480, ini.GetInt("client.height", config.Height));
            config.MusicEnabled = ini.GetBool("client.music", config.MusicEnabled);
            config.SoundEnabled = ini.GetBool("client.sound", config.SoundEnabled);
            config.Theme = NormaliseTheme(ini.GetString("client.theme", config.Theme));
            config.Revision = ini.GetInt("client.revision", config.Revision);

            return config;
        }
    }
}
