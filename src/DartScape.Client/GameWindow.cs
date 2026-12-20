using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DartScape.Client.Controls;
using DartScape.Client.Net;
using DartScape.Client.Rendering;
using DartScape.Core.Diagnostics;
using DartScape.Game;

namespace DartScape.Client
{
    /// <summary>
    /// The game window: owns the framebuffer, the render loop and the input plumbing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Rendering runs on a timer at a fixed rate and always draws a complete frame into
    /// the framebuffer before blitting. There is no partial invalidation and no
    /// double-buffering subtlety: the window is repainted from scratch, which at 765x503
    /// is a couple of milliseconds and removes an entire category of flicker bugs.
    /// </para>
    /// <para>
    /// The client is fixed-layout: the interface is always drawn at 765x503 and scaled to
    /// whatever the window is. That keeps every hit test in one coordinate space and means
    /// resizing can never break the interface.
    /// </para>
    /// <para>
    /// The behaviour itself lives in the controllers under <c>Controls/</c>:
    /// <see cref="CameraController"/> owns rotation, zoom, follow and look-ahead;
    /// <see cref="MovementController"/> turns keys and the held mouse button into walk
    /// requests; <see cref="InteractionController"/> owns hover, cursor, menu and markers.
    /// This class only routes WinForms events to them and draws the frame they describe, so
    /// every piece of behaviour is testable without creating a window.
    /// </para>
    /// </remarks>
    public sealed class GameWindow : Form
    {
        /// <summary>The design resolution every coordinate is expressed in.</summary>
        public const int CanvasWidth = 765;
        public const int CanvasHeight = 503;

        private const int TabStripHeight = 22;

        private readonly ClientConfig _config;
        private readonly ClientWorld _world = new ClientWorld();
        private readonly GameClient _client;

        private Framebuffer _framebuffer;
        private FontRenderer _text;
        private WorldRenderer _worldRenderer;
        private Hud _hud;

        private readonly CameraController _camera = new CameraController();
        private readonly MovementController _movement;
        private readonly InteractionController _interaction;
        private bool _cameraAttached;

        private readonly Timer _timer;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private double _lastFrameSeconds;

        // -- login state ------------------------------------------------------
        private bool _loginMode = true;
        private string _nameText = "";
        private string _passwordText = "";
        private bool _passwordFocused;
        private string _loginStatus = "";
        private ConnectionState _lastConnectionState = ConnectionState.Disconnected;

        // -- chat input -------------------------------------------------------
        private bool _chatMode;
        private string _chatText = "";

        // -- pointer & held keys ---------------------------------------------
        private readonly HashSet<Keys> _heldKeys = new HashSet<Keys>();
        private Point _mouseCanvas;
        private bool _mouseInside;
        private bool _middleDragging;
        private bool _middleDragged;
        private int _lastMiddleX;
        private bool _cameraKeysTurning;

        // -- camera velocity sampling -----------------------------------------
        private double _prevSmoothX;
        private double _prevSmoothY;

        // -- pause ------------------------------------------------------------
        private bool _pauseOpen;

        /// <summary>Latest frames-per-second measurement.</summary>
        public double Fps { get; private set; }

        public GameWindow(ClientConfig config)
        {
            _config = config;

            Text = "DartScape";
            ClientSize = new Size(config.Width, config.Height);
            MinimumSize = new Size(640, 480);
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;
            KeyPreview = true;
            BackColor = Color.Black;

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch (Exception)
            {
                // No icon resource; not worth failing over.
            }

            _framebuffer = new Framebuffer(CanvasWidth, CanvasHeight);
            _text = new FontRenderer();
            _worldRenderer = new WorldRenderer(_text);
            _hud = new Hud(_text);

            _client = new GameClient(config, _world);

            _movement = new MovementController(_world, WalkTo);
            _interaction = new InteractionController(_world, CanReach);

            // Decoding now happens on the UI thread (see GameClient.Pump), so this sink is
            // only invoked from the UI thread too.
            PacketDecoder.SetChatSink((name, message, rights) =>
            {
                string prefix = rights >= 2 ? "[Admin] " : rights == 1 ? "[Mod] " : "";
                _world.AddChatMessage(prefix + name + ": " + message, 1);
            });

            _nameText = config.Name ?? string.Empty;
            _passwordText = config.Password ?? string.Empty;

            _timer = new Timer { Interval = 15 };
            _timer.Tick += OnTick;
            _timer.Start();

            KeyDown += OnKeyDown;
            KeyUp += OnKeyUp;
            KeyPress += OnKeyPress;
            MouseDown += OnMouseDown;
            MouseMove += OnMouseMove;
            MouseUp += OnMouseUp;
            MouseWheel += OnMouseWheel;
            MouseLeave += OnMouseLeave;
            MouseEnter += (s, e) => _mouseInside = true;
            Resize += (s, e) => Invalidate();
        }

        private bool WalkTo(int worldX, int worldY)
        {
            return _client.WalkTo(worldX, worldY);
        }

