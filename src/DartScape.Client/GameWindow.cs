using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DartScape.Client.Net;
using DartScape.Client.Rendering;
using DartScape.Core.Diagnostics;


namespace DartScape.Client
{
    /// <summary>
    /// The game window: owns the framebuffer, the render loop and all input.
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
    /// Controls follow the original where it has an answer: left click takes the default
    /// action on whatever the cursor is over, right click opens the list of all actions on
    /// that thing ("Walk here" included), and clicking the minimap walks there. On top of
    /// that the camera turns continuously with Q/E or a middle-button drag, zooms with the
    /// wheel, and WASD or the arrow keys walk relative to the screen.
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
        private bool _middleDragging;
        private int _lastMiddleX;
        private long _lastKeyStepMs;

        // -- hover, context menu and pause ------------------------------------
        private string _hoverAction;
        private List<MenuEntry> _menuEntries;
        private ContextMenuGeometry _menuGeometry;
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
            Resize += (s, e) => Invalidate();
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
                    _menuEntries = null;
                    _loginStatus = "";
                    _world.AddChatMessage("Connected to " + _config.Host + ":" + _config.Port + ".", 2);
                    _world.AddChatMessage("WASD/arrows or click to walk. Q/E rotate, right-click menu, Esc options.", 2);
                    break;

                case ConnectionState.Failed:
                    _loginStatus = _client.LastError ?? "Connection failed.";
                    _loginMode = true;
                    break;

                case ConnectionState.Disconnected:
                    if (!_loginMode)
                    {
                        _world.AddChatMessage("Connection closed.", 3);
                        _loginMode = true;
                        _loginStatus = "Disconnected from the server.";
                    }

                    _pauseOpen = false;
                    _menuEntries = null;
                    _hoverAction = null;
                    ClearHeldControls();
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
            // interpolation fraction, so the two are always in phase. Deriving the fraction from
            // a free-running wall clock instead (which is what this used to do) makes the
            // player appear to stutter: the render phase drifts against the tick that moved
            // them, so a step sometimes renders backwards for a frame.
            double interpolation = _world.AdvanceLocal(nowMs);

            UpdateHeldControls(delta, nowMs);

            Render(interpolation);

            // Hover and the context menu use the projection and hit rectangles the frame that
            // was just drawn produced, so what is highlighted is exactly what the pixels show.
            UpdateHover();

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

            _worldRenderer.Draw(_framebuffer, _world, 0, 0, viewWidth, viewHeight, interpolation);

            // Minimap tucked into the top-right corner of the world view, below the status bar.
            LoginRect minimap = Hud.MinimapBounds(viewWidth);
            _worldRenderer.DrawMinimap(_framebuffer, _world, minimap.X, minimap.Y, minimap.Width);

            string status = _chatMode ? "Chat: " + _chatText + "_" : null;
            string action = _chatMode ? null : _hoverAction;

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
            else if (_menuEntries != null)
            {
                _hud.DrawContextMenu(_framebuffer, _menuEntries, _menuGeometry, _mouseCanvas.X, _mouseCanvas.Y);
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
        }

        private void ToggleRun()
        {
            _world.RunEnabled = !_world.RunEnabled;
            _world.AddChatMessage("Run mode " + (_world.RunEnabled ? "on" : "off") + ".", 2);
        }

