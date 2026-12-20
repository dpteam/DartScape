using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using DartScape.Core.Cache;
using DartScape.Core.Crypto;
using DartScape.Core.Diagnostics;
using DartScape.Core.Protocol;
using DartScape.Game;


namespace DartScape.Client.Net
{
    /// <summary>Connection states the client UI reacts to.</summary>
    public enum ConnectionState
    {
        Disconnected = 0,
        Connecting = 1,
        LoggingIn = 2,
        Connected = 3,
        Failed = 4
    }

    /// <summary>
    /// The client's connection: login handshake, then a packet loop that frames inbound
    /// packets for the UI thread to decode.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The socket is read on a background thread, but the reader thread does nothing except
    /// frame: it reads <c>[opcode][length][payload]</c> into a queue and never touches
    /// <see cref="ClientWorld"/>. The UI thread drains the queue through <see cref="Pump"/>
    /// once per frame, before advancing and rendering. Mutating the world (and its plain
    /// <c>List&lt;T&gt;</c> collections) from the reader while the renderer walked the same
    /// lists caused <c>ArgumentOutOfRangeException</c> crashes whenever a list changed between
    /// a <c>Count</c> check and an index.
    /// </para>
    /// <para>
    /// The reader thread and the login worker both write <see cref="State"/> and
    /// <see cref="LastError"/> while the UI reads them, so those two properties are backed
    /// by volatile fields; a stale read would otherwise keep the UI on the previous state.
    /// </para>
    /// <para>
    /// Outbound packets go through a lock. They are small and infrequent enough that a
    /// queue would be more machinery than it is worth.
    /// </para>
    /// </remarks>
    public sealed class GameClient
    {
        /// <summary>Size of the RSA login block: 128 bytes for a 1024-bit key.</summary>
        public const int LoginBlockSize = 128;

        /// <summary>Upper bound of packets decoded per <see cref="Pump"/> call.</summary>
        /// <remarks>
        /// A burst (for example the initial sync after login) must not stall a frame; any
        /// remainder stays queued for the next tick.
        /// </remarks>
        public const int MaxPacketsPerPump = 64;

        private const int MaxPayload = 8192;

        /// <summary>
        /// How often a connected client repeats the activity packet when it has sent nothing else.
        /// </summary>
        /// <remarks>
        /// The server reads with a finite timeout and used to drop a session on the first
        /// one. Ten seconds is well inside the server's idle deadline, so a player standing
        /// still never reaches it; the cost is one three-byte frame every ten seconds.
        /// </remarks>
        public const int KeepAliveIntervalMs = 10000;

        /// <summary>
        /// The 317 activity packet: empty payload, and the server counts it as activity.
        /// </summary>
        /// <remarks>
        /// <see cref="Protocol.InIdle"/> means the player is actually away from the keyboard,
        /// and <see cref="Protocol.InFocusChange"/> only fires on a window focus change.
        /// <c>InActivity</c> is the one opcode whose meaning is "still connected here",
        /// so reusing it needs no protocol extension on either side.
        /// </remarks>
        public const int KeepAliveOpcode = Protocol.InActivity;

        private readonly ClientConfig _config;
        private readonly ClientWorld _world;

        private TcpClient _socket;
        private NetworkStream _stream;
        private Thread _reader;
        private IsaacRandom _outboundIsaac;
        private readonly object _writeLock = new object();
        private volatile bool _closed;

        // Monotonic timestamp of the last frame actually written, used by the keep-alive.
        // On x86 a 64-bit field can tear, so both reads and writes go through Interlocked
        // even though the writer holds _writeLock and the reader is the UI thread.
        private long _lastSendMs;

        // Incremented on every connect attempt and on disconnect; a worker or reader from an
        // older generation must not overwrite the state of the current one.
        private int _generation;

        private volatile ConnectionState _state = ConnectionState.Disconnected;
        private volatile string _lastError;

        /// <summary>One framed packet waiting for the UI thread to decode it.</summary>
        private struct IncomingFrame
        {
            public int Opcode;
            public byte[] Payload;
        }

