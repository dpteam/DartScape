using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DartScape.Game;
using DartScape.Web;
using DartScape.Web.Http;

namespace DartScape.Tests
{
    /// <summary>
    /// Tests for the HTTP parser, the web-layer security helpers and the news parser.
    /// </summary>
    /// <remarks>
    /// Most of these exercise pure functions. One live-socket test starts
    /// <see cref="HttpServer"/> on an ephemeral loopback port and speaks raw HTTP to it,
    /// because request framing and keep-alive are exactly the kind of thing that is easy
    /// to get wrong on paper and only shows up on the wire.
    /// </remarks>
    public static class WebTests
    {
        public static void Run()
        {
            Harness.Section("Web layer");

            PathTests();
            FramingTests();
            HeaderTests();
            NetworkTests();
            AdminAuthTests();
            BrandingTests();
            NewsTests();
        }

        // -- path -------------------------------------------------------------

        private static void PathTests()
        {
            Harness.Test("path: collapse and resolve dot segments", () =>
            {
                Harness.Equal("/a/b", HttpServer.DecodePath("/a/./b"), "plain");
                Harness.Equal("/b", HttpServer.DecodePath("/a/../b"), "dotdot");
                Harness.Equal("/a/b", HttpServer.DecodePath("//a///b/"), "slashes");
                Harness.Equal("/", HttpServer.DecodePath("/"), "root");
            });

            Harness.Test("path: %5c is a separator before .. removal", () =>
            {
                Harness.Equal("/etc", HttpServer.DecodePath("/..%5c..%5cetc"), "escaped backslashes");
                Harness.Equal("/b", HttpServer.DecodePath("/a%5c..%5cb"), "mixed");
                Harness.Equal("/secret", HttpServer.DecodePath("/%2e%2e/secret"), "encoded dots");
            });

            Harness.Test("path: bad escape and NUL are rejected, not silently root", () =>
            {
                Harness.Null(HttpServer.DecodePath("/%zz"), "bad hex");
                Harness.Null(HttpServer.DecodePath("/%2"), "truncated escape");
                Harness.Null(HttpServer.DecodePath("/a%00b"), "encoded NUL");
                Harness.Null(HttpServer.DecodePath("/%ff%fe"), "invalid UTF-8");
            });
        }

        // -- framing ----------------------------------------------------------

        private static void FramingTests()
        {
            Harness.Test("Content-Length: digits only", () =>
            {
                long length;

                Harness.True(HttpServer.TryParseContentLength("0", out length), "zero");
                Harness.Equal(0L, length, "zero value");

                Harness.True(HttpServer.TryParseContentLength("42", out length), "42");
                Harness.Equal(42L, length, "42 value");

                Harness.False(HttpServer.TryParseContentLength("-1", out length), "negative");
                Harness.False(HttpServer.TryParseContentLength("+5", out length), "leading plus");
                Harness.False(HttpServer.TryParseContentLength("5, 5", out length), "list");
                Harness.False(HttpServer.TryParseContentLength("5 5", out length), "two numbers");
                Harness.False(HttpServer.TryParseContentLength("abc", out length), "text");
                Harness.False(HttpServer.TryParseContentLength("", out length), "empty");
                Harness.False(HttpServer.TryParseContentLength("99999999999999999999", out length), "overflow");
            });

            Harness.Test("Transfer-Encoding: exact chunked token only", () =>
            {
                Harness.True(HttpServer.IsExactlyChunked("chunked"), "chunked");
                Harness.True(HttpServer.IsExactlyChunked("CHUNKED"), "case-insensitive");
                Harness.True(HttpServer.IsExactlyChunked(" chunked "), "padded");

                Harness.False(HttpServer.IsExactlyChunked("xchunked"), "xchunked");
                Harness.False(HttpServer.IsExactlyChunked("chunked-sink"), "chunked-sink");
                Harness.False(HttpServer.IsExactlyChunked("chunked, chunked"), "doubled");
                Harness.False(HttpServer.IsExactlyChunked("gzip, chunked"), "stacked codings");
                Harness.False(HttpServer.IsExactlyChunked(null), "missing");
            });

            Harness.Test("header tokens are matched as tokens, not substrings", () =>
            {
                Harness.True(HttpServer.HeaderHasToken("keep-alive, close", "close"), "close in list");
                Harness.False(HttpServer.HeaderHasToken("xclose", "close"), "xclose");
                Harness.True(HttpServer.HeaderHasToken("100-continue", "100-continue"), "100-continue");
                Harness.False(HttpServer.HeaderHasToken("100-continue-x", "100-continue"), "suffix");
            });

            Harness.Test("method and header-name tokens are validated", () =>
            {
                Harness.True(HttpServer.IsToken("X-Test"), "X-Test");
                Harness.True(HttpServer.IsToken("GET"), "GET");
                Harness.False(HttpServer.IsToken("X Test"), "space");
                Harness.False(HttpServer.IsToken("X:Test"), "colon");
                Harness.False(HttpServer.IsToken(""), "empty");
            });
        }

