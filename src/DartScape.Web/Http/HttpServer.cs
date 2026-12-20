using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using DartScape.Core.Diagnostics;

namespace DartScape.Web.Http
{
    /// <summary>One parsed HTTP request.</summary>
    public sealed class HttpRequest
    {
        public string Method = "GET";
        public string RawPath = "/";
        public string Path = "/";
        public string Query = "";
        public string Version = "HTTP/1.1";
        public string Body = "";
        public byte[] BodyBytes = new byte[0];
        public string RemoteAddress = "0.0.0.0";
        public bool KeepAlive = true;

        private readonly Dictionary<string, string> _headers =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Sets a header. First value wins, matching what proxies expect.</summary>
        public void SetHeader(string name, string value)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (!_headers.ContainsKey(name)) _headers[name] = value;
        }

        /// <summary>Returns a header value, or <c>null</c>.</summary>
        public string Header(string name)
        {
            string value;
            return _headers.TryGetValue(name, out value) ? value : null;
        }

        /// <summary>Reads a query-string parameter, or <paramref name="fallback"/>.</summary>
        public string QueryString(string name, string fallback = null)
        {
            if (string.IsNullOrEmpty(Query)) return fallback;

            foreach (string pair in Query.Split('&'))
            {
                if (pair.Length == 0) continue;

                int eq = pair.IndexOf('=');
                string key = eq < 0 ? pair : pair.Substring(0, eq);

                string decodedKey;
                if (!TryDecodeQueryComponent(key, out decodedKey)) continue;
                if (!string.Equals(decodedKey, name, StringComparison.OrdinalIgnoreCase)) continue;

                string value = eq < 0 ? string.Empty : pair.Substring(eq + 1);
                string decodedValue;
                if (!TryDecodeQueryComponent(value, out decodedValue)) return fallback;
                return decodedValue;
            }

            return fallback;
        }

        /// <summary>Reads a query-string parameter as an integer.</summary>
        public int QueryInt(string name, int fallback)
        {
            string raw = QueryString(name, null);
            if (raw == null) return fallback;

            int parsed;
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        /// <summary>
        /// Decodes one query component, refusing malformed escapes instead of throwing.
        /// A query string is attacker-controlled text, so it must never be able to take
        /// the request thread down with a <see cref="UriFormatException"/>.
        /// </summary>
        private static bool TryDecodeQueryComponent(string text, out string decoded)
        {
            decoded = null;
            if (text == null) return false;

            try
            {
                decoded = Uri.UnescapeDataString(text.Replace('+', ' '));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>One HTTP response under construction.</summary>
    public sealed class HttpResponse
    {
        public int Status = 200;
        public string ContentType = "text/plain; charset=utf-8";
        public byte[] Body = new byte[0];
        public bool KeepAlive = true;

        private readonly Dictionary<string, string> _headers =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Sets a response header.
        /// </summary>
        /// <remarks>
        /// CR and LF are rejected rather than stripped: a header value that contains one
        /// would terminate the header block early and let the rest be interpreted as a
        /// second response. Every value here is built from constants or the MIME table
        /// today, but rejecting the shape makes the mistake impossible to introduce later.
        /// </remarks>
        public void SetHeader(string name, string value)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("Header name is empty.", "name");
            if (ContainsControl(name)) throw new ArgumentException("Header name contains CR/LF.", "name");
            if (value == null) value = string.Empty;
            if (ContainsControl(value)) throw new ArgumentException("Header value contains CR/LF.", "value");

            _headers[name] = value;
        }

        private static bool ContainsControl(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || c == '\0') return true;
            }
            return false;
        }

        /// <summary>Returns a previously set header value, or <c>null</c>.</summary>
        public string Header(string name)
        {
            string value;
            return _headers.TryGetValue(name, out value) ? value : null;
        }

        public IEnumerable<KeyValuePair<string, string>> Headers
        {
            get { return _headers; }
        }

        /// <summary>Sets a JSON body.</summary>
        public void Json(string json, int status = 200)
        {
            Status = status;
            ContentType = "application/json; charset=utf-8";
            Body = Encoding.UTF8.GetBytes(json ?? "{}");
        }

        /// <summary>Sets a plain text body.</summary>
        public void Text(string text, int status = 200)
        {
            Status = status;
            ContentType = "text/plain; charset=utf-8";
            Body = Encoding.UTF8.GetBytes(text ?? string.Empty);
        }

        /// <summary>Sets an HTML body.</summary>
        public void Html(string html, int status = 200)
        {
            Status = status;
            ContentType = "text/html; charset=utf-8";
            Body = Encoding.UTF8.GetBytes(html ?? string.Empty);
        }

        /// <summary>Emits the standard error object.</summary>
        public void Error(int status, string code, string message)
        {
            var json = new JsonBuilder(160);
            json.BeginObject()
                .Prop("ok", false)
                .Prop("error", code)
                .Prop("message", message)
                .EndObject();

            Json(json.ToString(), status);
        }
    }