        private readonly Queue<IncomingFrame> _incoming = new Queue<IncomingFrame>();
        private readonly object _incomingLock = new object();
        private bool _decoderResetPending;
        private bool _worldResetPending;
        private bool _welcomePending;
        private int _pendingPrivilege;
        private int _pendingFlagged;

        /// <summary>
        /// The client's own collision map and pathfinder.
        /// </summary>
        /// <remarks>
        /// The client paths locally so movement starts on the click, and the server paths again
        /// on its own map so a modified client cannot walk through a wall. Both build from the
        /// same <see cref="WorldTerrain"/>, so they agree without exchanging data.
        /// </remarks>
        private CollisionMap _collision;
        private PathFinder _paths;
        private int _collisionCentreX;
        private int _collisionCentreY;

        /// <summary>
        /// Rebuilds the local collision window around the player.
        /// </summary>
        /// <remarks>
        /// Called when the player has moved far enough that the 104x104 window no longer covers
        /// what they can see. Until the real landscape loader exists this is generated from the
        /// procedural terrain.
        /// </remarks>
        private void EnsureCollision(int x, int y)
        {
            if (_collision != null)
            {
                int dx = x - _collisionCentreX;
                int dy = y - _collisionCentreY;

                if (Math.Abs(dx) < CollisionMap.Size / 2 - 20 && Math.Abs(dy) < CollisionMap.Size / 2 - 20)
                {
                    return;
                }
            }

            var map = new CollisionMap(x - CollisionMap.Size / 2, y - CollisionMap.Size / 2);

            // The client paths on the same landscape the server validates against, so a click
            // produces a path the server will accept rather than one it has to correct.
            WorldMap worldMap = Rendering.Terrain.Map;

            if (worldMap != null)
            {
                worldMap.BuildCollision(map, x, y, CollisionMap.Size / 2);
            }
            else
            {
                WorldTerrain.BuildCollision(map, x, y, CollisionMap.Size / 2);
            }

            _collision = map;
            _paths = new PathFinder(map);
            _collisionCentreX = x;
            _collisionCentreY = y;
        }

        public GameClient(ClientConfig config, ClientWorld world)
        {
            _config = config;
            _world = world;
        }

        /// <summary>Current connection state.</summary>
        public ConnectionState State
        {
            get { return _state; }
        }

        /// <summary>Human readable reason for the last failure.</summary>
        public string LastError
        {
            get { return _lastError; }
        }

        /// <summary>Raised when the state changes, on the thread that changed it.</summary>
        public event Action<ConnectionState> StateChanged;

        /// <summary>Round-trip time to the server in milliseconds, or -1.</summary>
        public int PingMs = -1;

        private bool IsCurrent(int generation)
        {
            return Thread.VolatileRead(ref _generation) == generation;
        }

        private void SetState(ConnectionState state, string error = null)
        {
            _state = state;
            if (error != null) _lastError = error;

            Action<ConnectionState> handler = StateChanged;
            if (handler != null)
            {
                try { handler(state); } catch (Exception) { }
            }
        }

        /// <summary>
        /// Sets the state only if this attempt is still the active connection.
        /// </summary>
        /// <remarks>
        /// A reader or login worker from a previous attempt exits late and would otherwise
        /// overwrite the state of a reconnect with "Disconnected" or "Failed".
        /// </remarks>
        private void SetStateIfCurrent(int generation, ConnectionState state, string error = null)
        {
            if (!IsCurrent(generation)) return;
            SetState(state, error);
        }

        /// <summary>Connects and logs in on a background thread.</summary>
        public void Connect(string host, int port, string name, string password)
        {
            ConnectionState current = _state;
            if (current == ConnectionState.Connecting || current == ConnectionState.LoggingIn) return;

            // A new attempt must start with a clean closed flag; it was previously never
            // reset, so after any disconnect every later attempt showed Connected and then
            // Disconnected in the same tick because both send and read saw _closed == true.
            int generation = Interlocked.Increment(ref _generation);
            _closed = false;
            _lastError = null;
            Interlocked.Exchange(ref _lastSendMs, DartScape.Core.TimeUtil.MonotonicMs());

            RequestSessionReset();

            lock (_writeLock)
            {
                _outboundIsaac = null;
            }

            SetState(ConnectionState.Connecting, null);

            var thread = new Thread(() => ConnectWorker(generation, host, port, name, password))
            {
                IsBackground = true,
                Name = "DartScape.Login"
            };
            thread.Start();
        }

