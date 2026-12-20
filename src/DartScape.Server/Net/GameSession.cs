using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using DartScape.Core.Crypto;
using DartScape.Core.Diagnostics;
using DartScape.Core.Protocol;
using DartScape.Game.Data;
using DartScape.Game.Definitions;
using DartScape.Game;

namespace DartScape.Server.Net
{
    /// <summary>
    /// One client connection: owns the socket, runs the login, then decodes packets and
    /// hands the resulting actions to the world tick thread.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Framing is uniform and self-describing: every packet in either direction is
    /// <c>[opcode][length:2][payload]</c>, with the opcode XORed against the session's
    /// ISAAC stream. The stock 317 protocol uses a fixed size table instead; that table
    /// is exactly the kind of thing that silently desynchronises a connection when one
    /// side adds a packet, so this build uses an explicit length and documents the
    /// deviation.
    /// </para>
    /// <para>
    /// Reading is blocking on a dedicated thread. That is the simplest thing that works
    /// on .NET 4.0 and Windows XP, and at a few hundred players it is entirely adequate.
    /// </para>
    /// <para>
    /// Login and logout mutate world state only through <see cref="World.RunOnTick"/> /
    /// <see cref="World.Enqueue"/>: the session thread waits for the tick to finish adding
    /// or removing the player, and saves the detached player off the tick thread.
    /// </para>
    /// </remarks>
    public sealed class GameSession : IPlayerEndpoint
    {
        /// <summary>Hard cap on a single inbound payload.</summary>
        private const int MaxPayload = 8192;

        /// <summary>How long a session thread waits for the tick to run a login/logout step.</summary>
        private const int WorldCallTimeoutMs = 5000;

        private readonly Socket _socket;
        private readonly NetworkStream _stream;
        private readonly World _world;
        private readonly ServerConfig _config;
        private readonly LoginService _login;
        private readonly PlayerStore _store;

        private readonly object _writeLock = new object();

        private IsaacRandom _inboundIsaac;
        private IsaacRandom _outboundIsaac;
        private volatile Player _player;
        private int _closed;
        private int _cleanupStarted;
        private string _remoteAddress = "?";
        private string _remoteAddressKey = "?";

        public GameSession(Socket socket, World world, ServerConfig config, LoginService login, PlayerStore store)
        {
            _socket = socket;
            _world = world;
            _config = config;
            _login = login;
            _store = store;

            _socket.NoDelay = true;
            _stream = new NetworkStream(socket, false);

            try
            {
                EndPoint endpoint = socket.RemoteEndPoint;
                if (endpoint != null)
                {
                    _remoteAddress = endpoint.ToString();

                    var ip = endpoint as IPEndPoint;
                    _remoteAddressKey = ip != null ? ip.Address.ToString() : endpoint.ToString();
                }
            }
            catch (Exception)
            {
                _remoteAddress = "?";
                _remoteAddressKey = "?";
            }
        }

        /// <summary>The player once logged in, or <c>null</c>.</summary>
        public Player Player
        {
            get { return _player; }
        }

        public string RemoteAddress
        {
            get { return _remoteAddress; }
        }

        public bool IsClosed
        {
            get { return Interlocked.CompareExchange(ref _closed, 0, 0) != 0; }
        }

