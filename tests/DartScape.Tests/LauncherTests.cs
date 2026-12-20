using System;
using System.IO;
using System.Text;
using DartScape.Client;
using DartScape.Launcher;

namespace DartScape.Tests
{
    /// <summary>
    /// Tests for the launcher's pure helpers, its launch state machine and the launch
    /// contract of the embedded page, plus the client's command-line parsing.
    /// </summary>
    /// <remarks>
    /// The launcher form itself needs MSHTML and a display, so only the pieces that are
    /// pure logic are exercised here: theme validation, Windows command-line quoting,
    /// address splitting, and the client's <c>--flag</c> parser (which the launcher
    /// feeds). The page script is checked as text straight from the embedded resource,
    /// i.e. exactly what a built launcher ships, because there is no JS engine to run it.
    /// Nothing here touches a real settings file or the disk next to the test executable.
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

            Harness.Section("Launcher launch gate");
            LaunchGateTests();

            Harness.Section("Launcher exit event payload");
            ExitEventTests();

            Harness.Section("Launcher page launch button contract");
            PageContractTests();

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

        // -- launch gate ------------------------------------------------------

        private static void Expect(LaunchRequest expected, LaunchRequest actual, string what)
        {
            Harness.Equal(expected.ToString(), actual.ToString(), what);
        }

        private static void LaunchGateTests()
        {
            Harness.Test("gate: a second click during the probe does not queue a second launch", () =>
            {
                var gate = new LaunchGate();

                Expect(LaunchRequest.Start, gate.Request(false), "first click");
                Harness.True(gate.IsStarting, "probe in flight");

                // The reachability probe runs for seconds between the click and
                // Process.Start; a double click must not put a second process behind it.
                Expect(LaunchRequest.AlreadyStarting, gate.Request(false), "second click");
                Expect(LaunchRequest.AlreadyStarting, gate.Request(false), "third click");
            });

            Harness.Test("gate: a launch that failed frees the button", () =>
            {
                var gate = new LaunchGate();
                Expect(LaunchRequest.Start, gate.Request(false), "click");
                gate.Failed();

                Harness.False(gate.IsStarting, "probe released");
                Harness.False(gate.IsRunning, "no game");
                Expect(LaunchRequest.Start, gate.Request(false), "retry after the error");
            });

            Harness.Test("gate: a running game refuses a second launch and its exit frees the button", () =>
            {
                var gate = new LaunchGate();
                gate.Request(false);
                gate.Started();

                Harness.True(gate.IsRunning, "game running");
                Expect(LaunchRequest.AlreadyRunning, gate.Request(true), "click during the game");
                Expect(LaunchRequest.AlreadyRunning, gate.Request(true), "click during the game again");

                gate.Exited();
                Harness.False(gate.IsRunning, "game gone");
                Expect(LaunchRequest.Start, gate.Request(false), "play after the game closed");
            });

            Harness.Test("gate: a late exit notification cannot release a new probe", () =>
            {
                // The Exited event is queued on the UI thread, so it can be delivered
                // after the user has already clicked Play again. Clearing the starting
                // flag there would let the next click start a second client.
                var gate = new LaunchGate();

                gate.Request(false);
                gate.Started();                        // game A is running

                Expect(LaunchRequest.AlreadyRunning, gate.Request(true), "click during game A");

                gate.Exited();                         // game A ends
                Expect(LaunchRequest.Start, gate.Request(false), "probe for game B starts");
                Harness.True(gate.IsStarting, "probe for game B in flight");

                gate.Exited();                         // late notification for game A
                Expect(LaunchRequest.AlreadyStarting, gate.Request(false), "no second probe");
            });

            Harness.Test("gate: closing the window cancels a pending probe", () =>
            {
                var gate = new LaunchGate();
                gate.Request(false);
                gate.Cancel();

                Harness.False(gate.IsStarting, "cancelled");
            });
        }