        // -- response headers -------------------------------------------------

        private static void HeaderTests()
        {
            Harness.Test("response header: CR/LF is refused in name and value", () =>
            {
                var response = new HttpResponse();

                Harness.Throws(() => response.SetHeader("X-Test", "a\r\nInjected: 1"), "value CRLF");
                Harness.Throws(() => response.SetHeader("X-Test", "a\nb"), "value LF");
                Harness.Throws(() => response.SetHeader("X\r\nTest", "v"), "name CRLF");
                Harness.Throws(() => response.SetHeader("X-Test", "a\0b"), "value NUL");

                response.SetHeader("X-Ok", "value");
                Harness.Equal("value", response.Header("X-Ok"), "sanity");
            });

            Harness.Test("cidr: 0.0.0.0 and CGNAT are not private", () =>
            {
                Harness.True(Cidr.IsPrivate("127.0.0.1"), "loopback");
                Harness.True(Cidr.IsPrivate("10.0.0.5"), "10/8");
                Harness.True(Cidr.IsPrivate("172.16.5.4"), "172.16/12");
                Harness.True(Cidr.IsPrivate("192.168.1.42"), "192.168/16");
                Harness.True(Cidr.IsPrivate("169.254.1.2"), "link-local");
                Harness.True(Cidr.IsPrivate("::1"), "ipv6 loopback");

                Harness.False(Cidr.IsPrivate("0.0.0.0"), "unspecified");
                Harness.False(Cidr.IsPrivate("100.64.0.1"), "CGNAT");
                Harness.False(Cidr.IsPrivate("8.8.8.8"), "public");
                Harness.False(Cidr.IsPrivate("172.32.0.1"), "beyond 172.16/12");
            });
        }

        // -- live HTTP over loopback -----------------------------------------