        /// <summary>Runs the connection until it closes. Intended as a thread body.</summary>
        public void Run()
        {
            try
            {
                _socket.ReceiveTimeout = _config.LoginTimeoutMs;

                LoginRequest request;
                LoginResult result = _login.Authenticate(_stream, out request, _remoteAddressKey);

                if (result != LoginResult.Success)
                {
                    LoginService.SendResult(_stream, result, 0);
                    Log.Info("Login", "Rejected {0}: {1}", _remoteAddress, result);
                    return;
                }

                LoginService.BuildIsaac(request.Seed, out _inboundIsaac, out _outboundIsaac);

                // Verify credentials (or create the account) first. A wrong password must
                // not kick an already-online session before we know the login is genuine.
                bool created;
                AccountFailure failure;
                if (!_store.VerifyOrCreateAccount(request.Name, request.Password, out created, out failure))
                {
                    LoginResult failureResult = failure == AccountFailure.BadPassword
                        ? LoginResult.BadPassword
                        : LoginResult.Rejected;
                    LoginService.SendResult(_stream, failureResult, 0);
                    Log.Info("Login", "Refused {0}: account '{1}' ({2}).", _remoteAddress, request.Name, failure);
                    return;
                }

                string key = TextEncoding.NormaliseName(request.Name);

                // A duplicate login takes over the old session. Evict it on the tick, then
                // save its state before loading the character so the old session's unsaved
                // progress is not lost to the on-disk copy. Both run on this session thread
                // (off the tick) after the tick has detached the old player.
                Player displaced = null;
                bool evicted = false;
                try
                {
                    evicted = _world.RunOnTick(() =>
                    {
                        if (IsClosed) return;

                        Player existing = _world.FindPlayer(key);
                        if (existing == null) return;

                        displaced = existing;
                        if (existing.Endpoint != null)
                        {
                            existing.Endpoint.SendMessage("You have logged in from another location.");
                        }
                        _world.RemovePlayer(existing, "replaced by a new login");
                        if (existing.Endpoint != null) existing.Endpoint.Disconnect("replaced by a new login");
                    }, WorldCallTimeoutMs);
                }
                catch (Exception ex)
                {
                    Log.Exception("Login", ex, "Evicting previous session for " + request.Name);
                }

                if (!evicted)
                {
                    LoginService.SendResult(_stream, LoginResult.Rejected, 0);
                    Log.Warning("Login", "Refused {0}: could not detach the previous session in time.", _remoteAddress);
                    return;
                }

                if (displaced != null && !_store.Save(displaced))
                {
                    LoginService.SendResult(_stream, LoginResult.Rejected, 0);
                    Log.Warning("Login", "Refused {0}: could not save the previous session for '{1}'.", _remoteAddress, request.Name);
                    return;
                }

                Player player = _store.LoadPlayer(request.Name, created, out failure);
                if (player == null)
                {
                    LoginService.SendResult(_stream, LoginResult.Rejected, 0);
                    Log.Info("Login", "Refused {0}: account '{1}' could not be loaded ({2}).", _remoteAddress, request.Name, failure);
                    return;
                }

                player.Endpoint = this;
                player.RemoteAddress = _remoteAddressKey;
                player.Privilege = _store.GetPrivilege(player.NameKey);

                string error = null;
                bool cancelled = false;
                bool added = false;
                try
                {
                    added = _world.RunOnTick(() =>
                    {
                        if (IsClosed)
                        {
                            cancelled = true;
                            return;
                        }

                        error = _world.AddPlayer(player);
                    }, WorldCallTimeoutMs);
                }
                catch (Exception ex)
                {
                    Log.Exception("Login", ex, "Adding " + player.Name + " to the world");
                }

                if (!added || cancelled)
                {
                    if (!cancelled) LoginService.SendResult(_stream, LoginResult.Rejected, 0);
                    Log.Warning("Login", "Refused {0}: the world did not accept '{1}' in time.", _remoteAddress, request.Name);
                    return;
                }

                if (error != null)
                {
                    LoginResult refusal = error == "The world is full." ? LoginResult.WorldFull : LoginResult.Rejected;
                    LoginService.SendResult(_stream, refusal, 0);
                    Log.Info("Login", "Refused {0}: {1}", _remoteAddress, error);
                    return;
                }

                _player = player;
                _socket.ReceiveTimeout = _config.IdleTimeoutMs;

                LoginService.SendResult(_stream, LoginResult.Success, player.Privilege);
                Log.Info("Login", "{0} logged in from {1}{2}.", player.Name, _remoteAddress, created ? " (new account)" : "");

                // The initial state reads and mutates player state (RegionLoaded, View), so
                // it runs on the tick as well. RunOnTick waits so the client cannot send
                // anything before its state exists.
                bool initialised = _world.RunOnTick(() =>
                {
                    if (!player.Online || IsClosed) return;
                    SendInitialState(player);
                }, WorldCallTimeoutMs);

                if (!initialised)
                {
                    Log.Warning("Login", "{0} closed before the initial state could be sent.", player.Name);
                    return;
                }

                ReadLoop();
            }
            catch (SocketException ex)
            {
                Log.Debug("Session", "{0} socket closed: {1}", _remoteAddress, ex.SocketErrorCode);
            }
            catch (IOException ex)
            {
                Log.Debug("Session", "{0} stream closed: {1}", _remoteAddress, ex.Message);
            }
            catch (Exception ex)
            {
                Log.Exception("Session", ex, "Session " + _remoteAddress + " failed");
            }
            finally
            {
                Close("connection ended");
            }
        }