        // -- exit event -------------------------------------------------------

        private static void ExitEventTests()
        {
            Harness.Test("exit event: a clean exit is reported as closed, not as an error", () =>
            {
                string payload = LauncherForm.BuildExitedPayload(0);

                Harness.True(payload.Contains("\"code\":0"), "code 0: " + payload);
                Harness.True(payload.Contains("\"ok\":true"), "ok: " + payload);
                Harness.True(payload.Contains("\"text\":\"DartScape closed.\""), "text: " + payload);
            });

            Harness.Test("exit event: a crash carries the code and the explanation", () =>
            {
                string payload = LauncherForm.BuildExitedPayload(3);

                Harness.True(payload.Contains("\"code\":3"), "code: " + payload);
                Harness.True(payload.Contains("\"ok\":false"), "not ok: " + payload);
                Harness.True(payload.Contains("code 3"), "text names the code: " + payload);
                Harness.True(payload.Contains("logs folder"), "text points at the logs: " + payload);
            });

            Harness.Test("exit event: the payload stays flat for the page's IE7 parser", () =>
            {
                // The page reads the payload with JSON.parse on IE8+ and with its own flat
                // parser on IE7. A nested object, or a code quoted as a string, would read
                // as null there and turn a crash into a clean close on the oldest engine.
                string payload = LauncherForm.BuildExitedPayload(1);

                Harness.True(payload.StartsWith("{\"code\":1,", StringComparison.Ordinal), "starts with the code: " + payload);
                Harness.True(payload.EndsWith("\"}", StringComparison.Ordinal), "ends with the quoted text: " + payload);
                Harness.True(payload.IndexOf('{', 1) < 0, "no nested object: " + payload);
                Harness.False(payload.Contains("\"code\":\""), "code is a bare number: " + payload);
            });
        }

        // -- page contract ----------------------------------------------------

        private static void PageContractTests()
        {
            string script = Asset("app.js");
            string html = Asset("ui.html");

            Harness.Test("page: the Play button exists and starts idle", () =>
            {
                Harness.True(html.Contains("id=\"playBtn\""), "button id");
                Harness.True(html.Contains("onclick=\"Launcher.play()\""), "click handler");
                Harness.True(html.Contains(">Play<"), "idle label");
            });

            Harness.Test("page: launched clears busy instead of leaving Launching... forever", () =>
            {
                // The regression: 'launched' used to call setBusy(true), so the button
                // stayed on "Launching..." after the game started and for good after it
                // closed, because nothing else ever cleared busy.
                string block = Branch(script, "launched");

                Harness.True(block.Contains("setBusy(false)"), "'launched' must clear busy");
                Harness.False(block.Contains("setBusy(true)"), "'launched' must not set busy");
                Harness.True(block.Contains("setRunning(true)"), "'launched' enters the running state");
            });

            Harness.Test("page: exited clears busy and shows the text from the host", () =>
            {
                string block = Branch(script, "exited");

                Harness.True(block.Contains("setBusy(false)"), "'exited' must clear busy");
                Harness.True(block.Contains("setRunning(false)"), "'exited' leaves the running state");
                Harness.True(block.Contains("exit.code"), "'exited' reads the exit code");
                Harness.True(block.Contains("exit.text"), "'exited' shows the host's text");
                Harness.True(block.Contains("code !== 0"), "a non-zero code is shown as an error");
            });

            Harness.Test("page: every terminal event releases the button", () =>
            {
                Harness.True(Branch(script, "error").Contains("setBusy(false)"), "error");
                Harness.True(Branch(script, "exited").Contains("setBusy(false)"), "exited");
                Harness.True(Branch(script, "launched").Contains("setBusy(false)"), "launched");
            });

            Harness.Test("page: only a click can put the button into Launching...", () =>
            {
                // A host event that sets busy would be able to strand the button again,
                // so play() is the only place allowed to arm it, and it releases it when
                // the host cannot be reached.
                Harness.Equal(1, CountOccurrences(script, "setBusy(true)"), "setBusy(true) occurrences");

                string play = Function(script, "play");
                Harness.True(play.Contains("setBusy(true)"), "play() arms the busy state");
                Harness.True(play.Contains("setBusy(false)"), "play() releases it on a bridge failure");
                Harness.True(play.Contains("if (state.busy) return;"), "play() ignores a click while busy");
            });

            Harness.Test("page: status is informational and never touches the button", () =>
            {
                // The host sends a 'status' in the middle of a launch ("Using the local
                // server at ..."); clearing busy there would let the next click start a
                // second client.
                string block = Branch(script, "status");
                Harness.False(block.Contains("setBusy("), "'status' changes busy");
                Harness.False(block.Contains("setRunning("), "'status' changes running");
            });

            Harness.Test("page: a launch the host never answers recovers on its own", () =>
            {
                Harness.True(Function(script, "setBusy").Contains("armWatchdog()"), "busy arms the watchdog");

                string watchdogFunction = Function(script, "armWatchdog");
                Harness.True(watchdogFunction.Contains("setTimeout"), "the watchdog is a timer");
                Harness.True(watchdogFunction.Contains("setBusy(false)"), "the watchdog releases busy");
            });

            Harness.Test("page: the script stays ES3 for MSHTML", () =>
            {
                // Comments talk about these constructs, so the checks look for the syntax
                // itself rather than the word alone.
                Harness.False(script.Contains("=>"), "no arrow functions");
                Harness.False(script.Contains("`"), "no template literals");
                Harness.False(script.Contains("new Promise"), "no promises");
                Harness.False(script.Contains("Promise."), "no promise helpers");
                Harness.False(script.Contains("Object.assign"), "no ES6 object helpers");
                Harness.False(script.Contains("Array.isArray"), "no ES5 array helpers");
                Harness.False(script.Contains(".forEach("), "no ES5 array iterators");
            });
        }