        private void ConnectWorker(int generation, string host, int port, string name, string password)
        {
            TcpClient socket = null;
            NetworkStream stream = null;

            try
            {
                socket = new TcpClient();
                socket.NoDelay = true;

                IAsyncResult result = socket.BeginConnect(host, port, null, null);
                if (!result.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(8)))
                {
                    // Close the socket to abort the pending connect. Returning without this
                    // left the socket (and its async connect) dangling until GC finalised it.
                    try { socket.Close(); } catch (Exception) { }
                    SetStateIfCurrent(generation, ConnectionState.Failed, "Connection timed out.");
                    return;
                }
                socket.EndConnect(result);

                stream = socket.GetStream();
                stream.ReadTimeout = 15000;
                stream.WriteTimeout = 15000;

                // Publish before the handshake so Disconnect can abort a slow login.
                lock (_writeLock)
                {
                    if (!IsCurrent(generation) || _closed)
                    {
                        CloseTransport(socket, stream);
                        return;
                    }

                    _socket = socket;
                    _stream = stream;
                }

                SetStateIfCurrent(generation, ConnectionState.LoggingIn, null);

                IsaacRandom inbound;
                IsaacRandom outbound;
                if (!Handshake(generation, stream, name, password, out inbound, out outbound))
                {
                    // Handshake failure paths all return false; the transport and its TCP
                    // handle must be released here or every failed attempt leaks one.
                    CloseTransport(socket, stream);
                    return;
                }

                if (!IsCurrent(generation) || _closed)
                {
                    CloseTransport(socket, stream);
                    return;
                }

                lock (_writeLock)
                {
                    _outboundIsaac = outbound;
                }

                // Blocking reads from here on. NetworkStream rejects 0: its setter only
                // accepts Timeout.Infinite (-1) or a positive value, and 0 throws
                // ArgumentOutOfRangeException, which is exactly the failure this used to
                // produce the instant login succeeded.
                stream.ReadTimeout = Timeout.Infinite;

                // Start the heartbeat from the moment the session is usable, not from the
                // first Pump after login: the handshake itself sent bytes on the stream but
                // not through Send(), which is the only place that stamps _lastSendMs.
                Interlocked.Exchange(ref _lastSendMs, DartScape.Core.TimeUtil.MonotonicMs());
                SetStateIfCurrent(generation, ConnectionState.Connected, null);

                _reader = new Thread(() => ReadLoop(generation, socket, stream, inbound))
                {
                    IsBackground = true,
                    Name = "DartScape.Reader"
                };
                _reader.Start();
            }
            catch (SocketException ex)
            {
                CloseTransport(socket, stream);
                SetStateIfCurrent(generation, ConnectionState.Failed,
                    "Cannot reach " + host + ":" + port + " (" + ex.SocketErrorCode + ").");
            }
            catch (IOException ex)
            {
                CloseTransport(socket, stream);
                SetStateIfCurrent(generation, ConnectionState.Failed, ex.Message);
            }
            catch (Exception ex)
            {
                CloseTransport(socket, stream);
                if (IsCurrent(generation)) Log.Exception("Client", ex, "Login failed");
                SetStateIfCurrent(generation, ConnectionState.Failed, ex.Message);
            }
        }

        // -- transport lifetime -----------------------------------------------

        /// <summary>
        /// Closes one transport and clears the fields only if they still refer to it.
        /// </summary>
        /// <remarks>
        /// Every exit path (timeout, handshake failure, exception, reader exit) goes through
        /// here. Previously only <see cref="Disconnect"/> closed the socket, so attempts that
        /// failed during connect or login leaked a TCP handle and a retry overwrote the field
        /// that held it.
        /// </remarks>
        private void CloseTransport(TcpClient socket, NetworkStream stream)
        {
            try { if (stream != null) stream.Dispose(); } catch (Exception) { }
            try { if (socket != null) socket.Close(); } catch (Exception) { }

            lock (_writeLock)
            {
                if (ReferenceEquals(_stream, stream)) _stream = null;
                if (ReferenceEquals(_socket, socket)) _socket = null;
            }
        }