        private void SendInitialState(Player player)
        {
            _world.SendSkills(player);
            _world.SendInventory(player);

            // The client must know who and where it is before it can render anything.
            // The index is part of that: without it the client cannot identify which
            // entry in the player list is itself, so `Me` stays null and every action
            // that needs a local player silently does nothing.
            Send(Protocol.OutPlayerPosition, buffer =>
            {
                buffer.WriteShort(player.Index);
                buffer.WriteByte(player.Position.Plane);
                buffer.WriteShortLE(player.Position.X);
                buffer.WriteShortLE(player.Position.Y);
                buffer.WriteString(player.Name);
                buffer.WriteByte(player.Privilege);
            });

            // Give the player something to look at: the local NPCs are picked up by the
            // normal update loop once the client reports the region as loaded.
            player.RegionLoaded = true;
            player.View.Clear();

            _world.SendMessage(player, "Welcome to " + _config.Name + ", " + player.Name + ".");
            _world.SendMessage(player, "Type ::help for a list of commands.");
        }

        // -- packet loop ------------------------------------------------------

        private void ReadLoop()
        {
            var header = new byte[3];

            while (!IsClosed)
            {
                if (!ReadExact(header, 3)) break;

                int opcode = (header[0] ^ _inboundIsaac.NextInt()) & 0xFF;
                int length = (header[1] << 8) | header[2];

                if (length < 0 || length > MaxPayload)
                {
                    Log.Warning("Session", "{0} sent an oversized packet ({1} bytes, opcode {2}).", _player.Name, length, opcode);
                    break;
                }

                // One payload array per packet. Dispatch queues the handler on the world
                // tick thread, so the bytes must outlive this read-loop iteration; a single
                // reused buffer let a later packet overwrite the payload of a queued handler
                // before it ran. Framing is unchanged.
                var payload = new byte[length];
                if (length > 0 && !ReadExact(payload, length)) break;

                var buffer = new PacketBuffer(payload, 0, length);
                Dispatch(opcode, buffer);
            }
        }

        private void Dispatch(int opcode, PacketBuffer buffer)
        {
            Player player = _player;
            if (player == null) return;

            // Handlers run on the tick thread so they can touch world state safely.
            _world.Enqueue(() => HandlePacket(player, opcode, buffer));
        }

        private void HandlePacket(Player player, int opcode, PacketBuffer buffer)
        {
            if (player == null || !player.Online) return;
            player.LastActivityUtc = DateTime.UtcNow;

            try
            {
                PacketHandlers.Handle(_world, player, opcode, buffer);
            }
            catch (ProtocolException ex)
            {
                Log.Warning("Session", "{0} sent a malformed {1} packet: {2}", player.Name, Protocol.NameOf(opcode), ex.Message);
                Disconnect("Malformed packet.");
            }
            catch (Exception ex)
            {
                Log.Exception("Session", ex, "Handler for " + Protocol.NameOf(opcode) + " failed for " + player.Name);
            }
        }