    /// <summary>
    /// Raised by the request parser when a request cannot be served and the connection
    /// must be answered with an error status and closed.
    /// </summary>
    public sealed class HttpProtocolException : Exception
    {
        public readonly int Status;

        public HttpProtocolException(int status, string message) : base(message)
        {
            Status = status;
        }
    }

    /// <summary>
    /// A small HTTP/1.1 server built directly on <see cref="TcpListener"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="HttpListener"/> is not used, for two concrete reasons: on Windows it
    /// requires a URL reservation (administrator rights) for anything other than
    /// localhost, and its behaviour differs between XP and later versions in ways that
    /// matter when a reverse proxy is in front. A hand-written parser over a plain socket
    /// behaves identically everywhere.
    /// </para>
    /// <para>
    /// The parser implements the subset of HTTP/1.1 that browsers and Nginx Proxy Manager
    /// actually send: request line, headers, <c>Content-Length</c> bodies, chunked
    /// bodies, <c>Expect: 100-continue</c>, and keep-alive.
    /// </para>
    /// <para>
    /// Framing is the security-critical part. On a keep-alive connection the server and
    /// the client must agree exactly on where one request ends; if they disagree, the
    /// bytes of the next request are read as the tail of this one (request smuggling).
    /// Every framing ambiguity therefore ends the connection with an explicit error
    /// instead of being silently ignored.
    /// </para>
    /// </remarks>
    public sealed class HttpServer : IDisposable
    {
        private const int MaxRequestLine = 8192;
        private const int MaxHeaderLine = 8192;
        private const int MaxHeaders = 32 * 1024;
        private const int MaxBody = 2 * 1024 * 1024;
        private const int MaxRequestsPerConnection = 100;
        private const int MaxConnections = 128;
        private const int MaxBlankLines = 8;

        /// <summary>How long one request may take from its first byte to its last.</summary>
        private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long one connection may stay open in total. Without this a client that
        /// sends one byte every few seconds would hold a thread for as long as it liked,
        /// because <c>ReceiveTimeout</c> restarts on every read.
        /// </summary>
        private static readonly TimeSpan ConnectionBudget = TimeSpan.FromSeconds(120);

        private readonly string _name;
        private readonly IPAddress _bind;
        private readonly int _port;
        private readonly Func<HttpRequest, HttpResponse, bool> _handler;

        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _running;

        /// <summary>Raised when a request has been fully read.</summary>
        public HttpServer(string name, IPAddress bind, int port, Func<HttpRequest, HttpResponse, bool> handler)
        {
            if (handler == null) throw new ArgumentNullException("handler");

            _name = name ?? "http";
            _bind = bind ?? IPAddress.Any;
            _port = port;
            _handler = handler;
        }

        /// <summary>The port actually bound, which may differ from the requested one.</summary>
        public int Port { get; private set; }

        /// <summary>True while the accept loop is running.</summary>
        public bool IsRunning
        {
            get { return _running; }
        }

        /// <summary>Number of connections currently being served.</summary>
        public int ActiveConnections
        {
            get { return _activeConnections; }
        }

        private int _activeConnections;