        /// <summary>Closes whatever transport is currently published.</summary>
        private void CloseCurrentTransport()
        {
            TcpClient socket;
            NetworkStream stream;

            lock (_writeLock)
            {
                socket = _socket;
                stream = _stream;
                _socket = null;
                _stream = null;
            }

            try { if (stream != null) stream.Dispose(); } catch (Exception) { }
            try { if (socket != null) socket.Close(); } catch (Exception) { }
        }

        /// <summary>
        /// Clears queued frames and asks the next <see cref="Pump"/> to reset the decoder and
        /// world on the UI thread.
        /// </summary>
        /// <remarks>
        /// The reset is deferred to <see cref="Pump"/> rather than performed on the reader
        /// thread because <see cref="ClientWorld"/> must only be mutated on the thread that
        /// renders it. Clearing the queue at the same time drops any stale frames from the
        /// session that just ended.
        /// </remarks>
        private void RequestSessionReset()
        {
            lock (_incomingLock)
            {
                _incoming.Clear();
                _decoderResetPending = true;
                _worldResetPending = true;
                _welcomePending = false;
            }
        }

        // -- handshake --------------------------------------------------------

        private bool Handshake(int generation, NetworkStream stream, string name, string password,
            out IsaacRandom inbound, out IsaacRandom outbound)
        {
            inbound = null;
            outbound = null;

            // Step 1: preamble.
            var preamble = new byte[2];
            preamble[0] = 14;
            preamble[1] = (byte)(NameHash(name) >> 16 & 31);
            stream.Write(preamble, 0, 2);
            stream.Flush();

            // Step 2: seed + status + public modulus.
            var header = new byte[9];
            if (!ReadExact(stream, header, 9))
            {
                SetStateIfCurrent(generation, ConnectionState.Failed, "Server closed the connection.");
                return false;
            }

            if (header[8] != 0)
            {
                SetStateIfCurrent(generation, ConnectionState.Failed,
                    "Server is not accepting logins (" + header[8] + ").");
                return false;
            }

            var modulusBytes = new byte[128];
            if (!ReadExact(stream, modulusBytes, modulusBytes.Length))
            {
                SetStateIfCurrent(generation, ConnectionState.Failed, "Server sent a truncated key.");
                return false;
            }

            // Step 3: build the credential block.
            var seed = new int[4];
            long serverSeed = 0;
            for (int i = 0; i < 8; i++) serverSeed = (serverSeed << 8) | header[i];

            var random = new Random();
            seed[0] = random.Next(1, 99999999);
            seed[1] = random.Next(1, 99999999);
            seed[2] = (int)(serverSeed >> 32);
            seed[3] = (int)serverSeed;

            var block = new PacketBuffer(256);
            block.WriteByte(0x0A);
            for (int i = 0; i < 4; i++) block.WriteInt(seed[i]);
            block.WriteInt(random.Next(1, int.MaxValue));      // uid
            block.WriteString(name);
            block.WriteString(password);
            block.WriteByte(16);                               // login (18 = reconnect)
            block.WriteByte(0);                                // length byte, filled below
            block.WriteByte(255);
            block.WriteShort(_config.Revision);
            block.WriteByte(0);                                // low memory
            for (int i = 0; i < 9; i++) block.WriteInt(0);     // CRCs, unused

            byte[] plain = block.ToArray();
            var padded = new byte[LoginBlockSize];
            Buffer.BlockCopy(plain, 0, padded, 0, Math.Min(plain.Length, padded.Length));

            // Fix the informational length byte.
            padded[2 + 4 * 4 + 4 + TextEncoding.GetBytes(name).Length + 1 +
                   TextEncoding.GetBytes(password).Length + 1] = (byte)(plain.Length & 0xFF);

            // Step 4: raw RSA with the server's modulus.
            var modulus = RsaKeyPair.FromBigEndian(modulusBytes, 0, modulusBytes.Length);
            var key = new RsaKeyPair(modulus, new System.Numerics.BigInteger(65537), System.Numerics.BigInteger.Zero);
            byte[] cipher = key.EncryptBlock(padded, 0);

            stream.Write(cipher, 0, cipher.Length);
            stream.Flush();

            // Step 5: ISAAC streams.
            LoginServiceCompat(seed, out inbound, out outbound);

            // Step 6: status.
            int status = stream.ReadByte();
            if (status < 0)
            {
                SetStateIfCurrent(generation, ConnectionState.Failed,
                    "Server closed the connection during login.");
                return false;
            }

            if (status != 2)
            {
                SetStateIfCurrent(generation, ConnectionState.Failed, DescribeLoginFailure(status));
                return false;
            }

            int privilege = stream.ReadByte();
            int flagged = stream.ReadByte();

            // The login worker is not the UI thread, so it must not touch ClientWorld. The
            // privilege and welcome line are parked here and applied by Pump on the UI thread
            // together with the reset, before any queued update packet is decoded.
            lock (_incomingLock)
            {
                _pendingPrivilege = privilege < 0 ? 0 : privilege;
                _pendingFlagged = flagged;
                _welcomePending = true;
            }

            return true;
        }