        private bool CanReach(int worldX, int worldY)
        {
            return _client.CanReach(worldX, worldY);
        }

        /// <summary>
        /// Applies a connection-state transition on the UI thread.
        /// </summary>
        /// <remarks>
        /// This used to be an event handler that marshalled through <c>BeginInvoke</c> from the
        /// login/reader thread. That let the reset race the reader's decode, and a queued
        /// callback could still fire after the window was disposed. Polling the volatile
        /// <see cref="GameClient.State"/> in the tick keeps every world mutation, including
        /// <see cref="PacketDecoder.Reset"/> via Pump, on the UI thread and in frame order.
        /// </remarks>
        private void ApplyConnectionState(ConnectionState state)
        {
            switch (state)
            {
                case ConnectionState.Connected:
                    _loginMode = false;
                    _pauseOpen = false;
                    _loginStatus = "";
                    _interaction.CloseMenu();
                    _interaction.ClearMarker();
                    _interaction.ClearHover();
                    _cameraAttached = false;
                    _world.AddChatMessage("Connected to " + _config.Host + ":" + _config.Port + ".", 2);
                    _world.AddChatMessage("WASD/arrows or click to walk. Q/E turn, R run, right-click menu, Esc options.", 2);
                    break;

                case ConnectionState.Failed:
                    _loginStatus = _client.LastError ?? "Connection failed.";
                    _loginMode = true;
                    _cameraAttached = false;
                    break;

                case ConnectionState.Disconnected:
                    if (!_loginMode)
                    {
                        _world.AddChatMessage("Connection closed.", 3);
                        _loginMode = true;
                        _loginStatus = "Disconnected from the server.";
                    }

                    _pauseOpen = false;
                    _interaction.CloseMenu();
                    _interaction.ClearHover();
                    _interaction.ClearMarker();
                    ClearHeldControls();
                    _cameraAttached = false;
                    break;
            }
        }

        // -- frame ------------------------------------------------------------

        private void OnTick(object sender, EventArgs e)
        {
            double now = _clock.Elapsed.TotalSeconds;
            double delta = now - _lastFrameSeconds;
            _lastFrameSeconds = now;

            if (delta > 0.0001) Fps = Fps * 0.9 + (1.0 / delta) * 0.1;

            ConnectionState state = _client.State;
            if (state != _lastConnectionState)
            {
                _lastConnectionState = state;
                ApplyConnectionState(state);
            }

            // Drain and decode inbound packets here, before advancing and rendering, so the
            // world is only ever mutated on this thread. Bounded per call.
            _client.Pump();

            long nowMs = DartScape.Core.TimeUtil.MonotonicMs();

            // The local player is stepped by its own tick clock, and the same clock supplies the
            // interpolation fraction, so the two are always in phase.
            double interpolation = _world.AdvanceLocal(nowMs);

            UpdateHeldControls(delta, nowMs);
            UpdateCamera(delta);

            Render(interpolation);

            // The held cursor tile is read from the projection that was just drawn, so drag
            // steering follows exactly what is on screen after any rotation or zoom.
            UpdateHoldTarget();

            // Hover and the context menu use the projection and hit rectangles the frame that
            // was just drawn produced, so what is highlighted is exactly what the pixels show.
            UpdateHover();
            UpdateCursor();

            // Present on this tick rather than leaving it to the message loop. Invalidate alone
            // only queues a paint, and WM_PAINT is dispatched when the queue goes idle, so under
            // load a frame can be presented late and the animation visibly hitches.
            Invalidate();
            Update();
        }