        /// <summary>Starts listening. Throws when the port cannot be bound.</summary>
        public void Start()
        {
            _listener = new TcpListener(_bind, _port);

            // ExclusiveAddressUse, not ReuseAddress: on Windows ReuseAddress lets a second
            // process bind the same port and steal traffic from the running server.
            _listener.Server.ExclusiveAddressUse = true;
            _listener.Start(64);

            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _running = true;

            _acceptThread = new Thread(AcceptLoop)
            {
                IsBackground = true,
                Name = "DartScape.Web." + _name
            };
            _acceptThread.Start();

            Log.Info("Web", "{0} listening on {1}:{2}.", _name, _bind, Port);
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;

                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (SocketException)
                {
                    if (!_running) return;
                    Thread.Sleep(100);
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                // The cap is enforced before a thread is spent on the connection. A flood
                // of idle sockets must cost a closed socket, not a blocked thread each.
                if (Interlocked.Increment(ref _activeConnections) > MaxConnections)
                {
                    Interlocked.Decrement(ref _activeConnections);
                    TcpClient overloaded = client;
                    ThreadPool.QueueUserWorkItem(state => RejectOverloaded((TcpClient)state), overloaded);
                    continue;
                }

                ThreadPool.QueueUserWorkItem(state => ServeConnection((TcpClient)state), client);
            }
        }

        /// <summary>Answers a connection that arrived above the concurrency cap.</summary>
        private static void RejectOverloaded(TcpClient client)
        {
            try
            {
                client.SendTimeout = 1000;
                using (NetworkStream stream = client.GetStream())
                {
                    var response = new HttpResponse { KeepAlive = false };
                    response.Error(503, "server-busy", "Too many connections; try again shortly.");
                    response.SetHeader("Retry-After", "1");
                    WriteResponse(stream, null, response);
                }
            }
            catch (Exception)
            {
                // The client is not going to get an answer; nothing useful to do.
            }
            finally
            {
                try { client.Close(); } catch (Exception) { }
            }
        }

        private void ServeConnection(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = (int)RequestBudget.TotalMilliseconds;
                client.SendTimeout = (int)RequestBudget.TotalMilliseconds;

                DateTime connectionDeadline = DateTime.UtcNow + ConnectionBudget;

                using (NetworkStream stream = client.GetStream())
                {
                    var reader = new RequestReader(stream, client.Client);

                    for (int served = 0; served < MaxRequestsPerConnection; served++)
                    {
                        if (DateTime.UtcNow >= connectionDeadline) return;

                        HttpRequest request;

                        try
                        {
                            reader.BeginRequest(connectionDeadline);
                            request = ReadRequest(reader, client);
                        }
                        catch (HttpProtocolException protocol)
                        {
                            Log.Debug("Web", "{0} rejected a request: {1} ({2})",
                                _name, protocol.Message, protocol.Status);
                            WriteError(stream, protocol.Status, protocol.Message);
                            return;
                        }

                        if (request == null) return;

                        var response = new HttpResponse { KeepAlive = request.KeepAlive };

                        bool handled;
                        try
                        {
                            handled = _handler(request, response);
                        }
                        catch (Exception ex)
                        {
                            Log.Exception("Web", ex, "Handler failed for " + request.Path);

                            // Keep the headers the handler already applied: they are the
                            // security policy for the surface, and a 500 without them is a
                            // page the browser will happily frame or sniff.
                            var failure = new HttpResponse { KeepAlive = false };
                            CopyHeaders(response, failure);
                            failure.Error(500, "internal-error", "The server hit an unexpected error.");
                            response = failure;
                            handled = true;
                        }

                        if (!handled)
                        {
                            // Reuse the response rather than replacing it: the handler has
                            // already applied the surface's security headers (CSP, nosniff,
                            // frame options) and a fresh object would drop all of them.
                            response.Error(404, "unknown-endpoint", "No such endpoint.");
                        }

                        // The response for the final request a connection is allowed to
                        // serve must say close; promising keep-alive and then dropping the
                        // socket is a framing lie the client only notices on its next retry.
                        if (served == MaxRequestsPerConnection - 1) response.KeepAlive = false;

                        WriteResponse(stream, request, response);

                        if (!response.KeepAlive || !request.KeepAlive) return;
                    }
                }
            }
            catch (IOException)
            {
                // Client went away mid-request; entirely normal.
            }
            catch (SocketException)
            {
                // Same.
            }
            catch (Exception ex)
            {
                Log.Exception("Web", ex, "Connection failed");
            }
            finally
            {
                Interlocked.Decrement(ref _activeConnections);
                try { client.Close(); } catch (Exception) { }
            }
        }