        /// <summary>Builds the ISAAC pair exactly as the server does.</summary>
        private static void LoginServiceCompat(int[] seed, out IsaacRandom inbound, out IsaacRandom outbound)
        {
            var clientSeed = new int[4];
            Array.Copy(seed, clientSeed, 4);
            outbound = new IsaacRandom(clientSeed);            // client -> server

            var serverSeed = new int[4];
            for (int i = 0; i < 4; i++) serverSeed[i] = unchecked(seed[i] + 50);
            inbound = new IsaacRandom(serverSeed);             // server -> client
        }

        private static string DescribeLoginFailure(int status)
        {
            switch (status)
            {
                case 3: return "That account does not exist, or registration is closed.";
                case 4: return "Incorrect password.";
                case 5: return "Your client is out of date.";
                case 6: return "That account is already logged in.";
                case 7: return "The world is full.";
                case 9: return "Too many login attempts; please wait a moment.";
                case 20: return "The server could not read your login block.";
                default: return "Login refused (code " + status + ").";
            }
        }

        private static long NameHash(string name)
        {
            long value = 0;
            foreach (char c in (name ?? string.Empty).ToLowerInvariant())
            {
                value = value * 37 + (c - 96);
            }
            return value;
        }

        // -- packet loop ------------------------------------------------------