        private void Render(double interpolation)
        {
            if (_loginMode)
            {
                _hud.DrawLogin(_framebuffer, CanvasWidth, CanvasHeight, _nameText, _passwordText,
                    _loginStatus, _client.State == ConnectionState.Connecting || _client.State == ConnectionState.LoggingIn);
                return;
            }

            int viewWidth = CanvasWidth - Hud.SidebarWidth;
            int viewHeight = CanvasHeight - Hud.ChatHeight;

            _framebuffer.FillRect(0, 0, CanvasWidth, CanvasHeight, Framebuffer.Rgb(20, 26, 20));

            WorldOverlay overlay = _interaction.BuildOverlay(DartScape.Core.TimeUtil.MonotonicMs());
            _worldRenderer.Draw(_framebuffer, _world, 0, 0, viewWidth, viewHeight, interpolation, overlay);

            // Minimap tucked into the top-right corner of the world view, below the status bar.
            LoginRect minimap = Hud.MinimapBounds(viewWidth);
            _worldRenderer.DrawMinimap(_framebuffer, _world, minimap.X, minimap.Y, minimap.Width);

            string status = _chatMode ? "Chat: " + _chatText + "_" : null;
            string action = _chatMode || _pauseOpen ? null : _interaction.HoverAction;

            _hud.Draw(_framebuffer, _world, CanvasWidth, CanvasHeight, status, action);

            // FPS readout, small and out of the way.
            if (_world.ShowFps)
            {
                _text.Draw(_framebuffer, ((int)Fps) + " fps", 6, CanvasHeight - Hud.ChatHeight - 14,
                    Framebuffer.Argb(150, 255, 255, 255), FontRenderer.Size.Small);
            }

            if (_pauseOpen)
            {
                _hud.DrawPause(_framebuffer, CanvasWidth, CanvasHeight);
            }
            else if (_interaction.MenuOpen)
            {
                _hud.DrawContextMenu(_framebuffer, _interaction.Menu, _interaction.MenuGeometry,
                    _mouseCanvas.X, _mouseCanvas.Y);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // The framebuffer is presented here rather than in the timer so that a
            // repaint caused by the OS (move, uncover) never shows a blank window.
            base.OnPaint(e);

            if (_framebuffer == null || e.Graphics == null) return;

            _framebuffer.Present(e.Graphics, ClientSize.Width, ClientSize.Height);
        }

        // -- coordinate mapping ----------------------------------------------

        /// <summary>Converts a window point to canvas coordinates.</summary>
        private Point ToCanvas(Point client)
        {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return Point.Empty;

            int x = (int)((double)client.X * CanvasWidth / ClientSize.Width);
            int y = (int)((double)client.Y * CanvasHeight / ClientSize.Height);
            return new Point(x, y);
        }

        // -- held controls (camera, keyboard walk) ----------------------------

        /// <summary>
        /// True for the keys that walk or turn while held, so they survive chat, pause, menu
        /// and focus-loss without ever getting stuck in the held set.
        /// </summary>
        private static bool IsMovementOrCameraKey(Keys key)
        {
            switch (key)
            {
                case Keys.W:
                case Keys.A:
                case Keys.S:
                case Keys.D:
                case Keys.Up:
                case Keys.Down:
                case Keys.Left:
                case Keys.Right:
                case Keys.Q:
                case Keys.E:
                    return true;

                default:
                    return false;
            }
        }

        private void ClearHeldControls()
        {
            _heldKeys.Clear();
            _middleDragging = false;
            _middleDragged = false;

            if (_cameraKeysTurning)
            {
                _cameraKeysTurning = false;
                _camera.EndTurn();
            }

            if (_movement != null) _movement.Cancel();
            if (_movement != null) _movement.SetShift(false);
        }

        private void ToggleRun()
        {
            _movement.ToggleRun();
            _world.AddChatMessage("Run mode " + (_movement.RunToggle ? "on" : "off") + ".", 2);
        }

        /// <summary>
        /// Applies held-key state: Q/E turn the camera, WASD/arrows walk relative to what is
        /// on screen, Shift runs while held.
        /// </summary>
        private void UpdateHeldControls(double deltaSeconds, long nowMs)
        {
            if (_loginMode || _pauseOpen || _chatMode || _interaction.MenuOpen) return;

            double dt = deltaSeconds;
            if (dt < 0) dt = 0;
            if (dt > 0.1) dt = 0.1;

            double turn = 0;
            if (_heldKeys.Contains(Keys.Q)) turn -= 1;
            if (_heldKeys.Contains(Keys.E)) turn += 1;

            if (turn != 0)
            {
                _cameraKeysTurning = true;
                _camera.Turn(turn * CameraController.TurnSpeed * dt);
            }
            else if (_cameraKeysTurning)
            {
                // Letting go of Q/E is what picks the nearest 45 degree detent.
                _cameraKeysTurning = false;
                _camera.EndTurn();
            }

            bool up = _heldKeys.Contains(Keys.W) || _heldKeys.Contains(Keys.Up);
            bool down = _heldKeys.Contains(Keys.S) || _heldKeys.Contains(Keys.Down);
            bool left = _heldKeys.Contains(Keys.A) || _heldKeys.Contains(Keys.Left);
            bool right = _heldKeys.Contains(Keys.D) || _heldKeys.Contains(Keys.Right);

            _movement.SetKeys(up, down, left, right, nowMs);
            _movement.Update(nowMs);
        }

        /// <summary>
        /// Advances the camera controller, computes the player's velocity for look-ahead and
        /// mirrors the smoothed camera values into the world the renderer reads.
        /// </summary>
        private void UpdateCamera(double deltaSeconds)
        {
            double px = _world.MySmoothX;
            double py = _world.MySmoothY;

            if (!_cameraAttached)
            {
                if (_world.Me == null) return;

                _camera.Reset(_world.CameraAngle, _world.CameraZoom, px, py);
                _cameraAttached = true;
                _prevSmoothX = px;
                _prevSmoothY = py;
            }

            double dt = deltaSeconds;
            if (dt < 0) dt = 0;
            if (dt > 0.1) dt = 0.1;

            double velX = 0;
            double velY = 0;

            if (dt > 0.00001)
            {
                velX = (px - _prevSmoothX) / dt;
                velY = (py - _prevSmoothY) / dt;
            }

            _prevSmoothX = px;
            _prevSmoothY = py;

            bool moving = _world.IsLocalWalking || Math.Abs(velX) + Math.Abs(velY) > 0.5;
            _camera.Update(dt, px, py, velX, velY, moving);

            _world.CameraFollow = true;
            _world.CameraAngle = _camera.Angle;
            _world.CameraZoom = _camera.Zoom;
            _world.CameraX = _camera.FocusX;
            _world.CameraY = _camera.FocusY;
        }

        /// <summary>While the left button steers, the target is the tile under the cursor.</summary>
        private void UpdateHoldTarget()
        {
            if (!_movement.IsHolding) return;
            if (_loginMode || _pauseOpen || _chatMode || _interaction.MenuOpen) return;
            if (!IsInWorldView(_mouseCanvas)) return;

            int tileX, tileY;
            _worldRenderer.LastProjection.ScreenToTile(_mouseCanvas.X, _mouseCanvas.Y, out tileX, out tileY);
            _movement.MoveHoldTarget(tileX, tileY);
        }

        // -- hover & cursor ----------------------------------------------------

        private bool IsInWorldView(Point canvas)
        {
            int viewWidth = CanvasWidth - Hud.SidebarWidth;
            int viewHeight = CanvasHeight - Hud.ChatHeight;

            if (canvas.X < 0 || canvas.Y < 0 || canvas.X >= viewWidth || canvas.Y >= viewHeight) return false;
            if (canvas.Y < Hud.TopBarHeight) return false;
            if (Hud.MinimapBounds(viewWidth).Contains(canvas.X, canvas.Y)) return false;
            if (Hud.RunOrbBounds(viewWidth).Contains(canvas.X, canvas.Y)) return false;

            return true;
        }

        private List<MenuEntry> BuildWorldMenuAt(Point canvas)
        {
            object entity = _world.EntityAt(canvas.X, canvas.Y);
            return WorldInteraction.BuildWorldMenu(_world, entity, canvas.X, canvas.Y,
                _worldRenderer.LastProjection);
        }

        private void UpdateHover()
        {
            if (_loginMode || _pauseOpen || _chatMode || _interaction.MenuOpen)
            {
                _interaction.ClearHover();
                return;
            }

            if (!_mouseInside || !IsInWorldView(_mouseCanvas))
            {
                _interaction.ClearHover();
                return;
            }

            _interaction.Update(0, _mouseCanvas, _worldRenderer.LastProjection, true);
        }

        private void UpdateCursor()
        {
            if (_loginMode)
            {
                Cursor = IsOverLoginControl(_mouseCanvas) ? Cursors.Hand : Cursors.Default;
                return;
            }

            if (_pauseOpen)
            {
                PauseLayout pause = PauseLayout.For(CanvasWidth, CanvasHeight);
                Cursor = pause.Hit(_mouseCanvas.X, _mouseCanvas.Y) != PauseAction.None ? Cursors.Hand : Cursors.Default;
                return;
            }

            if (_interaction.MenuOpen)
            {
                Cursor = _interaction.MenuGeometry.RowAt(_mouseCanvas.X, _mouseCanvas.Y) >= 0
                    ? Cursors.Hand : Cursors.Default;
                return;
            }

            if (_chatMode)
            {
                Cursor = Cursors.Default;
                return;
            }

            int viewWidth = CanvasWidth - Hud.SidebarWidth;

            if (_mouseCanvas.X >= viewWidth)
            {
                if (_mouseCanvas.Y < 26)
                {
                    Cursor = Cursors.Hand;
                    return;
                }

                if (_world.Tab == 1)
                {
                    int slot = InventorySlotAt(_mouseCanvas, viewWidth);
                    Cursor = slot >= 0 && !_world.Inventory[slot].IsEmpty ? Cursors.Hand : Cursors.Default;
                    return;
                }

                if (_world.Tab == 5)
                {
                    Cursor = IsOverOptionsControl(_mouseCanvas) ? Cursors.Hand : Cursors.Default;
                    return;
                }

                Cursor = Cursors.Default;
                return;
            }

            if (Hud.MinimapBounds(viewWidth).Contains(_mouseCanvas.X, _mouseCanvas.Y)
                || Hud.RunOrbBounds(viewWidth).Contains(_mouseCanvas.X, _mouseCanvas.Y))
            {
                Cursor = Cursors.Hand;
                return;
            }

            // World view: the interaction controller already resolved what a click would do
            // there, so the cursor shape is simply mirrored from it.
            switch (_interaction.Cursor)
            {
                case CursorKind.Hand:
                    Cursor = Cursors.Hand;
                    break;

                case CursorKind.Attack:
                    Cursor = Cursors.Cross;
                    break;

                default:
                    Cursor = Cursors.Default;
                    break;
            }
        }

        // -- keyboard ----------------------------------------------------------

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (_loginMode)
            {
                if (e.KeyCode == Keys.Enter) { AttemptLogin(); e.Handled = true; e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.Tab)
                {
                    _passwordFocused = !_passwordFocused;
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (e.KeyCode == Keys.Back)
                {
                    if (_passwordFocused)
                    {
                        if (_passwordText.Length > 0) _passwordText = _passwordText.Substring(0, _passwordText.Length - 1);
                    }
                    else if (_nameText.Length > 0)
                    {
                        _nameText = _nameText.Substring(0, _nameText.Length - 1);
                    }
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                return;
            }

            if (_pauseOpen)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    _pauseOpen = false;
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                return;
            }

            if (_interaction.MenuOpen)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    _interaction.CloseMenu();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }

                // Any other key dismisses the open menu and is then handled normally.
                _interaction.CloseMenu();
            }