        /// <summary>
        /// Applies held-key state: Q/E turn the camera, WASD/arrows take a step relative to
        /// what is on screen.
        /// </summary>
        private void UpdateHeldControls(double deltaSeconds, long nowMs)
        {
            if (_loginMode || _pauseOpen || _chatMode || _menuEntries != null) return;

            double dt = deltaSeconds;
            if (dt < 0) dt = 0;
            if (dt > 0.1) dt = 0.1;

            double turn = 0;
            if (_heldKeys.Contains(Keys.Q)) turn -= 1;
            if (_heldKeys.Contains(Keys.E)) turn += 1;

            if (turn != 0)
            {
                _world.CameraAngle = WorldInteraction.WrapAngle(
                    _world.CameraAngle + turn * WorldInteraction.CameraRotateSpeed * dt);
            }

            int screenDx = 0;
            int screenDy = 0;
            if (_heldKeys.Contains(Keys.A) || _heldKeys.Contains(Keys.Left)) screenDx -= 1;
            if (_heldKeys.Contains(Keys.D) || _heldKeys.Contains(Keys.Right)) screenDx += 1;
            if (_heldKeys.Contains(Keys.W) || _heldKeys.Contains(Keys.Up)) screenDy -= 1;
            if (_heldKeys.Contains(Keys.S) || _heldKeys.Contains(Keys.Down)) screenDy += 1;

            if (screenDx == 0 && screenDy == 0) return;

            ClientPlayer me = _world.Me;
            if (me == null) return;

            // Queue the next tile only once the current step is past halfway. That keeps
            // the path continuous while a tap stops after the step already being taken, and
            // it caps walk requests at roughly one per movement tick rather than per frame.
            if (_world.IsLocalWalking && _world.StepFraction < 0.5) return;
            if (nowMs - _lastKeyStepMs < 250) return;

            int worldDx, worldDy;
            if (!WorldInteraction.TryScreenStep(_world.CameraAngle, screenDx, screenDy, out worldDx, out worldDy))
            {
                return;
            }

            _lastKeyStepMs = nowMs;
            _client.WalkTo(me.X + worldDx, me.Y + worldDy);
        }

        // -- hover & cursor ----------------------------------------------------