        private void ReadLoop(int generation, TcpClient socket, NetworkStream stream, IsaacRandom inboundIsaac)
        {
            var header = new byte[3];
            var payload = new byte[MaxPayload];

            try
            {
                while (!_closed && IsCurrent(generation))
                {
                    if (!ReadExact(stream, header, 3)) break;

                    int opcode = (header[0] ^ inboundIsaac.NextInt()) & 0xFF;
                    int length = (header[1] << 8) | header[2];

                    if (length < 0 || length > payload.Length) break;
                    if (length > 0 && !ReadExact(stream, payload, length)) break;

                    // Copy out of the shared read buffer: the queue owns the frame until the
                    // UI thread decodes it. This thread never touches ClientWorld.
                    var body = new byte[length];
                    if (length > 0) Buffer.BlockCopy(payload, 0, body, 0, length);

                    lock (_incomingLock)
                    {
                        _incoming.Enqueue(new IncomingFrame { Opcode = opcode, Payload = body });
                    }
                }
            }
            catch (IOException)
            {
                // Normal when the server closes the socket.
            }
            catch (ObjectDisposedException)
            {
                // Disconnect() closed the stream under the blocking read. That is a
                // deliberate disconnect, not a read failure, and must not be logged as one.
            }
            catch (Exception ex)
            {
                // A failure after the connection was deliberately replaced/closed is also
                // just the disconnect draining; only report errors on the active session.
                if (IsCurrent(generation) && !_closed)
                {
                    Log.Exception("Client", ex, "Read loop failed");
                }
            }
            finally
            {
                CloseTransport(socket, stream);

                if (IsCurrent(generation))
                {
                    _closed = true;
                    RequestSessionReset();
                    SetState(ConnectionState.Disconnected, "Connection closed.");
                }
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        // -- sending ----------------------------------------------------------

        /// <summary>Sends one packet. Safe from any thread.</summary>
        public void Send(int opcode, Action<PacketBuffer> writer)
        {
            if (_closed) return;

            var payload = new PacketBuffer(128);
            if (writer != null) writer(payload);
            byte[] body = payload.ToArray();

            if (body.Length > 0xFFFF) return;

            var frame = new byte[3 + body.Length];
            frame[1] = (byte)(body.Length >> 8);
            frame[2] = (byte)body.Length;
            Buffer.BlockCopy(body, 0, frame, 3, body.Length);

            bool failed = false;

            lock (_writeLock)
            {
                NetworkStream stream = _stream;
                if (_closed || stream == null || _outboundIsaac == null) return;

                // The ISAAC word and the bytes it encodes must be produced under the same
                // lock. Calling NextInt outside it let two senders consume the keystream in
                // the opposite order to their writes, scrambling every opcode after that.
                frame[0] = (byte)(opcode ^ _outboundIsaac.NextInt());

                try
                {
                    stream.Write(frame, 0, frame.Length);
                    Interlocked.Exchange(ref _lastSendMs, DartScape.Core.TimeUtil.MonotonicMs());
                }
                catch (IOException)
                {
                    // Normal disconnect path; also close so the reader's blocking read unblocks.
                    _closed = true;
                    failed = true;
                }
                catch (ObjectDisposedException)
                {
                    // A concurrent Disconnect() disposed the stream. Handle it as a normal
                    // disconnect instead of letting it escape to Application.ThreadException.
                    _closed = true;
                    failed = true;
                }
            }

            if (failed) CloseCurrentTransport();
        }

        /// <summary>
        /// True once an otherwise silent connection is due for a keep-alive.
        /// </summary>
        /// <remarks>
        /// Kept as a pure function so the timing can be tested without a socket. Any
        /// outbound packet resets the timer, so walking or chatting suppresses heartbeats
        /// instead of stacking them on top of real traffic.
        /// </remarks>
        public static bool ShouldSendKeepAlive(long lastSendMs, long nowMs, int intervalMs)
        {
            if (intervalMs <= 0) return false;
            return nowMs - lastSendMs >= intervalMs;
        }

        /// <summary>
        /// Sends the activity packet when the connection has been quiet for an interval.
        /// </summary>
        /// <remarks>
        /// Called from <see cref="Pump"/>, which the window invokes once per frame and the
        /// tests invoke in place of the frame timer. A dedicated thread would add a timer
        /// and a lifetime to manage; the frame tick is already guaranteed to run for as
        /// long as the client is displaying the world.
        /// </remarks>
        private void TickKeepAlive()
        {
            if (_closed || _state != ConnectionState.Connected) return;

            long lastSendMs = Interlocked.Read(ref _lastSendMs);
            if (!ShouldSendKeepAlive(lastSendMs, DartScape.Core.TimeUtil.MonotonicMs(), KeepAliveIntervalMs)) return;

            // A null writer produces a three-byte frame: opcode plus a zero length. The
            // server dispatches it like any other packet and refreshes LastActivityUtc.
            Send(KeepAliveOpcode, null);
        }

        /// <summary>
        /// Sends a walk request: the path the client computed, in the original's format.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The original sends the whole path, not a destination, and the server applies one tile
        /// per tick. That is what makes movement feel immediate: the client starts walking the
        /// instant you click, without waiting a round trip.
        /// </para>
        /// <para>
        /// The layout, which is easy to get subtly wrong:
        /// </para>
        /// <code>
        ///   [opcode][len = 2n + 3][x: LEShortA][(dx,dy) pairs][y: LEShort][run: byte]
        /// </code>
        /// <para>
        /// The wire carries corner waypoints, not every tile: the reference collapses its path
        /// to the tiles where the direction changes and caps that list at 25. The anchor is the
        /// first collapsed waypoint (the first corner nearest the player, or the destination
        /// itself for a straight path), and every delta is relative to that anchor, not to the
        /// previous waypoint. Coordinates are world coordinates, so the anchor carries the full
        /// position and the deltas are small signed bytes. Local prediction still uses the full
        /// per-tile path.
        /// </para>
        /// </remarks>
        /// <summary>
        /// Checks whether the local player could walk to a tile right now.
        /// </summary>
        /// <remarks>
        /// Used by the hover highlight so an unreachable tile is visibly marked before the
        /// click, instead of the click vanishing into a silent pathfinder miss.
        /// </remarks>
        public bool CanReach(int worldX, int worldY)
        {
            ClientPlayer me = _world.Me;
            if (me == null) return false;

            if (worldX == me.X && worldY == me.Y) return true;

            EnsureCollision(me.X, me.Y);
            if (_paths == null) return false;

            Position from = new Position(me.X, me.Y, me.Plane);
            Position to = new Position(worldX, worldY, me.Plane);

            List<Position> found = _paths.Find(from, to, false);
            if (found == null || found.Count == 0) return false;

            Position last = found[found.Count - 1];
            return last.X == worldX && last.Y == worldY;
        }

        /// <summary>
        /// Sends a walk request: the path the client computed, in the original's format.
        /// </summary>
        /// <returns>True when a path was found and local prediction started.</returns>
        public bool WalkTo(int worldX, int worldY)
        {
            ClientPlayer me = _world.Me;
            if (me == null) return false;

            // Make sure the local collision window covers where the player is now.
            EnsureCollision(me.X, me.Y);

            Position from = new Position(me.X, me.Y, me.Plane);
            Position to = new Position(worldX, worldY, me.Plane);

            if (from == to) return false;

            List<Position> found = _paths != null ? _paths.Find(from, to) : null;

            // No path at all means nothing is reachable from here. Walking straight to the
            // clicked tile in that case would be a teleport across whatever is in the way, so
            // the click is simply ignored — the caller marks it unreachable instead.
            if (found == null || found.Count == 0) return false;

            // Guard against a pathfinder result that does not start next to the player: a gap
            // there is a teleport, and the walk would look like a jump. This check belongs to
            // the per-tile path; collapsed corners can be many tiles from the player.
            if (found[0].ChebyshevDistance(from) != 1) return false;

            List<Position> waypoints = PathFinder.CollapseWaypoints(from, found);
            if (waypoints.Count == 0) return false;

            int anchorX = waypoints[0].X;
            int anchorY = waypoints[0].Y;
            int count = waypoints.Count;

            // Move locally right now. The server is told the destination and will re-path from
            // its own map; this is what makes the step start on the click instead of a round
            // trip later.
            _world.SetLocalPath(found, DartScape.Core.TimeUtil.MonotonicMs());

            Send(164, buffer =>
            {
                // No explicit length byte: this protocol frames every packet as
                // [opcode][length:2][payload], so the original's leading size byte would be a
                // stray byte inside the payload.
                buffer.WriteShortLEA(anchorX);

                for (int i = 1; i < count; i++)
                {
                    buffer.WriteByte(waypoints[i].X - anchorX);
                    buffer.WriteByte(waypoints[i].Y - anchorY);
                }

                buffer.WriteShortLE(anchorY);
                buffer.WriteByteC(_world.RunEnabled ? 1 : 0);
            });

            return true;
        }

        /// <summary>Sends a public chat message.</summary>
        public void SendChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            Send(4, buffer =>
            {
                buffer.WriteByte(0);
                buffer.WriteString(text);
            });
        }

        /// <summary>Sends a console command.</summary>
        public void SendCommand(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            Send(103, buffer => buffer.WriteString(text));
        }

        /// <summary>Sends an item interaction (first option).</summary>
        public void SendItemAction(int slot, int itemId)
        {
            Send(122, buffer =>
            {
                buffer.WriteShortA(slot);
                buffer.WriteShort(itemId);
                buffer.WriteShortA(3214);
            });
        }

        /// <summary>Sends an item drop.</summary>
        public void SendDropItem(int slot, int itemId)
        {
            Send(87, buffer =>
            {
                buffer.WriteShortA(itemId);
                buffer.WriteShortA(slot);
            });
        }

        /// <summary>Sends a pickup request.</summary>
        public void SendPickup(int itemId, int x, int y)
        {
            Send(236, buffer =>
            {
                buffer.WriteShort(itemId);
                buffer.WriteShortA(y);
                buffer.WriteShortA(x);
            });
        }

        /// <summary>Sends an NPC interaction.</summary>
        /// <summary>Sends a player menu option.</summary>
        /// <param name="option">Zero-based option index.</param>
        public void SendPlayerAction(int index, int option)
        {
            int opcode = option <= 0 ? 128 : option == 1 ? 153 : option == 2 ? 14 : 39;

            Send(opcode, buffer => buffer.WriteShort(index));
        }

        /// <summary>
        /// Sends an NPC menu option.
        /// </summary>
        /// <param name="option">
        /// Zero-based option index, matching the cache's action array. -1 means "the NPC has no
        /// options", which the server reports back rather than acting on.
        /// </param>
        public void SendNpcAction(int index, int option)
        {
            // The wire has four distinct opcodes for the first four options, and they are not
            // in index order: option 0 is 155, option 1 is 17, option 2 is 21, option 3 is 18.
            // Option 4 has no opcode in this protocol, so it is clamped to the last one rather
            // than silently dropped.
            int opcode = option <= 0 ? 155 : option == 1 ? 17 : option == 2 ? 21 : 18;

            Send(opcode, buffer => buffer.WriteShort(index));
        }

        // -- receiving --------------------------------------------------------

        /// <summary>
        /// Decodes queued inbound packets on the calling (UI) thread.
        /// </summary>
        /// <returns>The number of packets decoded by this call.</returns>
        /// <remarks>
        /// <para>
        /// Bounded by <see cref="MaxPacketsPerPump"/> so a burst cannot stall a frame; the
        /// rest stays queued for the next tick. Call it before advancing or rendering, and
        /// from a test loop in place of the window timer.
        /// </para>
        /// <para>
        /// Session resets requested by connect/disconnect are applied here too, on the same
        /// thread that decodes, so <see cref="PacketDecoder.Reset"/> and
        /// <see cref="ClientWorld.Reset"/> can never run in the middle of a decode.
        /// </para>
        /// </remarks>
        public int Pump()
        {
            bool resetDecoder;
            bool resetWorld;
            bool applyWelcome = false;
            int privilege = 0;
            int flagged = 0;

            lock (_incomingLock)
            {
                resetDecoder = _decoderResetPending;
                resetWorld = _worldResetPending;
                _decoderResetPending = false;
                _worldResetPending = false;

                if (_welcomePending)
                {
                    _welcomePending = false;
                    applyWelcome = true;
                    privilege = _pendingPrivilege;
                    flagged = _pendingFlagged;
                }
            }

            if (resetDecoder) PacketDecoder.Reset();
            if (resetWorld) _world.Reset();

            if (applyWelcome)
            {
                _world.MyPrivilege = privilege;
                _world.AddChatMessage(flagged == 1
                    ? "You have unread messages in your message centre."
                    : "Welcome to DartScape.");
            }

            int processed = 0;
            while (processed < MaxPacketsPerPump)
            {
                IncomingFrame frame;
                lock (_incomingLock)
                {
                    if (_incoming.Count == 0) break;
                    frame = _incoming.Dequeue();
                }

                try
                {
                    var buffer = new PacketBuffer(frame.Payload, 0, frame.Payload.Length);
                    PacketDecoder.Handle(_world, frame.Opcode, buffer);
                }
                catch (Exception ex)
                {
                    // One malformed packet must not kill the UI thread.
                    Log.Exception("Client", ex, "Decoding packet " + frame.Opcode);
                }

                processed++;
            }

            // Outside every lock: Send takes _writeLock, and the heartbeat must keep
            // running even when there were no inbound packets to decode this frame.
            TickKeepAlive();

            return processed;
        }

        /// <summary>Closes the connection.</summary>
        public void Disconnect()
        {
            // Invalidate any in-flight worker/reader so their late exits cannot overwrite the
            // Disconnected state or close a future connection's transport.
            Interlocked.Increment(ref _generation);
            _closed = true;

            CloseCurrentTransport();
            RequestSessionReset();
            SetState(ConnectionState.Disconnected, null);
        }
    }
}