            if (_chatMode)
            {
                if (e.KeyCode == Keys.Enter)
                {
                    SubmitChat();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                else if (e.KeyCode == Keys.Escape)
                {
                    _chatMode = false;
                    _chatText = "";
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                else if (e.KeyCode == Keys.Back)
                {
                    if (_chatText.Length > 0) _chatText = _chatText.Substring(0, _chatText.Length - 1);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                return;
            }

            switch (e.KeyCode)
            {
                case Keys.Enter:
                    _chatMode = true;
                    _chatText = "";
                    ClearHeldControls();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    break;

                case Keys.W:
                case Keys.A:
                case Keys.S:
                case Keys.D:
                case Keys.Up:
                case Keys.Down:
                case Keys.Left:
                case Keys.Right:
                case Keys.Q:
                case Keys.E:
                    if (IsMovementOrCameraKey(e.KeyCode))
                    {
                        _heldKeys.Add(e.KeyCode);

                        // Take the first step on the key press itself, not on the next tick.
                        UpdateHeldControls(0, DartScape.Core.TimeUtil.MonotonicMs());

                        e.Handled = true;
                    }
                    break;

                case Keys.ShiftKey:
                case Keys.LShiftKey:
                case Keys.RShiftKey:
                    _movement.SetShift(true);
                    e.Handled = true;
                    break;

                case Keys.R:
                    ToggleRun();
                    e.Handled = true;
                    break;

                case Keys.F1: _world.Tab = 0; e.Handled = true; break;
                case Keys.F2: _world.Tab = 1; e.Handled = true; break;
                case Keys.F3: _world.Tab = 2; e.Handled = true; break;
                case Keys.F4: _world.Tab = 3; e.Handled = true; break;
                case Keys.F5: _world.Tab = 4; e.Handled = true; break;
                case Keys.F6: _world.Tab = 5; e.Handled = true; break;

                case Keys.Escape:
                    if (_world.SelectedSlot >= 0)
                    {
                        _world.SelectedSlot = -1;
                        e.Handled = true;
                    }
                    else
                    {
                        _pauseOpen = true;
                        ClearHeldControls();
                        _interaction.ClearHover();
                        e.Handled = true;
                    }
                    break;
            }
        }

        private void OnKeyUp(object sender, KeyEventArgs e)
        {
            // Always release, whatever mode the key was pressed in: a key held when chat or
            // the pause menu opened must not stay stuck as "held" after it closes.
            _heldKeys.Remove(e.KeyCode);

            if (e.KeyCode == Keys.ShiftKey || e.KeyCode == Keys.LShiftKey || e.KeyCode == Keys.RShiftKey)
            {
                _movement.SetShift(false);
            }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            // Alt-tabbing away while holding a direction key would otherwise leave the
            // player walking into a wall forever, because the key-up goes to another window.
            ClearHeldControls();
            _mouseInside = false;
            _interaction.ClearHover();
            base.OnDeactivate(e);
        }

        private void OnKeyPress(object sender, KeyPressEventArgs e)
        {
            if (_loginMode)
            {
                if (char.IsControl(e.KeyChar)) return;

                if (_passwordFocused)
                {
                    if (_passwordText.Length < 32) _passwordText += e.KeyChar;
                }
                else
                {
                    if (_nameText.Length < 12 && (char.IsLetterOrDigit(e.KeyChar) || e.KeyChar == ' ' ||
                                                  e.KeyChar == '-' || e.KeyChar == '_'))
                    {
                        _nameText += e.KeyChar;
                    }
                }
                e.Handled = true;
                return;
            }

            if (!_chatMode) return;
            if (char.IsControl(e.KeyChar)) return;

            if (_chatText.Length < 80) _chatText += e.KeyChar;
            e.Handled = true;
        }

        /// <summary>
        /// Routes a click on the login screen: focus a field, or press the button.
        /// </summary>
        /// <remarks>
        /// Without this the login screen was keyboard-only, which reads as "the mouse is
        /// broken" to anyone who does not already know the Tab trick.
        /// </remarks>
        private void HandleLoginClick(Point canvas)
        {
            LoginLayout layout = LoginLayout.For(CanvasWidth, CanvasHeight);

            if (layout.NameField.Contains(canvas.X, canvas.Y))
            {
                _passwordFocused = false;
                return;
            }

            if (layout.PasswordField.Contains(canvas.X, canvas.Y))
            {
                _passwordFocused = true;
                return;
            }

            if (layout.Button.Contains(canvas.X, canvas.Y))
            {
                AttemptLogin();
            }
        }

        /// <summary>True when the pointer is over something clickable on the login screen.</summary>
        private bool IsOverLoginControl(Point canvas)
        {
            LoginLayout layout = LoginLayout.For(CanvasWidth, CanvasHeight);

            return layout.NameField.Contains(canvas.X, canvas.Y)
                || layout.PasswordField.Contains(canvas.X, canvas.Y)
                || layout.Button.Contains(canvas.X, canvas.Y);
        }

        private void AttemptLogin()
        {
            if (string.IsNullOrEmpty(_nameText))
            {
                _loginStatus = "Enter a username.";
                return;
            }

            if (string.IsNullOrEmpty(_passwordText))
            {
                _loginStatus = "Enter a password.";
                return;
            }

            _loginStatus = "";
            _client.Connect(_config.Host, _config.Port, _nameText, _passwordText);
        }

        private void SubmitChat()
        {
            string text = _chatText.Trim();
            _chatMode = false;
            _chatText = "";

            if (text.Length == 0) return;

            if (text.StartsWith("::", StringComparison.Ordinal))
            {
                _client.SendCommand(text);
                return;
            }

            _client.SendChat(text);
        }

        // -- mouse ------------------------------------------------------------

        private void OnMouseDown(object sender, MouseEventArgs e)
        {
            Point canvas = ToCanvas(e.Location);
            _mouseCanvas = canvas;
            _mouseInside = true;

            if (_loginMode)
            {
                if (e.Button == MouseButtons.Left) HandleLoginClick(canvas);
                return;
            }

            if (_pauseOpen)
            {
                if (e.Button == MouseButtons.Left)
                {
                    PauseAction action = PauseLayout.For(CanvasWidth, CanvasHeight).Hit(canvas.X, canvas.Y);
                    switch (action)
                    {
                        case PauseAction.Resume:
                            _pauseOpen = false;
                            break;

                        case PauseAction.Options:
                            _pauseOpen = false;
                            _world.Tab = 5;
                            break;

                        case PauseAction.Logout:
                            Logout();
                            break;

                        case PauseAction.Quit:
                            Close();
                            break;
                    }
                }
                else if (e.Button == MouseButtons.Right)
                {
                    _pauseOpen = false;
                }

                UpdateCursor();
                return;
            }

            if (_interaction.MenuOpen)
            {
                if (e.Button == MouseButtons.Left)
                {
                    int row = _interaction.MenuRowAt(canvas.X, canvas.Y);
                    List<MenuEntry> entries = _interaction.Menu;
                    _interaction.CloseMenu();
                    if (row >= 0 && row < entries.Count) ExecuteMenuEntry(entries[row]);
                }
                else
                {
                    // Right click on an open menu closes it, the same as clicking away.
                    _interaction.CloseMenu();
                }

                UpdateHover();
                UpdateCursor();
                return;
            }

            if (e.Button == MouseButtons.Middle)
            {
                _middleDragging = true;
                _middleDragged = false;
                _lastMiddleX = canvas.X;
                return;
            }

            if (e.Button == MouseButtons.Right)
            {
                HandleWorldRightClick(canvas);
                UpdateCursor();
                return;
            }

            if (e.Button != MouseButtons.Left) return;

            HandleWorldLeftClick(canvas);
            UpdateHover();
            UpdateCursor();
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            Point canvas = ToCanvas(e.Location);
            _mouseCanvas = canvas;
            _mouseInside = true;

            if (_loginMode)
            {
                UpdateCursor();
                return;
            }

            if (_middleDragging)
            {
                int dx = canvas.X - _lastMiddleX;
                _lastMiddleX = canvas.X;

                if (dx != 0)
                {
                    _camera.DragTurn(dx);
                    _middleDragged = true;
                }
            }

            UpdateCursor();
        }

        private void OnMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Middle)
            {
                if (_middleDragging)
                {
                    _middleDragging = false;
                    if (_middleDragged)
                    {
                        _middleDragged = false;
                        _camera.EndTurn();
                    }
                }
                return;
            }

            if (e.Button == MouseButtons.Left && _movement.IsHolding)
            {
                _movement.EndHoldToWalk(DartScape.Core.TimeUtil.MonotonicMs());
            }
        }

