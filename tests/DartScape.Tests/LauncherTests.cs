using System;
using DartScape.Client;
using DartScape.Launcher;

namespace DartScape.Tests
{
    /// <summary>
    /// Tests for the launcher's pure helpers and the client's command-line parsing.
    /// </summary>
    /// <remarks>
    /// The launcher form itself needs MSHTML and a display, so only the pieces that are
    /// pure static logic are exercised here: theme validation, Windows command-line
    /// quoting, address splitting, and the client's <c>--flag</c> parser (which the
    /// launcher feeds). Nothing here touches a real settings file or the disk next to
    /// the test executable.
    /// </remarks>
    public static class LauncherTests
    {
        public static void Run()
        {
            Harness.Section("Launcher theme validation");
            ThemeTests();

            Harness.Section("Launcher argument quoting");
            QuotingTests();

            Harness.Section("Launcher address parsing");
            AddressTests();

            Harness.Section("Launcher client exe location");
            ExecutableTests();

            Harness.Section("Client command-line switches");
            ClientArgumentTests();
        }

        private static void ThemeTests()
        {
            Harness.Test("known themes pass through unchanged", () =>
            {
                Harness.Equal("light", LauncherSettings.NormaliseTheme("light"), "light");
                Harness.Equal("dark", LauncherSettings.NormaliseTheme("dark"), "dark");
                Harness.Equal("oled", LauncherSettings.NormaliseTheme("oled"), "oled");
                Harness.Equal("light", ClientConfig.NormaliseTheme("light"), "client light");
                Harness.Equal("dark", ClientConfig.NormaliseTheme("dark"), "client dark");
            });

            Harness.Test("anything else becomes light", () =>
            {
                Harness.Equal("light", LauncherSettings.NormaliseTheme("neon"), "unknown name");
                Harness.Equal("light", LauncherSettings.NormaliseTheme(""), "empty");
                Harness.Equal("light", LauncherSettings.NormaliseTheme(null), "null");
                Harness.Equal("light", LauncherSettings.NormaliseTheme("Dark"), "case-sensitive");
                Harness.Equal("light", ClientConfig.NormaliseTheme("chartreuse"), "client unknown");
            });
        }

        private static void QuotingTests()
        {
            Harness.Test("a plain value is not quoted", () =>
            {
                Harness.Equal("abc", LauncherSettings.QuoteArgument("abc"), "simple");
                Harness.Equal("host:43594", LauncherSettings.QuoteArgument("host:43594"), "with colon");
            });

            Harness.Test("spaces and tabs force quotes", () =>
            {
                Harness.Equal("\"hello world\"", LauncherSettings.QuoteArgument("hello world"), "space");
                Harness.Equal("\"a\tb\"", LauncherSettings.QuoteArgument("a\tb"), "tab");
                Harness.Equal("\"\"", LauncherSettings.QuoteArgument(""), "empty");
                Harness.Equal("\"\"", LauncherSettings.QuoteArgument(null), "null");
            });

            Harness.Test("embedded quotes are backslash-escaped", () =>
            {
                // Windows reads \' as an escaped quote inside a quoted argument.
                Harness.Equal("\"say \\\"hi\\\"\"", LauncherSettings.QuoteArgument("say \"hi\""), "quoted word");
            });

            Harness.Test("an unquoted trailing backslash is left as-is", () =>
            {
                // With no space or quote the value is emitted unquoted, and Windows reads
                // a backslash that is not followed by a quote literally, so it round-trips.
                Harness.Equal("a\\", LauncherSettings.QuoteArgument("a\\"), "trailing slash");
                Harness.Equal("\\", LauncherSettings.QuoteArgument("\\"), "single slash");
                Harness.Equal("\\\\abc", LauncherSettings.QuoteArgument("\\\\abc"), "even run before text");
            });

            Harness.Test("a quoted value doubles its trailing backslashes", () =>
            {
                // The value has a space, so it must be quoted; the backslash run in front
                // of the closing quote must double (2n), or the quote reads as escaped and
                // the argument swallows the rest of the command line.
                Harness.Equal("\"a \\\\\"", LauncherSettings.QuoteArgument("a \\"), "trailing slash, with space");

                // A backslash followed by a space inside the quotes is literal and needs
                // no doubling: the rule applies only to a run that sits directly before a
                // quote character.
                Harness.Equal("\"\\ \"", LauncherSettings.QuoteArgument("\\ "), "leading slash, with space");
            });

            Harness.Test("backslash runs are preserved, quotes use 2n+1", () =>
            {
                // Literal: a, \, ", b. The single backslash before the quote doubles to
                // two, plus the escape backslash = three backslashes before the quote.
                Harness.Equal("\"a\\\\\\\"b\"", LauncherSettings.QuoteArgument("a\\\"b"), "slash before quote");
            });

            Harness.Test("quoting round-trips through the way args are read back", () =>
            {
                // The launcher reassembles one quoted token per value; the join of the
                // quoted parts is exactly what CreateCommandLine would hand the runtime.
                string[] values = {
                    "secret\\", "two words", "quote\"inside", "back\\slash\\end\\",
                    "plain", "host:1234", "a\"b\\c\\", "-x"
                };

                var joined = new System.Text.StringBuilder();
                for (int i = 0; i < values.Length; i++)
                {
                    if (i > 0) joined.Append(' ');
                    joined.Append(LauncherSettings.QuoteArgument(values[i]));
                }

                string[] parsed = SplitCommandLine(joined.ToString());
                Harness.Equal(values.Length, parsed.Length, "argument count");
                for (int i = 0; i < values.Length; i++)
                {
                    Harness.Equal(values[i], parsed[i], "argument " + i);
                }
            });
        }