        /// <summary>Reads an embedded launcher asset: exactly what a built launcher ships.</summary>
        private static string Asset(string name)
        {
            System.Reflection.Assembly assembly = typeof(LauncherSettings).Assembly;

            using (Stream stream = assembly.GetManifestResourceStream("DartScape.Launcher.Assets." + name))
            {
                if (stream == null) throw new AssertException("Missing embedded asset: " + name);

                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        /// <summary>Extracts the <c>if (name === 'verb') { ... }</c> body from the page script.</summary>
        /// <remarks>
        /// Brace counting is enough for the branches checked here: none of them has a
        /// brace inside a string literal or a comment.
        /// </remarks>
        private static string Branch(string script, string verb)
        {
            int start = script.IndexOf("name === '" + verb + "'", StringComparison.Ordinal);
            if (start < 0) throw new AssertException("no '" + verb + "' branch in app.js");

            return Block(script, script.IndexOf('{', start), verb);
        }

        /// <summary>Extracts the body of a function from the page script.</summary>
        private static string Function(string script, string name)
        {
            int start = script.IndexOf("function " + name + "(", StringComparison.Ordinal);
            if (start < 0) throw new AssertException("no function " + name + "() in app.js");

            return Block(script, script.IndexOf('{', start), name + "()");
        }

        private static string Block(string script, int open, string what)
        {
            if (open < 0) throw new AssertException("no body for " + what);

            int depth = 0;
            for (int i = open; i < script.Length; i++)
            {
                if (script[i] == '{')
                {
                    depth++;
                }
                else if (script[i] == '}')
                {
                    depth--;
                    if (depth == 0) return script.Substring(open + 1, i - open - 1);
                }
            }

            throw new AssertException("unterminated body for " + what);
        }

        private static int CountOccurrences(string text, string needle)
        {
            int count = 0;
            int index = 0;

            while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }

            return count;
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