        private bool ReadExact(byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = _stream.Read(buffer, offset, count - offset);
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        // -- sending ----------------------------------------------------------

        /// <summary>Queues one packet. Safe to call from any thread.</summary>
        public void Send(int opcode, Action<PacketBuffer> writer)
        {
            if (IsClosed) return;

            var payload = new PacketBuffer(256);
            if (writer != null) writer(payload);

            byte[] body = payload.ToArray();
            if (body.Length > MaxPayload)
            {
                Log.Warning("Session", "Dropping oversized outbound packet {0} ({1} bytes).", opcode, body.Length);
                return;
            }

            var frame = new byte[3 + body.Length];
            frame[1] = (byte)(body.Length >> 8);
            frame[2] = (byte)body.Length;
            Buffer.BlockCopy(body, 0, frame, 3, body.Length);

            bool failed = false;

            lock (_writeLock)
            {
                if (IsClosed) return;

                // The ISAAC word and the bytes it encodes must be produced under the same
                // lock. Calling NextInt outside it let two threads consume the keystream in
                // the opposite order to their writes, scrambling every opcode after that.
                frame[0] = (byte)(opcode ^ _outboundIsaac.NextInt());

                try
                {
                    _stream.Write(frame, 0, frame.Length);
                }
                catch (IOException)
                {
                    failed = true;
                }
                catch (ObjectDisposedException)
                {
                    failed = true;
                }
            }

            if (failed) Close("connection lost");
        }

        /// <summary>Sends a chat-box message.</summary>
        public void SendMessage(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            Send(Protocol.OutMessage, buffer =>
            {
                buffer.WriteString(text);
                buffer.WriteByte(0);       // message type: game message
            });
        }

        /// <summary>Closes the connection and removes the player from the world.</summary>
        public void Disconnect(string reason)
        {
            Close(reason);
        }

        /// <summary>
        /// Closes the session exactly once, then removes the player on the tick and saves
        /// the detached state off the tick.
        /// </summary>
        /// <remarks>
        /// The old check-then-set on a volatile bool let a tick-thread close (kick,
        /// duplicate login, malformed packet) and a session-thread close (socket EOF)
        /// both run, double-saving and double-removing. <see cref="Interlocked.CompareExchange"/>
        /// makes the gate atomic, and the cleanup gate is separate so the second caller can
        /// still close the socket without repeating world work. Disk I/O never runs on the
        /// tick thread: when Close is called from inside the tick, removal happens inline
        /// and the save is handed to the thread pool.
        /// </remarks>
        private void Close(string reason)
        {
            if (Interlocked.CompareExchange(ref _closed, 1, 0) != 0) return;

            // Unblock a reader/writer first; this is cheap even on the tick thread.
            try { _stream.Dispose(); } catch (Exception) { }
            try { _socket.Close(); } catch (Exception) { }

            Player player = _player;
            if (player == null) return;
            if (Interlocked.CompareExchange(ref _cleanupStarted, 1, 0) != 0) return;

            // Shutdown has already joined the tick and saved everyone; touching the world
            // now would only enqueue work that never runs.
            if (_world.IsStopped) return;

            bool ownedOnline = false;
            bool completed = false;

            try
            {
                completed = _world.RunOnTick(() =>
                {
                    ownedOnline = player.Online;
                    _world.RemovePlayer(player, reason);
                }, WorldCallTimeoutMs);
            }
            catch (Exception ex)
            {
                Log.Exception("Session", ex, "Removing " + player.Name + " on close");
                return;
            }

            if (!completed || !ownedOnline) return;

            if (_world.IsTickThread)
            {
                // Never block the tick on disk I/O; save the detached player elsewhere.
                ThreadPool.QueueUserWorkItem(delegate { SaveDetached(player); });
            }
            else
            {
                SaveDetached(player);
            }
        }

        private void SaveDetached(Player player)
        {
            try
            {
                _store.Save(player);
            }
            catch (Exception ex)
            {
                Log.Exception("Session", ex, "Saving " + player.Name + " on disconnect");
            }
        }
    }
}