        private void OnMouseLeave(object sender, EventArgs e)
        {
            // Without clearing the hover action the top bar keeps advertising an action for
            // a tile the cursor is no longer over.
            _mouseInside = false;
            _interaction.ClearHover();
            if (!_middleDragging && !_loginMode) UpdateCursor();
        }

        private void OnMouseWheel(object sender, MouseEventArgs e)
        {
            if (_loginMode || _pauseOpen || _interaction.MenuOpen) return;

            // A wheel notch sets the target; the rendered zoom chases it smoothly instead of
            // snapping every projected coordinate in a single frame.
            _camera.NudgeZoom(e.Delta > 0 ? 0.1 : -0.1);
        }

        // -- world interaction -------------------------------------------------

        private void OpenMenu(List<MenuEntry> entries, Point anchor)
        {
            ContextMenuGeometry geometry = _hud.MeasureContextMenu(entries, anchor.X, anchor.Y,
                CanvasWidth, CanvasHeight);
            _interaction.OpenMenu(entries, geometry);
        }

        private void StopAndFace(int tileX, int tileY)
        {
            _movement.Cancel();
            _world.FaceTowards(tileX, tileY);
        }

        private void ExecuteMenuEntry(MenuEntry entry)
        {
            if (entry == null) return;

            switch (entry.Kind)
            {
                case MenuKind.Cancel:
                    return;

                case MenuKind.Walk:
                {
                    bool ok = _client.WalkTo(entry.X, entry.Y);
                    _interaction.MarkDestination(entry.X, entry.Y, !ok, DartScape.Core.TimeUtil.MonotonicMs());
                    return;
                }

                case MenuKind.Examine:
                    _world.AddChatMessage(entry.ExamineText, 2);
                    if (entry.X != 0 || entry.Y != 0) StopAndFace(entry.X, entry.Y);
                    return;

                case MenuKind.NpcAction:
                    StopAndFace(entry.X, entry.Y);
                    _client.SendNpcAction(entry.TargetIndex, entry.Option);
                    return;

                case MenuKind.PlayerAction:
                    StopAndFace(entry.X, entry.Y);
                    _client.SendPlayerAction(entry.TargetIndex, entry.Option);
                    return;

                case MenuKind.Pickup:
                    StopAndFace(entry.X, entry.Y);
                    _client.SendPickup(entry.ItemId, entry.X, entry.Y);
                    return;

                case MenuKind.InventoryAction:
                    _world.SelectedSlot = entry.Slot;
                    _client.SendItemAction(entry.Slot, entry.ItemId);
                    return;

                case MenuKind.DropInventory:
                    _client.SendDropItem(entry.Slot, entry.ItemId);
                    return;
            }
        }