        private bool IsInWorldView(Point canvas)
        {
            int viewWidth = CanvasWidth - Hud.SidebarWidth;
            int viewHeight = CanvasHeight - Hud.ChatHeight;

            if (canvas.X < 0 || canvas.Y < 0 || canvas.X >= viewWidth || canvas.Y >= viewHeight) return false;
            if (canvas.Y < Hud.TopBarHeight) return false;
            if (Hud.MinimapBounds(viewWidth).Contains(canvas.X, canvas.Y)) return false;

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
            if (_loginMode || _pauseOpen)
            {
                _hoverAction = null;
                return;
            }

            if (_menuEntries != null)
            {
                _hoverAction = _menuEntries.Count > 0 ? _menuEntries[0].Text : null;
                return;
            }

            if (_chatMode || !IsInWorldView(_mouseCanvas))
            {
                _hoverAction = null;
                return;
            }

            List<MenuEntry> menu = BuildWorldMenuAt(_mouseCanvas);
            _hoverAction = menu.Count > 0 ? menu[0].Text : null;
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

            if (_menuEntries != null)
            {
                Cursor = _menuGeometry.RowAt(_mouseCanvas.X, _mouseCanvas.Y) >= 0 ? Cursors.Hand : Cursors.Default;
                return;
            }

            int viewWidth = CanvasWidth - Hud.SidebarWidth;

            if (_mouseCanvas.X >= viewWidth)
            {
                if (_mouseCanvas.Y < TabStripHeight)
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

            if (Hud.MinimapBounds(viewWidth).Contains(_mouseCanvas.X, _mouseCanvas.Y))
            {
                Cursor = Cursors.Hand;
                return;
            }

            Cursor = _hoverAction != null && _hoverAction != "Walk here" ? Cursors.Hand : Cursors.Default;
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

            if (_menuEntries != null)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    _menuEntries = null;
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }

                // Any other key dismisses the open menu and is then handled normally.
                _menuEntries = null;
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
                        e.Handled = true;
                    }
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
        }

        protected override void OnDeactivate(EventArgs e)
        {
            // Alt-tabbing away while holding a direction key would otherwise leave the
            // player walking into a wall forever, because the key-up goes to another window.
            ClearHeldControls();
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

            if (_menuEntries != null)
            {
                if (e.Button == MouseButtons.Left)
                {
                    int row = _menuGeometry.RowAt(canvas.X, canvas.Y);
                    List<MenuEntry> entries = _menuEntries;
                    _menuEntries = null;
                    if (row >= 0 && row < entries.Count) ExecuteMenuEntry(entries[row]);
                }
                else
                {
                    // Right click on an open menu closes it, the same as clicking away.
                    _menuEntries = null;
                }

                UpdateCursor();
                return;
            }

            if (e.Button == MouseButtons.Middle)
            {
                _middleDragging = true;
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
            UpdateCursor();
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            Point canvas = ToCanvas(e.Location);
            _mouseCanvas = canvas;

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
                    _world.CameraAngle = WorldInteraction.WrapAngle(
                        _world.CameraAngle + dx * WorldInteraction.CameraDragSpeed);
                }
            }

            UpdateCursor();
        }

        private void OnMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Middle) _middleDragging = false;
        }

        private void OnMouseLeave(object sender, EventArgs e)
        {
            // Without clearing the hover action the top bar keeps advertising an action for
            // a tile the cursor is no longer over.
            _hoverAction = null;
            if (!_middleDragging && !_loginMode) UpdateCursor();
        }

        private void OnMouseWheel(object sender, MouseEventArgs e)
        {
            if (_loginMode || _pauseOpen) return;

            _world.AdjustZoom(e.Delta > 0 ? 0.1 : -0.1);
        }

        // -- world interaction -------------------------------------------------

        private void OpenMenu(List<MenuEntry> entries, Point anchor)
        {
            _menuEntries = entries;
            _menuGeometry = _hud.MeasureContextMenu(entries, anchor.X, anchor.Y, CanvasWidth, CanvasHeight);
            _hoverAction = entries.Count > 0 ? entries[0].Text : null;
        }

        private void ExecuteMenuEntry(MenuEntry entry)
        {
            if (entry == null) return;

            switch (entry.Kind)
            {
                case MenuKind.Cancel:
                    return;

                case MenuKind.Walk:
                    _client.WalkTo(entry.X, entry.Y);
                    return;

                case MenuKind.NpcAction:
                    _client.SendNpcAction(entry.TargetIndex, entry.Option);
                    return;

                case MenuKind.PlayerAction:
                    _client.SendPlayerAction(entry.TargetIndex, entry.Option);
                    return;

                case MenuKind.Pickup:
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
            if (Hud.MinimapBounds(viewWidth).Contains(canvas.X, canvas.Y)) return;    // minimap
            if (canvas.Y < Hud.TopBarHeight) return;                                  // status bar

            List<MenuEntry> menu2 = BuildWorldMenuAt(canvas);
            if (menu2.Count > 0) OpenMenu(menu2, canvas);
        }

        private void HandleWorldLeftClick(Point canvas)
        {
            int viewWidth = CanvasWidth - Hud.SidebarWidth;
            int viewHeight = CanvasHeight - Hud.ChatHeight;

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
                int tileX, tileY;
                if (WorldRenderer.MinimapToTile(_world, minimap.X, minimap.Y, minimap.Width,
                    canvas.X, canvas.Y, out tileX, out tileY))
                {
                    _client.WalkTo(tileX, tileY);
                }
                return;
            }

            if (canvas.Y < Hud.TopBarHeight) return;

            List<MenuEntry> menu = BuildWorldMenuAt(canvas);
            if (menu.Count > 0) ExecuteMenuEntry(menu[0]);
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
            else if (layout.ZoomMinus.Contains(canvas.X, canvas.Y)) _world.AdjustZoom(-0.1);
            else if (layout.ZoomValue.Contains(canvas.X, canvas.Y)) _world.CameraZoom = 1.0;
            else if (layout.ZoomPlus.Contains(canvas.X, canvas.Y)) _world.AdjustZoom(0.1);
            else if (layout.FaceNorth.Contains(canvas.X, canvas.Y)) _world.CameraAngle = 0;
            else if (layout.ShowFps.Contains(canvas.X, canvas.Y)) _world.ShowFps = !_world.ShowFps;
        }

        private void Logout()
        {
            _pauseOpen = false;
            _menuEntries = null;
            _hoverAction = null;
            _loginMode = true;
            _loginStatus = "Logged out.";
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