        private static void CopyHeaders(HttpResponse from, HttpResponse to)
        {
            foreach (KeyValuePair<string, string> header in from.Headers)
            {
                try { to.SetHeader(header.Key, header.Value); }
                catch (ArgumentException) { }
            }
        }

        /// <summary>Writes a parser-level error and lets the caller close the connection.</summary>
        private static void WriteError(NetworkStream stream, int status, string message)
        {
            try
            {
                var response = new HttpResponse { KeepAlive = false };
                response.SetHeader("X-Content-Type-Options", "nosniff");
                response.SetHeader("X-Frame-Options", "SAMEORIGIN");
                response.Error(status, ErrorCode(status), message);
                WriteResponse(stream, null, response);
            }
            catch (Exception)
            {
                // The socket is already unusable; the connection is closed regardless.
            }
        }

        private static string ErrorCode(int status)
        {
            switch (status)
            {
                case 400: return "bad-request";
                case 408: return "timeout";
                case 411: return "length-required";
                case 413: return "too-large";
                case 414: return "uri-too-long";
                case 417: return "expectation-failed";
                case 431: return "headers-too-large";
                case 505: return "version-not-supported";
                default: return "bad-request";
            }
        }

        // -- request parsing --------------------------------------------------

        private static HttpRequest ReadRequest(RequestReader reader, TcpClient client)
        {
            var request = new HttpRequest();

            string requestLine = null;

            // Skip leading blank lines, which some clients send after a keep-alive, but
            // bound the count so a stream of CRLFs cannot spin here forever.
            for (int blank = 0; blank <= MaxBlankLines; blank++)
            {
                requestLine = reader.ReadLine(MaxRequestLine, 414);
                if (requestLine == null) return null;
                if (requestLine.Length != 0) break;
            }

            if (requestLine == null || requestLine.Length == 0)
            {
                throw new HttpProtocolException(400, "Empty request line.");
            }

            // Split on runs of spaces: the request line is space-delimited but clients do
            // occasionally pad it, and a single-space split would misread those as garbage.
            string[] parts = requestLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3) throw new HttpProtocolException(400, "Malformed request line.");

            request.Method = parts[0].ToUpperInvariant();
            request.Version = parts[2];

            if (!IsToken(request.Method)) throw new HttpProtocolException(400, "Malformed method.");
            if (request.Version != "HTTP/1.0" && request.Version != "HTTP/1.1")
            {
                throw new HttpProtocolException(505, "Only HTTP/1.0 and HTTP/1.1 are supported.");
            }

            string target = parts[1];
            if (target != "*" && !target.StartsWith("/", StringComparison.Ordinal))
            {
                throw new HttpProtocolException(400, "Only origin-form request targets are accepted.");
            }

            int queryIndex = target.IndexOf('?');
            if (queryIndex >= 0)
            {
                request.RawPath = target.Substring(0, queryIndex);
                request.Query = target.Substring(queryIndex + 1);
            }
            else
            {
                request.RawPath = target;
            }

            // Decode before normalising: otherwise "%5c" becomes a separator only after
            // the ".." segments were already processed, and "..%5c..%5c" escapes the root.
            request.Path = DecodePath(request.RawPath);
            if (request.Path == null) throw new HttpProtocolException(400, "Malformed request path.");

            try
            {
                IPEndPoint remote = client.Client.RemoteEndPoint as IPEndPoint;
                request.RemoteAddress = remote == null ? "0.0.0.0" : remote.Address.ToString();
            }
            catch (Exception)
            {
                request.RemoteAddress = "0.0.0.0";
            }

            int headerBytes = 0;
            bool contentLengthSeen = false;
            bool transferEncodingSeen = false;

