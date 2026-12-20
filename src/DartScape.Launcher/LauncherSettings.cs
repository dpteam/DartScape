using System;
using System.Globalization;
using System.IO;

namespace DartScape.Launcher
{
    /// <summary>
    /// Launcher preferences, persisted as a flat <c>key = value</c> file.
    /// </summary>
    /// <remarks>
    /// Deliberately separate from the game client's config: the launcher is what writes
    /// the client's command line, so the client never needs to know these values, and a
    /// corrupted launcher file cannot break a hand-configured client.
    /// </remarks>
    public sealed class LauncherSettings
    {
        /// <summary>Launcher version, shown in the interface.</summary>
        public const string Version = "0.1.0";

        /// <summary>Default game port.</summary>
        public const int DefaultPort = 43594;

        /// <summary>Default server, matching the hosted instance.</summary>
        public const string DefaultServer = "rune.dartpower.xyz:43594";

        public string Name = "";
        public string Password = "";
        public string Server = DefaultServer;
        public string CacheDir = "";
        public string Theme = "light";
        public int Width = 765;
        public int Height = 503;
        public bool Sound = true;
        public bool Music;

        private string _path;

        /// <summary>Host part of <see cref="Server"/>.</summary>
        public string Host
        {
            get
            {
                string host;
                int port;
                return SplitAddress(Server, out host, out port) ? host : Server;
            }
        }

        /// <summary>Port part of <see cref="Server"/>.</summary>
        public int Port
        {
            get
            {
                string host;
                int port;
                return SplitAddress(Server, out host, out port) ? port : DefaultPort;
            }
        }

        /// <summary>
        /// Maps a theme value to the three the interface knows; anything else becomes light.
        /// </summary>
        /// <remarks>
        /// The page could send anything through <c>themeSave</c>, and without a whitelist a
        /// typo would be persisted and then come back as an invisible "light" on the next
        /// launch. Validating at the host keeps the saved file honest.
        /// </remarks>
        public static string NormaliseTheme(string theme)
        {
            if (theme == "dark" || theme == "oled") return theme;
            return "light";
        }

        /// <summary>
        /// Quotes one argument for the Windows command line (the rule used by
        /// <c>CommandLineToArgvW</c>).
        /// </summary>
        /// <remarks>
        /// A naive <c>Replace("\"", "\\\"")</c> breaks on a value that ends in a backslash:
        /// the closing quote is escaped and everything after it becomes part of the same
        /// argument. Windows counts the backslashes immediately before a quote and needs
        /// each run doubled in front of an embedded quote (2n+1) and doubled again before
        /// the closing quote (2n). A password ending in <c>\</c> is exactly that case.
        /// </remarks>
        public static string QuoteArgument(string value)
        {
            if (value == null) return "\"\"";

            bool needsQuotes = value.Length == 0
                || value.IndexOf(' ') >= 0
                || value.IndexOf('\t') >= 0;

            if (!needsQuotes && value.IndexOf('"') < 0)
            {
                return value;
            }

            var sb = new System.Text.StringBuilder(value.Length + 8);
            sb.Append('"');

            int backslashes = 0;
            foreach (char c in value)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    // 2n+1 backslashes, then the quote: doubling preserves the run that
                    // preceded the quote, the extra one escapes the quote itself.
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }

            // A trailing run must be doubled so the closing quote is not the thing the
            // run ends up escaping.
            if (backslashes > 0)
            {
                sb.Append('\\', backslashes * 2);
            }

            sb.Append('"');
            return sb.ToString();
        }

        /// <summary>Splits <c>host:port</c>, tolerating a missing port and stray spaces.</summary>
        public static bool SplitAddress(string text, out string host, out int port)
        {
            host = null;
            port = DefaultPort;

            if (string.IsNullOrEmpty(text)) return false;

            string trimmed = text.Trim();

            // Tolerate a full URL pasted in by mistake.
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed.Substring(7);
            if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed.Substring(8);

            int slash = trimmed.IndexOf('/');
            if (slash >= 0) trimmed = trimmed.Substring(0, slash);

            int colon = trimmed.LastIndexOf(':');
            if (colon > 0)
            {
                host = trimmed.Substring(0, colon).Trim();

                int parsed;
                if (int.TryParse(trimmed.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) &&
                    parsed > 0 && parsed < 65536)
                {
                    port = parsed;
                }
            }
            else
            {
                host = trimmed;
            }

            return !string.IsNullOrEmpty(host);
        }

        /// <summary>Directory holding settings, logs and the generated launcher page.</summary>
        public static string DataDirectory
        {
            get
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string data = Path.Combine(baseDir, "launcher-data");

                try
                {
                    Directory.CreateDirectory(data);
                }
                catch (Exception)
                {
                    // A read-only install directory should not stop the launcher; fall
                    // back to the user's application data.
                    data = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "DartScape");
                    Directory.CreateDirectory(data);
                }