        private void HandleWorldRightClick(Point canvas)
        {
            int viewWidth = CanvasWidth - Hud.SidebarWidth;
            int viewHeight = CanvasHeight - Hud.ChatHeight;

            if (canvas.X >= viewWidth)
            {
                if (_world.Tab == 1)
                {
                    int slot = InventorySlotAt(canvas, viewWidth);
                    if (slot >= 0)
                    {
                        List<MenuEntry> menu = WorldInteraction.BuildInventoryMenu(_world, slot);
                        if (menu.Count > 1) OpenMenu(menu, canvas);
                    }
                }
                return;
            }

            if (canvas.Y >= viewHeight) return;                                       // chat box
            if (canvas.Y < Hud.TopBarHeight) return;                                  // status bar
            if (Hud.MinimapBounds(viewWidth).Contains(canvas.X, canvas.Y)) return;    // minimap
            if (Hud.RunOrbBounds(viewWidth).Contains(canvas.X, canvas.Y)) return;     // run orb

            List<MenuEntry> menu2 = BuildWorldMenuAt(canvas);
            if (menu2.Count > 0) OpenMenu(menu2, canvas);
        }

        private void HandleWorldLeftClick(Point canvas)
        {
            int viewWidth = CanvasWidth - Hud.SidebarWidth;
            int viewHeight = CanvasHeight - Hud.ChatHeight;
            long nowMs = DartScape.Core.TimeUtil.MonotonicMs();

            if (canvas.X >= viewWidth)
            {
                if (canvas.Y < TabStripHeight)
                {
                    int tab = (canvas.X - viewWidth) * Hud.Tabs.Length / Hud.SidebarWidth;
                    if (tab < 0) tab = 0;
                    if (tab >= Hud.Tabs.Length) tab = Hud.Tabs.Length - 1;
                    _world.Tab = tab;
                    return;
                }

                if (_world.Tab == 1)
                {
                    int slot = InventorySlotAt(canvas, viewWidth);
                    if (slot >= 0) ClickInventorySlot(slot);
                    return;
                }

                if (_world.Tab == 5)
                {
                    HandleOptionsClick(canvas);
                    return;
                }

                return;
            }

            if (canvas.Y >= viewHeight) return;      // chat box

            LoginRect minimap = Hud.MinimapBounds(viewWidth);
            if (minimap.Contains(canvas.X, canvas.Y))
            {
                if (WorldRenderer.MinimapCompassHit(_world, minimap.X, minimap.Y, minimap.Width,
                    canvas.X, canvas.Y))
                {
                    // Smooth shortest-arc turn back to the default north view.
                    _camera.FaceNorth();
                    return;
                }

                _movement.EndHoldToWalk(nowMs);

                int tileX, tileY;
                if (WorldRenderer.MinimapToTile(_world, minimap.X, minimap.Y, minimap.Width,
                    canvas.X, canvas.Y, out tileX, out tileY))
                {
                    bool ok = _client.WalkTo(tileX, tileY);
                    _interaction.MarkDestination(tileX, tileY, !ok, nowMs);
                }
                return;
            }

            if (Hud.RunOrbBounds(viewWidth).Contains(canvas.X, canvas.Y))
            {
                ToggleRun();
                return;
            }

            if (canvas.Y < Hud.TopBarHeight) return;

            List<MenuEntry> menu = BuildWorldMenuAt(canvas);
            if (menu.Count == 0) return;

            MenuEntry first = menu[0];

            if (first.Kind == MenuKind.Walk)
            {
                // A click on the ground starts walking AND arms hold-to-walk: while the
                // button stays down the tile under the cursor steers the player; releasing
                // finishes the step in progress and stops. Entity, item and UI clicks take
                // the branches above or below and never arm this.
                ClientPlayer me = _world.Me;
                if (me != null && first.X == me.X && first.Y == me.Y) return;

                bool ok = _movement.BeginHoldToWalk(first.X, first.Y, nowMs);
                _interaction.MarkDestination(first.X, first.Y, !ok, nowMs);

                if (!ok)
                {
                    // Unreachable: keep the red cross, drop the dead gesture.
                    _movement.EndHoldToWalk(nowMs);
                }
                return;
            }

            ExecuteMenuEntry(first);
        }