        private static void NetworkTests()
        {
            Harness.Test("http: framing, keep-alive, HEAD and error handling on a real socket", () =>
            {
                var server = new HttpServer("test", IPAddress.Loopback, 0, TestHandler);
                server.Start();

                try
                {
                    int port = server.Port;

                    // Baseline.
                    string ok = Send(port, "GET /api/echo HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
                    Harness.True(ok.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), "200 baseline: " + FirstLine(ok));
                    Harness.True(ok.Contains("\"len\":0"), "no body length");

                    // POST without a length must be 411, not an empty 200.
                    string noLength = Send(port, "POST /api/echo HTTP/1.1\r\nHost: x\r\n\r\n");
                    Harness.True(noLength.StartsWith("HTTP/1.1 411", StringComparison.Ordinal), "411: " + FirstLine(noLength));
                    Harness.True(noLength.Contains("Connection: close"), "411 closes");

                    // A declared body is read and delivered.
                    string withBody = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello");
                    Harness.True(withBody.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), "POST body: " + FirstLine(withBody));
                    Harness.True(withBody.Contains("\"len\":5"), "body length 5");

                    // Oversized body is 413 and closes.
                    string tooBig = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nContent-Length: 99999999\r\n\r\n");
                    Harness.True(tooBig.StartsWith("HTTP/1.1 413", StringComparison.Ordinal), "413: " + FirstLine(tooBig));
                    Harness.True(tooBig.Contains("Connection: close"), "413 closes");

                    // Expect: 100-continue is only sent after the size is accepted.
                    string expectTooBig = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nExpect: 100-continue\r\nContent-Length: 99999999\r\n\r\n");
                    Harness.True(expectTooBig.StartsWith("HTTP/1.1 413", StringComparison.Ordinal), "expect 413: " + FirstLine(expectTooBig));
                    Harness.False(expectTooBig.Contains("100 Continue"), "no interim 100 for rejected size");

                    string expectOk = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nExpect: 100-continue\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello");
                    Harness.True(expectOk.Contains("HTTP/1.1 100 Continue"), "100 Continue sent");
                    Harness.True(expectOk.Contains("HTTP/1.1 200 OK"), "then 200");

                    // Chunked body with a trailer; the trailer must be consumed.
                    string chunked = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" +
                        "5\r\nhello\r\n0\r\nX-Trailer: 1\r\n\r\n");
                    Harness.True(chunked.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), "chunked: " + FirstLine(chunked));
                    Harness.True(chunked.Contains("\"len\":5"), "chunked body length");

                    // Substring-matching the TE header used to accept xchunked.
                    string xchunked = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: xchunked\r\n\r\n");
                    Harness.True(xchunked.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "xchunked 400: " + FirstLine(xchunked));

                    // An unknown Expect value is 417, not silently ignored.
                    string badExpect = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nExpect: 100-continue, foo\r\nContent-Length: 5\r\n\r\n");
                    Harness.True(badExpect.StartsWith("HTTP/1.1 417", StringComparison.Ordinal), "expect 417: " + FirstLine(badExpect));

                    // Duplicate Transfer-Encoding and a stacked coding are both 400.
                    string duplicateTe = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n\r\n");
                    Harness.True(duplicateTe.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "duplicate TE 400: " + FirstLine(duplicateTe));

                    string stackedTe = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: gzip, chunked\r\n\r\n");
                    Harness.True(stackedTe.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "stacked TE 400: " + FirstLine(stackedTe));

                    // Oversized request line and header block get their own statuses.
                    string longUrl = Send(port, "GET /" + new string('a', 9000) + " HTTP/1.1\r\nHost: x\r\n\r\n");
                    Harness.True(longUrl.StartsWith("HTTP/1.1 414", StringComparison.Ordinal), "414: " + FirstLine(longUrl));

                    string longHeader = Send(port, "GET / HTTP/1.1\r\nHost: x\r\nX-Big: " + new string('a', 9000) + "\r\n\r\n");
                    Harness.True(longHeader.StartsWith("HTTP/1.1 431", StringComparison.Ordinal), "431: " + FirstLine(longHeader));

                    // CL + TE conflict, duplicate CL, and malformed CL are 400.
                    string conflict = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n");
                    Harness.True(conflict.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "CL+TE 400: " + FirstLine(conflict));

                    string duplicate = Send(port,
                        "POST /api/echo HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\nContent-Length: 5\r\n\r\nhello");
                    Harness.True(duplicate.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "duplicate CL 400: " + FirstLine(duplicate));

                    string badCl = Send(port, "POST /api/echo HTTP/1.1\r\nHost: x\r\nContent-Length: -1\r\n\r\n");
                    Harness.True(badCl.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "negative CL 400: " + FirstLine(badCl));

                    // Header value with a bare CR inside the line is malformed.
                    string crInHeader = Send(port, "GET /api/echo HTTP/1.1\r\nHost: x\r\nX-Test: a\rb\r\n\r\n");
                    Harness.True(crInHeader.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "CR in header 400: " + FirstLine(crInHeader));

                    // Bad percent escape and smuggled path both resolve correctly.
                    string badPath = Send(port, "GET /api/%zz HTTP/1.1\r\nHost: x\r\n\r\n");
                    Harness.True(badPath.StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "bad escape 400: " + FirstLine(badPath));

                    string smuggledPath = Send(port,
                        "GET /x/..%5c..%5capi/echo HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
                    Harness.True(smuggledPath.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), "normalised path: " + FirstLine(smuggledPath));

                    // Two GET requests, the first with an unread body, must stay in sync.
                    string pipelined = Send(port,
                        "GET /api/echo HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\n\r\nhello" +
                        "GET /api/echo HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
                    Harness.Equal(2, CountOccurrences(pipelined, "HTTP/1.1 200 OK"), "two 200 responses");
                    Harness.True(pipelined.Contains("\"len\":5"), "first saw its body");
                    Harness.True(pipelined.Contains("\"len\":0"), "second had no body");

                    // HEAD: real Content-Length, no body.
                    string head = Send(port, "HEAD /api/head HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
                    Harness.True(head.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), "HEAD 200: " + FirstLine(head));
                    Harness.True(head.Contains("Content-Length: 5"), "HEAD real length");
                    Harness.True(head.EndsWith("\r\n\r\n", StringComparison.Ordinal), "HEAD has no body");
                    Harness.False(head.Contains("hello"), "HEAD body absent");

                    // A handler exception keeps the security headers already applied.
                    string boomed = Send(port, "GET /api/boom HTTP/1.1\r\nHost: x\r\n\r\n");
                    Harness.True(boomed.StartsWith("HTTP/1.1 500", StringComparison.Ordinal), "500: " + FirstLine(boomed));
                    Harness.True(boomed.Contains("X-Policy: 1"), "headers preserved on 500");
                    Harness.True(boomed.Contains("X-Content-Type-Options: nosniff"), "security headers preserved");

                    // A handler trying to inject a header via CRLF fails closed.
                    string injected = Send(port, "GET /api/badheader HTTP/1.1\r\nHost: x\r\n\r\n");
                    Harness.True(injected.StartsWith("HTTP/1.1 500", StringComparison.Ordinal), "injection -> 500: " + FirstLine(injected));
                    Harness.False(injected.Contains("Injected:"), "no injected header");

                    // Unknown route.
                    string missing = Send(port, "GET /nope HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
                    Harness.True(missing.StartsWith("HTTP/1.1 404", StringComparison.Ordinal), "404: " + FirstLine(missing));
                }
                finally
                {
                    server.Dispose();
                }
            });
        }