        /// <summary>
        /// A tiny stand-in for the runtime's command line splitter, implemented with the
        /// same backslash-quote rules so a quoting bug is caught without spawning a real
        /// process.
        /// </summary>
        private static string[] SplitCommandLine(string commandLine)
        {
            var parts = new System.Collections.Generic.List<string>();
            var current = new System.Text.StringBuilder();
            bool inQuotes = false;
            int backslashes = 0;

            foreach (char c in commandLine)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    // Each backslash before the quote is literal, then the quote toggles.
                    current.Append('\\', backslashes / 2);
                    if ((backslashes & 1) != 0)
                    {
                        current.Append('"');
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                    backslashes = 0;
                }
                else
                {
                    current.Append('\\', backslashes);
                    backslashes = 0;

                    if (c == ' ' && !inQuotes)
                    {
                        if (current.Length > 0)
                        {
                            parts.Add(current.ToString());
                            current.Length = 0;
                        }
                    }
                    else
                    {
                        current.Append(c);
                    }
                }
            }

            current.Append('\\', backslashes);
            if (current.Length > 0) parts.Add(current.ToString());

            return parts.ToArray();
        }

        private static void AddressTests()
        {
            Harness.Test("host:port splits cleanly", () =>
            {
                string host;
                int port;
                Harness.True(LauncherSettings.SplitAddress("rune.dartpower.xyz:43594", out host, out port), "parseable");
                Harness.Equal("rune.dartpower.xyz", host, "host");
                Harness.Equal(43594, port, "port");
            });

            Harness.Test("a missing port falls back to the default", () =>
            {
                string host;
                int port;
                Harness.True(LauncherSettings.SplitAddress("127.0.0.1", out host, out port), "parseable");
                Harness.Equal("127.0.0.1", host, "host");
                Harness.Equal(LauncherSettings.DefaultPort, port, "default port");
            });

            Harness.Test("a bad port falls back to the default", () =>
            {
                string host;
                int port;
                Harness.True(LauncherSettings.SplitAddress("host:notaport", out host, out port), "still parseable");
                Harness.Equal(LauncherSettings.DefaultPort, port, "default port");
            });

            Harness.Test("garbage is rejected", () =>
            {
                string host;
                int port;
                Harness.False(LauncherSettings.SplitAddress("", out host, out port), "empty string");
                Harness.False(LauncherSettings.SplitAddress("   ", out host, out port), "whitespace");
            });
        }

        private static void ExecutableTests()
        {
            Harness.Test("the client exe is found next to the launcher", () =>
            {
                // The test project references the client (WinExe), so MSBuild stages
                // DartScape.Client.exe next to the test runner. FindClientExecutable must
                // find it by the "next to the launcher" path, and the path must be real.
                string exe = LauncherSettings.FindClientExecutable();
                Harness.NotNull(exe, "found path");
                Harness.True(System.IO.File.Exists(exe), "exe exists on disk");
                Harness.Equal("DartScape.Client.exe", System.IO.Path.GetFileName(exe), "file name");
            });
        }

        private static void ClientArgumentTests()
        {
            Harness.Test("theme, sound and music are parsed from the command line", () =>
            {
                var config = new ClientConfig();
                DartScape.Client.Program.ApplyArguments(new[]
                {
                    "--server", "127.0.0.1:43594",
                    "--name", "Hero",
                    "--password", "p4ss\\",
                    "--width", "850",
                    "--height", "540",
                    "--theme", "dark",
                    "--sound", "false",
                    "--music", "true"
                }, config);

                Harness.Equal("127.0.0.1", config.Host, "host");
                Harness.Equal(43594, config.Port, "port");
                Harness.Equal("Hero", config.Name, "name");
                Harness.Equal("p4ss\\", config.Password, "password survives unquoted argv");
                Harness.Equal(850, config.Width, "width");
                Harness.Equal(540, config.Height, "height");
                Harness.Equal("dark", config.Theme, "theme");
                Harness.False(config.SoundEnabled, "sound off");
                Harness.True(config.MusicEnabled, "music on");
            });

            Harness.Test("numeric and 1/0 boolean spellings are accepted", () =>
            {
                var config = new ClientConfig();
                DartScape.Client.Program.ApplyArguments(new[] { "--sound", "1", "--music", "0" }, config);

                Harness.True(config.SoundEnabled, "sound 1");
                Harness.False(config.MusicEnabled, "music 0");
            });

            Harness.Test("an unknown theme value is normalised to light", () =>
            {
                var config = new ClientConfig { Theme = "dark" };
                DartScape.Client.Program.ApplyArguments(new[] { "--theme", "neon" }, config);
                Harness.Equal("light", config.Theme, "normalised");
            });

            Harness.Test("width/height have a floor, but the theme flag keeps its neighbours", () =>
            {
                var config = new ClientConfig();
                DartScape.Client.Program.ApplyArguments(new[] { "--width", "200", "--theme", "oled", "--height", "100" }, config);
                Harness.Equal(640, config.Width, "width floor");
                Harness.Equal(480, config.Height, "height floor");
                Harness.Equal("oled", config.Theme, "theme untouched by neighbours");
            });
        }
    }
}