        private int InventorySlotAt(Point canvas, int viewWidth)
        {
            const int cell = 34;
            const int columns = 4;
            int gridWidth = columns * cell;
            int startX = viewWidth + (Hud.SidebarWidth - gridWidth) / 2;
            int startY = 26;

            if (canvas.X < startX || canvas.Y < startY) return -1;

            int column = (canvas.X - startX) / cell;
            int row = (canvas.Y - startY) / cell;

            if (column < 0 || column >= columns || row < 0 || row >= 7) return -1;

            int slot = row * columns + column;
            if (slot < 0 || slot >= 28) return -1;

            return slot;
        }

        private void ClickInventorySlot(int slot)
        {
            ClientWorld.ItemSlot item = _world.Inventory[slot];
            if (item.IsEmpty)
            {
                _world.SelectedSlot = -1;
                return;
            }

            _world.SelectedSlot = slot;
            _client.SendItemAction(slot, item.Id);
        }

        private bool IsOverOptionsControl(Point canvas)
        {
            OptionsLayout layout = OptionsLayout.For(CanvasWidth - Hud.SidebarWidth);

            return layout.RunToggle.Contains(canvas.X, canvas.Y)
                || layout.ZoomMinus.Contains(canvas.X, canvas.Y)
                || layout.ZoomValue.Contains(canvas.X, canvas.Y)
                || layout.ZoomPlus.Contains(canvas.X, canvas.Y)
                || layout.FaceNorth.Contains(canvas.X, canvas.Y)
                || layout.ShowFps.Contains(canvas.X, canvas.Y);
        }