            while (true)
            {
                string line = reader.ReadLine(MaxHeaderLine, 431);
                if (line == null) throw new HttpProtocolException(400, "Headers ended unexpectedly.");
                if (line.Length == 0) break;

                headerBytes += line.Length + 2;
                if (headerBytes > MaxHeaders) throw new HttpProtocolException(431, "Header block too large.");

                if (line[0] == ' ' || line[0] == '\t')
                {
                    throw new HttpProtocolException(400, "Obsolete header line folding is not supported.");
                }

                int colon = line.IndexOf(':');
                if (colon <= 0) throw new HttpProtocolException(400, "Malformed header line.");

                string name = line.Substring(0, colon);
                string value = line.Substring(colon + 1).Trim();

                if (!IsToken(name)) throw new HttpProtocolException(400, "Malformed header name.");
                if (value.IndexOf('\r') >= 0 || value.IndexOf('\0') >= 0)
                {
                    throw new HttpProtocolException(400, "Header value contains a control character.");
                }

                // Two values for one framing header is exactly the ambiguity that lets a
                // front-end and a back-end disagree about the body length.
                if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (contentLengthSeen) throw new HttpProtocolException(400, "Duplicate Content-Length.");
                    contentLengthSeen = true;
                }
                else if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    if (transferEncodingSeen) throw new HttpProtocolException(400, "Duplicate Transfer-Encoding.");
                    transferEncodingSeen = true;
                }

                request.SetHeader(name, value);
            }

            string connection = request.Header("Connection");
            request.KeepAlive = connection == null || !HeaderHasToken(connection, "close");
            if (request.Version == "HTTP/1.0" && connection == null) request.KeepAlive = false;

            // -- framing ------------------------------------------------------
            string transferEncoding = request.Header("Transfer-Encoding");
            string contentLength = request.Header("Content-Length");

            if (transferEncoding != null && contentLength != null)
            {
                // RFC 7230 3.3.3: this combination must be treated as an error.
                throw new HttpProtocolException(400, "Content-Length and Transfer-Encoding are mutually exclusive.");
            }

            bool chunked = false;
            long length = 0;

            if (transferEncoding != null)
            {
                if (!IsExactlyChunked(transferEncoding))
                {
                    throw new HttpProtocolException(400, "Unsupported Transfer-Encoding.");
                }
                chunked = true;
            }

            if (contentLength != null)
            {
                if (!TryParseContentLength(contentLength, out length))
                {
                    throw new HttpProtocolException(400, "Malformed Content-Length.");
                }
                if (length > MaxBody) throw new HttpProtocolException(413, "Request body is too large.");
            }

            bool methodCarriesBody =
                request.Method == "POST" || request.Method == "PUT" || request.Method == "PATCH";

            if (!chunked && contentLength == null && methodCarriesBody)
            {
                // Without a length the server cannot know where the body ends, so the next
                // request would be read from the middle of this one. Demand a length.
                throw new HttpProtocolException(411, "This method requires a Content-Length.");
            }

            string expect = request.Header("Expect");
            bool wantsContinue = false;
            if (expect != null)
            {
                // Only the single 100-continue expectation is implemented; anything else
                // (including a list with an unknown extension) must be refused, not
                // honoured just because the string contains our token.
                if (!string.Equals(expect.Trim(), "100-continue", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HttpProtocolException(417, "Only '100-continue' is supported.");
                }
                wantsContinue = true;
            }

            // The interim response is sent only after the method and the size have been
            // validated: telling the client to send 2 MB and then rejecting it wastes the
            // transfer and is exactly what an attacker would like the server to do.
            if (wantsContinue && (chunked || length > 0))
            {
                byte[] interim = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                reader.Write(interim);
            }

            if (chunked)
            {
                request.BodyBytes = ReadChunked(reader);
            }
            else if (length > 0)
            {
                request.BodyBytes = reader.ReadExact((int)length);
            }

            if (request.BodyBytes.Length > 0) request.Body = Encoding.UTF8.GetString(request.BodyBytes);

            return request;
        }

        /// <summary>
        /// Parses a <c>Content-Length</c> value: digits only, no sign, no list.
        /// </summary>
        /// <remarks>
        /// <see cref="long.TryParse(string, out long)"/> would accept "+5", "-0" and
        /// leading whitespace. Each of those is either a negative length or a value a
        /// front-end may read differently, so the grammar is checked explicitly.
        /// </remarks>
        public static bool TryParseContentLength(string value, out long length)
        {
            length = 0;
            if (string.IsNullOrEmpty(value)) return false;

            string text = value.Trim();
            if (text.Length == 0 || text.Length > 18) return false;

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] < '0' || text[i] > '9') return false;
            }

            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out length);
        }

        /// <summary>
        /// True when the header consists of exactly one coding, <c>chunked</c>.
        /// </summary>
        /// <remarks>
        /// A substring test is wrong in both directions: it accepts <c>xchunked</c> and
        /// <c>chunked-sink</c>, and it rejects the only form this server can decode. The
        /// value is split into tokens and compared exactly.
        /// </remarks>
        public static bool IsExactlyChunked(string transferEncoding)
        {
            if (string.IsNullOrEmpty(transferEncoding)) return false;

            string[] tokens = transferEncoding.Split(',');
            if (tokens.Length != 1) return false;

            string token = tokens[0].Trim();
            return string.Equals(token, "chunked", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>True when a comma-separated header contains <paramref name="token"/>.</summary>
        public static bool HeaderHasToken(string header, string token)
        {
            if (string.IsNullOrEmpty(header)) return false;

            foreach (string part in header.Split(','))
            {
                if (string.Equals(part.Trim(), token, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>True for a valid RFC 7230 token (method and header names).</summary>
        public static bool IsToken(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > 64) return false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];

                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                          c == '!' || c == '#' || c == '$' || c == '%' || c == '&' || c == '\'' ||
                          c == '*' || c == '+' || c == '-' || c == '.' || c == '^' || c == '_' ||
                          c == '`' || c == '|' || c == '~';

                if (!ok) return false;
            }

            return true;
        }

        private static byte[] ReadChunked(RequestReader reader)
        {
            var body = new MemoryStream(1024);

            while (true)
            {
                string sizeLine = reader.ReadLine(256, 400);
                if (sizeLine == null) throw new HttpProtocolException(400, "Chunk size line is missing.");

                int semicolon = sizeLine.IndexOf(';');
                string hex = (semicolon >= 0 ? sizeLine.Substring(0, semicolon) : sizeLine).Trim();

                if (hex.Length == 0 || hex.Length > 16)
                {
                    throw new HttpProtocolException(400, "Malformed chunk size.");
                }

                long size;
                if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out size) || size < 0)
                {
                    throw new HttpProtocolException(400, "Malformed chunk size.");
                }

                if (size == 0) break;
                if (body.Length + size > MaxBody) throw new HttpProtocolException(413, "Chunked body is too large.");

                byte[] chunk = reader.ReadExact((int)size);
                body.Write(chunk, 0, chunk.Length);

                string terminator = reader.ReadLine(8, 400);
                if (terminator == null) throw new HttpProtocolException(400, "Chunk data ended unexpectedly.");
                if (terminator.Length != 0) throw new HttpProtocolException(400, "Chunk is missing its CRLF.");
            }

            // Trailers must be consumed even though they are ignored: leaving them in the
            // stream would make them the start of the next request on a keep-alive socket.
            int trailerBytes = 0;
            while (true)
            {
                string line = reader.ReadLine(MaxHeaderLine, 431);
                if (line == null) throw new HttpProtocolException(400, "Trailer block ended unexpectedly.");
                if (line.Length == 0) break;

                trailerBytes += line.Length + 2;
                if (trailerBytes > MaxHeaders) throw new HttpProtocolException(431, "Trailer block too large.");
            }

            return body.ToArray();
        }

        /// <summary>
        /// Decodes percent escapes, then normalises separators and dot segments.
        /// Returns <c>null</c> for a malformed escape, a NUL or an undecodable byte.
        /// </summary>
        public static string DecodePath(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath)) return "/";

            string decoded;
            if (!TryPercentDecode(rawPath, out decoded)) return null;
            if (decoded.IndexOf('\0') >= 0) return null;

            // Backslashes are separators on Windows, so they are folded to '/' *after*
            // decoding; "..%5c..%5c" must be seen as "../../" before segments are removed.
            string path = decoded.Replace('\\', '/');

            var segments = new List<string>();
            foreach (string segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment == ".") continue;

                if (segment == "..")
                {
                    if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                    continue;
                }

                segments.Add(segment);
            }

            return "/" + string.Join("/", segments.ToArray());
        }

        /// <summary>Normalises a path. Kept as the public name used by older callers.</summary>
        public static string NormalisePath(string rawPath)
        {
            return DecodePath(rawPath);
        }

        /// <summary>
        /// Decodes percent escapes into bytes, then UTF-8 into text. A "%" that is not
        /// followed by two hex digits is an error, not a literal percent sign: browsers
        /// never send one, and accepting it hides an attempt to confuse a parser.
        /// </summary>
        private static bool TryPercentDecode(string text, out string decoded)
        {
            decoded = null;
            var bytes = new List<byte>(text.Length);

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];

                if (c == '%')
                {
                    if (i + 2 >= text.Length) return false;

                    int high = HexValue(text[i + 1]);
                    int low = HexValue(text[i + 2]);
                    if (high < 0 || low < 0) return false;

                    bytes.Add((byte)((high << 4) | low));
                    i += 2;
                }
                else if (c < 0x80)
                {
                    bytes.Add((byte)c);
                }
                else
                {
                    byte[] encoded = Encoding.UTF8.GetBytes(new[] { c });
                    bytes.AddRange(encoded);
                }
            }

            try
            {
                // Strict decoding: invalid UTF-8 bytes (for example %ff) must fail the
                // request instead of becoming replacement characters that a downstream
                // router may interpret differently.
                decoded = new UTF8Encoding(false, true).GetString(bytes.ToArray());
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        // -- response ---------------------------------------------------------

        private static void WriteResponse(NetworkStream stream, HttpRequest request, HttpResponse response)
        {
            bool isHead = request != null && request.Method == "HEAD";

            var head = new StringBuilder(256);
            head.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(ReasonPhrase(response.Status)).Append("\r\n");
            head.Append("Date: ").Append(DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
            head.Append("Server: DartScape\r\n");
            head.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");

            bool bodyPermitted = response.Status != 204 && response.Status != 304;
            int contentLength = bodyPermitted ? response.Body.Length : 0;

            // HEAD carries the length the matching GET would have, so a cache can size
            // the object without downloading it. The body itself is never written.
            head.Append("Content-Length: ").Append(contentLength).Append("\r\n");

            foreach (KeyValuePair<string, string> header in response.Headers)
            {
                // Defense in depth: SetHeader already refuses CR/LF, but a response that
                // splits in two is bad enough that the writer checks as well.
                if (HasControl(header.Key) || HasControl(header.Value)) continue;

                head.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            }

            head.Append("Connection: ").Append(response.KeepAlive ? "keep-alive" : "close").Append("\r\n");
            head.Append("\r\n");

            byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
            stream.Write(headBytes, 0, headBytes.Length);

            if (bodyPermitted && !isHead && response.Body.Length > 0)
            {
                stream.Write(response.Body, 0, response.Body.Length);
            }

            stream.Flush();
        }

        private static bool HasControl(string text)
        {
            if (text == null) return false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || c == '\0') return true;
            }
            return false;
        }

        private static string ReasonPhrase(int status)
        {
            switch (status)
            {
                case 200: return "OK";
                case 204: return "No Content";
                case 301: return "Moved Permanently";
                case 302: return "Found";
                case 304: return "Not Modified";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 408: return "Request Timeout";
                case 411: return "Length Required";
                case 413: return "Payload Too Large";
                case 414: return "URI Too Long";
                case 417: return "Expectation Failed";
                case 422: return "Unprocessable Entity";
                case 429: return "Too Many Requests";
                case 431: return "Request Header Fields Too Large";
                case 500: return "Internal Server Error";
                case 503: return "Service Unavailable";
                case 505: return "HTTP Version Not Supported";
                default: return "OK";
            }
        }

        public void Stop()
        {
            _running = false;

            try { if (_listener != null) _listener.Stop(); } catch (Exception) { }

            Thread thread = _acceptThread;
            if (thread != null) thread.Join(TimeSpan.FromSeconds(2));
        }

        public void Dispose()
        {
            Stop();

            try { if (_listener != null) _listener.Server.Close(); } catch (Exception) { }
            _listener = null;
        }

        /// <summary>
        /// Buffered reader with a hard deadline for the current request.
        /// </summary>
        /// <remarks>
        /// <c>ReceiveTimeout</c> applies to one read, so it cannot bound a request: a
        /// client that sends a byte every 14 seconds never trips it. This class keeps an
        /// absolute deadline and shrinks the socket timeout to the time that is left
        /// before every read, so the whole request is bounded no matter the pace.
        /// </remarks>
        private sealed class RequestReader
        {
            private readonly NetworkStream _stream;
            private readonly Socket _socket;
            private DateTime _deadlineUtc;

            public RequestReader(NetworkStream stream, Socket socket)
            {
                _stream = stream;
                _socket = socket;
                _deadlineUtc = DateTime.UtcNow + RequestBudget;
            }

            public void BeginRequest(DateTime connectionDeadline)
            {
                DateTime requestDeadline = DateTime.UtcNow + RequestBudget;
                _deadlineUtc = requestDeadline < connectionDeadline ? requestDeadline : connectionDeadline;
            }

            public void Write(byte[] bytes)
            {
                try
                {
                    _stream.Write(bytes, 0, bytes.Length);
                    _stream.Flush();
                }
                catch (IOException)
                {
                    throw new HttpProtocolException(400, "The client stopped reading.");
                }
                catch (ObjectDisposedException)
                {
                    throw new HttpProtocolException(400, "The connection was closed.");
                }
            }

            /// <summary>Reads one CRLF-terminated line, or <c>null</c> at end of stream.</summary>
            public string ReadLine(int maxLength, int tooLongStatus)
            {
                var bytes = new List<byte>(64);

                while (true)
                {
                    int value = ReadByte();
                    if (value < 0) return null;

                    if (value == '\n')
                    {
                        int count = bytes.Count;
                        if (count > 0 && bytes[count - 1] == '\r') count--;
                        return Encoding.ASCII.GetString(bytes.GetRange(0, count).ToArray());
                    }

                    if (bytes.Count >= maxLength)
                    {
                        throw new HttpProtocolException(tooLongStatus, "A line in the request is too long.");
                    }

                    bytes.Add((byte)value);
                }
            }

            /// <summary>Reads exactly <paramref name="count"/> bytes or fails with 400.</summary>
            public byte[] ReadExact(int count)
            {
                var buffer = new byte[count];
                int offset = 0;

                while (offset < count)
                {
                    ApplyTimeout();

                    int read;
                    try
                    {
                        read = _stream.Read(buffer, offset, count - offset);
                    }
                    catch (IOException ex)
                    {
                        if (IsTimeout(ex)) throw new HttpProtocolException(408, "The request took too long to arrive.");
                        throw new HttpProtocolException(400, "Request body ended unexpectedly.");
                    }
                    catch (SocketException ex)
                    {
                        if (IsTimeout(ex)) throw new HttpProtocolException(408, "The request took too long to arrive.");
                        throw new HttpProtocolException(400, "Request body ended unexpectedly.");
                    }
                    catch (ObjectDisposedException)
                    {
                        throw new HttpProtocolException(400, "The connection was closed.");
                    }

                    if (read <= 0) throw new HttpProtocolException(400, "Request body ended unexpectedly.");
                    offset += read;
                }

                return buffer;
            }

            private int ReadByte()
            {
                ApplyTimeout();

                try
                {
                    return _stream.ReadByte();
                }
                catch (IOException ex)
                {
                    if (IsTimeout(ex)) throw new HttpProtocolException(408, "The request took too long to arrive.");
                    return -1;
                }
                catch (SocketException ex)
                {
                    if (IsTimeout(ex)) throw new HttpProtocolException(408, "The request took too long to arrive.");
                    return -1;
                }
                catch (ObjectDisposedException)
                {
                    return -1;
                }
            }

            /// <summary>True when a socket read failed because its receive timeout fired.</summary>
            private static bool IsTimeout(Exception ex)
            {
                SocketException socket = ex as SocketException;
                if (socket == null && ex != null) socket = ex.InnerException as SocketException;
                if (socket == null) return false;

                return socket.SocketErrorCode == SocketError.TimedOut || socket.ErrorCode == 10060;
            }

            private void ApplyTimeout()
            {
                int remaining = (int)(_deadlineUtc - DateTime.UtcNow).TotalMilliseconds;

                if (remaining <= 0)
                {
                    throw new HttpProtocolException(408, "The request took too long to arrive.");
                }

                try { _socket.ReceiveTimeout = remaining; }
                catch (Exception) { }
            }
        }
    }
}