        private static bool TestHandler(HttpRequest request, HttpResponse response)
        {
            switch (request.Path)
            {
                case "/api/echo":
                    response.Json("{\"ok\":true,\"len\":" + request.BodyBytes.Length + "}");
                    return true;

                case "/api/head":
                    response.Status = 200;
                    response.ContentType = "text/plain; charset=utf-8";
                    response.Body = Encoding.ASCII.GetBytes("hello");
                    return true;

                case "/api/boom":
                    response.SetHeader("X-Policy", "1");
                    response.SetHeader("X-Content-Type-Options", "nosniff");
                    throw new InvalidOperationException("boom");

                case "/api/badheader":
                    response.SetHeader("X-Bad", "a\r\nInjected: 1");
                    return true;

                default:
                    return false;
            }
        }

        private static string Send(int port, string request)
        {
            using (var client = new TcpClient())
            {
                client.Connect(IPAddress.Loopback, port);
                client.NoDelay = true;
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;

                using (NetworkStream stream = client.GetStream())
                {
                    byte[] bytes = Encoding.ASCII.GetBytes(request);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();

                    var response = new MemoryStream();
                    var buffer = new byte[4096];
                    int read;

                    try
                    {
                        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            response.Write(buffer, 0, read);
                        }
                    }
                    catch (IOException)
                    {
                        // Closing a socket with unread bytes in the kernel buffer makes
                        // Windows send a reset, which can surface here after the error
                        // response was already received. Keep what was read.
                        if (response.Length == 0) throw;
                    }

                    return Encoding.ASCII.GetString(response.ToArray());
                }
            }
        }

        private static string FirstLine(string response)
        {
            int newline = response.IndexOf('\r');
            return newline < 0 ? response : response.Substring(0, newline);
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

        // -- admin auth -------------------------------------------------------

        private static void AdminAuthTests()
        {
            Harness.Test("admin auth: 10 failures block, 11th request is 429", () =>
            {
                var auth = new AdminAuth("secret-token", false);

                for (int i = 0; i < AdminAuth.MaxFailures; i++)
                {
                    HttpResponse response = Attempt(auth, "10.0.0.5", "Bearer wrong");
                    Harness.Equal(401, response.Status, "attempt " + (i + 1));
                }

                Harness.Equal(429, Attempt(auth, "10.0.0.5", "Bearer wrong").Status, "11th wrong token");
                Harness.Equal(429, Attempt(auth, "10.0.0.5", "Bearer secret-token").Status, "blocked even with the right token");
                Harness.Equal(401, Attempt(auth, "10.0.0.6", "Bearer wrong").Status, "other address unaffected");
            });

            Harness.Test("admin auth: success clears the failure count", () =>
            {
                var auth = new AdminAuth("secret-token", false);

                for (int i = 0; i < AdminAuth.MaxFailures - 1; i++)
                {
                    Harness.Equal(401, Attempt(auth, "10.0.0.7", "Bearer wrong").Status, "failure " + (i + 1));
                }

                Harness.Equal(200, Attempt(auth, "10.0.0.7", "Bearer secret-token").Status, "correct token");

                for (int i = 0; i < AdminAuth.MaxFailures; i++)
                {
                    Harness.Equal(401, Attempt(auth, "10.0.0.7", "Bearer wrong").Status, "reset failure " + (i + 1));
                }

                Harness.Equal(429, Attempt(auth, "10.0.0.7", "Bearer wrong").Status, "blocked again");
            });

            Harness.Test("admin auth: failure table is capped", () =>
            {
                var auth = new AdminAuth("secret-token", false);

                for (int i = 0; i < AdminAuth.MaxTrackedAddresses + 250; i++)
                {
                    Attempt(auth, "10.1." + (i / 250) + "." + (i % 250), "Bearer wrong");
                }

                Harness.True(auth.TrackedAddresses <= AdminAuth.MaxTrackedAddresses,
                    "tracked addresses " + auth.TrackedAddresses + " <= " + AdminAuth.MaxTrackedAddresses);
            });

            Harness.Test("admin auth: missing token on a private address is refused", () =>
            {
                var auth = new AdminAuth("secret-token", true);

                Harness.True(auth.IsAddressAllowed("192.168.1.10"), "LAN allowed");
                Harness.False(auth.IsAddressAllowed("0.0.0.0"), "unspecified refused");
                Harness.False(auth.IsAddressAllowed("100.64.1.1"), "CGNAT refused");
                Harness.False(auth.IsAddressAllowed("203.0.113.9"), "public refused");
            });
        }

        private static HttpResponse Attempt(AdminAuth auth, string address, string authorization)
        {
            var request = new HttpRequest();
            if (authorization != null) request.SetHeader("Authorization", authorization);

            var response = new HttpResponse();
            bool ok = auth.Authenticate(request, address, response);

            // A successful authentication writes no error, so Status stays at 200.
            if (ok) response.Status = 200;
            return response;
        }

        // -- branding ---------------------------------------------------------

        private static void BrandingTests()
        {
            Harness.Test("branding: generates the tokens the stylesheets read", () =>
            {
                string dir = MakeConfigDir("[branding]\naccent = #c0392b\nbackground = #101820\npanel = #fafafa\n");

                try
                {
                    ServerConfig config = ServerConfig.Load(dir);
                    string css = Branding.BuildStylesheet(config);

                    Harness.True(css.Contains("--accent:#c0392b"), "accent token");
                    Harness.True(css.Contains("--accent-text:"), "contrast ink");
                    Harness.True(css.Contains("--accent-soft:rgba(192,57,43,"), "soft accent");
                    Harness.True(css.Contains("--chrome:#c0392b"), "chrome token");
                    Harness.True(css.Contains("--chrome-2:#"), "chrome-2 token");
                    Harness.True(css.Contains("--btn-primary-bg:#c0392b"), "button token");
                    Harness.True(css.Contains("--btn-primary-bg-2:#"), "button second stop");
                    Harness.True(css.Contains("--bg:#101820"), "background token");
                    Harness.True(css.Contains("--bg-grad:none"), "gradient neutralised");
                    Harness.True(css.Contains("--panel:#fafafa"), "panel token");

                    Harness.False(css.Contains("--topbar"), "no unused --topbar");
                    Harness.False(css.Contains("--accent-hi"), "no unused --accent-hi");
                    Harness.False(css.Contains("--link:"), "no unused --link");

                    string oled = css.Substring(css.IndexOf("html[data-theme=\"oled\"]", StringComparison.Ordinal));
                    Harness.False(oled.Contains("--bg:"), "oled keeps its black background");
                    Harness.False(oled.Contains("--bg-grad"), "oled keeps its black gradient");
                    Harness.False(oled.Contains("--panel:"), "oled keeps its black panels");
                    Harness.True(oled.Contains("--accent:#c0392b"), "oled still takes the accent");
                }
                finally
                {
                    TryDelete(dir);
                }
            });

            Harness.Test("branding: invalid colour is ignored, missing section is empty", () =>
            {
                string bad = MakeConfigDir("[branding]\naccent = red; } html { display:none }\n");
                string none = MakeConfigDir("[server]\nname = Plain\n");

                try
                {
                    string css = Branding.BuildStylesheet(ServerConfig.Load(bad));
                    Harness.False(css.Contains("display:none"), "injection rejected");
                    Harness.True(css.Contains("stock palette"), "falls back to stock");

                    string plain = Branding.BuildStylesheet(ServerConfig.Load(none));
                    Harness.True(plain.Contains("stock palette"), "no branding section");
                    Harness.False(plain.Contains("html[data-theme"), "no rules generated");
                }
                finally
                {
                    TryDelete(bad);
                    TryDelete(none);
                }
            });
        }

        private static string MakeConfigDir(string iniText)
        {
            string dir = Path.Combine(Path.GetTempPath(), "dartscape-web-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "server-config.ini"), iniText, Encoding.UTF8);
            return dir;
        }

        private static void TryDelete(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception) { }
        }

        // -- news -------------------------------------------------------------

        private static void NewsTests()
        {
            Harness.Test("news: valid array is sorted newest first", () =>
            {
                string json =
                    "[{\"id\":\"a\",\"at\":100,\"title\":\"old\"}," +
                    "{\"id\":\"b\",\"at\":300,\"title\":\"new\"}," +
                    "{\"id\":\"c\",\"at\":200,\"title\":\"mid\"}]";

                string[] items = PublicApi.ParseNews(json);
                Harness.Equal(3, items.Length, "item count");
                Harness.True(items[0].Contains("\"id\":\"b\""), "newest first");
                Harness.True(items[1].Contains("\"id\":\"c\""), "middle second");
                Harness.True(items[2].Contains("\"id\":\"a\""), "oldest last");
            });

            Harness.Test("news: ties keep file order and missing at sorts last", () =>
            {
                string[] items = PublicApi.ParseNews(
                    "[{\"id\":\"x\",\"at\":50},{\"id\":\"y\",\"at\":50},{\"id\":\"no-at\"}]");

                Harness.Equal(3, items.Length, "item count");
                Harness.True(items[0].Contains("\"id\":\"x\""), "first tie");
                Harness.True(items[1].Contains("\"id\":\"y\""), "second tie");
                Harness.True(items[2].Contains("\"id\":\"no-at\""), "missing at last");
            });

            Harness.Test("news: braces and brackets inside strings do not confuse the scanner", () =>
            {
                string[] items = PublicApi.ParseNews(
                    "[{\"id\":\"a\",\"at\":5,\"title\":\"a } ] b\"},{\"id\":\"b\",\"at\":9,\"title\":\"c \\\" d\"}]");

                Harness.Equal(2, items.Length, "item count");
                Harness.True(items[0].Contains("\"id\":\"b\""), "newest first");
            });

            Harness.Test("news: invalid input yields an empty array", () =>
            {
                Harness.Equal(0, PublicApi.ParseNews("not json at all").Length, "garbage");
                Harness.Equal(0, PublicApi.ParseNews("{\"at\":1}").Length, "object not array");
                Harness.Equal(0, PublicApi.ParseNews("[{\"at\":1},]").Length, "trailing comma");
                Harness.Equal(0, PublicApi.ParseNews("[1,2,3]").Length, "non-object elements");
                Harness.Equal(0, PublicApi.ParseNews("[{\"at\":1}] trailing").Length, "trailing garbage");
                Harness.Equal(0, PublicApi.ParseNews("[{\"at\":1}").Length, "unterminated");
                Harness.Equal(0, PublicApi.ParseNews("[{\"at\":1,\"title\":\"bad\nnewline\"}]").Length, "raw control char");
                Harness.Equal(0, PublicApi.ParseNews("").Length, "empty");
                Harness.Equal(0, PublicApi.ParseNews("[]").Length, "empty array");

                string[] good = PublicApi.ParseNews("[{\"at\":1,\"title\":\"fine\"}]");
                Harness.Equal(1, good.Length, "sanity");
            });
        }
    }
}