        private void HandleOptionsClick(Point canvas)
        {
            OptionsLayout layout = OptionsLayout.For(CanvasWidth - Hud.SidebarWidth);

            if (layout.RunToggle.Contains(canvas.X, canvas.Y)) ToggleRun();
            else if (layout.ZoomMinus.Contains(canvas.X, canvas.Y)) _camera.NudgeZoom(-0.1);
            else if (layout.ZoomValue.Contains(canvas.X, canvas.Y)) _camera.ResetZoom();
            else if (layout.ZoomPlus.Contains(canvas.X, canvas.Y)) _camera.NudgeZoom(0.1);
            else if (layout.FaceNorth.Contains(canvas.X, canvas.Y)) _camera.FaceNorth();
            else if (layout.ShowFps.Contains(canvas.X, canvas.Y)) _world.ShowFps = !_world.ShowFps;
        }

        private void Logout()
        {
            _pauseOpen = false;
            _interaction.CloseMenu();
            _interaction.ClearHover();
            _interaction.ClearMarker();
            _loginMode = true;
            _loginStatus = "Logged out.";
            _cameraAttached = false;
            ClearHeldControls();
            _client.Disconnect();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _timer.Stop(); } catch (Exception) { }
                try { _timer.Dispose(); } catch (Exception) { }
                // The sink is static and captures this window; without clearing it a closed
                // window stays rooted forever.
                try { PacketDecoder.SetChatSink(null); } catch (Exception) { }
                try { _client.Disconnect(); } catch (Exception) { }
                try { if (_framebuffer != null) _framebuffer.Dispose(); } catch (Exception) { }
                try { if (_text != null) _text.Dispose(); } catch (Exception) { }
            }
            base.Dispose(disposing);
        }
    }
}