                return data;
            }
        }

        /// <summary>Loads the settings file, or returns defaults when it is absent.</summary>
        public static LauncherSettings Load()
        {
            var settings = new LauncherSettings();
            settings._path = Path.Combine(DataDirectory, "launcher.ini");

            try
            {
                if (!File.Exists(settings._path))
                {
                    settings.Save();
                    return settings;
                }

                foreach (string raw in File.ReadAllLines(settings._path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string value = line.Substring(eq + 1).Trim();

                    switch (key)
                    {
                        case "name": settings.Name = value; break;
                        case "password": settings.Password = value; break;
                        case "server": settings.Server = value; break;
                        case "cache": settings.CacheDir = value; break;
                        case "theme": settings.Theme = value; break;
                        case "width": settings.Width = ParseInt(value, 765); break;
                        case "height": settings.Height = ParseInt(value, 503); break;
                        case "sound": settings.Sound = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                        case "music": settings.Music = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                    }
                }
            }
            catch (Exception)
            {
                // A corrupt file must not stop the launcher; defaults are fine.
            }

            if (settings.Width < 640) settings.Width = 765;
            if (settings.Height < 480) settings.Height = 503;
            if (string.IsNullOrEmpty(settings.Server)) settings.Server = DefaultServer;
            settings.Theme = NormaliseTheme(settings.Theme);

            return settings;
        }

        /// <summary>Writes the settings file atomically.</summary>
        /// <remarks>
        /// The old delete-then-move sequence left a window in which the file did not exist:
        /// a crash or a power cut right there lost the settings even though the new content
        /// was already on disk. <see cref="File.Replace"/> exchanges the files in one
        /// metadata operation on NTFS, so the old file survives until the new one is in
        /// place (and is kept as a backup).
        /// </remarks>
        public void Save()
        {
            try
            {
                if (string.IsNullOrEmpty(_path)) _path = Path.Combine(DataDirectory, "launcher.ini");

                var sb = new System.Text.StringBuilder(512);
                sb.AppendLine("# DartScape launcher settings");
                sb.AppendLine("# Delete this file to reset the launcher.");
                sb.AppendLine("name=" + (Name ?? string.Empty));
                sb.AppendLine("password=" + (Password ?? string.Empty));
                sb.AppendLine("server=" + (Server ?? DefaultServer));
                sb.AppendLine("cache=" + (CacheDir ?? string.Empty));
                sb.AppendLine("theme=" + (Theme ?? "light"));
                sb.AppendLine("width=" + Width.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("height=" + Height.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("sound=" + (Sound ? "1" : "0"));
                sb.AppendLine("music=" + (Music ? "1" : "0"));

                string temporary = _path + ".tmp";
                File.WriteAllText(temporary, sb.ToString(), new System.Text.UTF8Encoding(false));

                if (File.Exists(_path))
                {
                    // Atomic on NTFS: the destination is never absent in between.
                    File.Replace(temporary, _path, _path + ".bak");
                }
                else
                {
                    File.Move(temporary, _path);
                }
            }
            catch (Exception)
            {
                // Losing settings is annoying; failing to start is worse.
            }
        }

        /// <summary>
        /// Locates the client executable: next to the launcher, or in the development
        /// tree by walking up to the repository's <c>src</c> folder.
        /// </summary>
        /// <remarks>
        /// A launcher built in <c>src\DartScape.Launcher\bin\Release\net40</c> cannot reach
        /// the client through the fixed <c>..\..\DartScape.Client\</c> hop: that lands in
        /// <c>src\DartScape.Launcher\bin\DartScape.Client\</c>. Walking up until
        /// <c>DartScape.Client\bin\&lt;config&gt;\net40\</c> is found covers every project
        /// configuration without hard-coding how deep the tree is.
        /// </remarks>
        public static string FindClientExecutable()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;

            // The staged instance: build.ps1 puts the client next to the launcher.
            string nextToLauncher = Path.Combine(baseDir, "DartScape.Client.exe");
            if (File.Exists(nextToLauncher)) return Path.GetFullPath(nextToLauncher);

            DirectoryInfo current = new DirectoryInfo(baseDir);

            for (int level = 0; current != null && level < 6; level++, current = current.Parent)
            {
                string[] configs = { "Release", "Debug" };

                foreach (string config in configs)
                {
                    string candidate = Path.Combine(
                        current.FullName, "DartScape.Client", "bin", config, "net40", "DartScape.Client.exe");

                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
            }

            return null;
        }

        private static int ParseInt(string text, int fallback)
        {
            int parsed;
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }
    }
}
