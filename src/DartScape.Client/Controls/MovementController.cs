using System;
using DartScape.Client.Rendering;

namespace DartScape.Client.Controls
{
    /// <summary>
    /// Turns held keys and a held mouse button into walk requests for the local player.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The client predicts its own steps, so the controller only has to decide <em>when</em> to
    /// ask for the next tile. It never moves the player itself; that is
    /// <see cref="ClientWorld.SetLocalPath"/>'s job, which keeps the step clock, the
    /// interpolation phase and the run energy in one place.
    /// </para>
    /// <para>
    /// Holding the left button keeps re-targeting the tile under the cursor. Releasing stops
    /// after the step already in progress instead of walking the rest of a stale path — that
    /// is what makes "drag the character around" feel like steering rather than like issuing
    /// commands.
    /// </para>
    /// <para>
    /// No WinForms types are used here: keys arrive as four booleans and the mouse as a tile,
    /// so the whole thing runs in a test with no message loop.
    /// </para>
    /// </remarks>
    public sealed class MovementController
    {
        /// <summary>Length of a walking step, matching the server tick.</summary>
        public const int WalkStepMs = ClientWorld.TickMs;

        /// <summary>Length of a running step: two tiles per server tick.</summary>
        public const int RunStepMs = ClientWorld.RunTickMs;

        /// <summary>Run energy at which running stops, mirrored from the server.</summary>
        public const int RunEnergyMax = ClientWorld.RunEnergyMax;

        /// <summary>How long the button must be held before a release stops the walk.</summary>
        public const int HoldThresholdMs = 250;

        /// <summary>Minimum spacing between re-paths while the button is held.</summary>
        public const int HoldRequestMs = 100;

        private readonly ClientWorld _world;
        private readonly Func<int, int, bool> _walkTo;

        private bool _runToggle;
        private bool _shiftHeld;

        private int _screenDx;
        private int _screenDy;
        private long _lastStepMs;

        private bool _holdActive;
        private bool _holdMoved;
        private long _holdStartedMs;
        private int _holdX;
        private int _holdY;
        private int _lastRequestX = int.MinValue;
        private int _lastRequestY = int.MinValue;
        private int _lastRequestFromX = int.MinValue;
        private int _lastRequestFromY = int.MinValue;
        private bool _lastRequestOk;
        private long _lastHoldRequestMs;

        public MovementController(ClientWorld world, Func<int, int, bool> walkTo)
        {
            if (world == null) throw new ArgumentNullException("world");

            _world = world;
            _walkTo = walkTo;
        }

        /// <summary>True when running is switched on, independent of Shift.</summary>
        public bool RunToggle
        {
            get { return _runToggle; }
        }

        /// <summary>True while Shift is held.</summary>
        public bool ShiftHeld
        {
            get { return _shiftHeld; }
        }

        /// <summary>
        /// True when the next step will be a run: running is requested and there is energy.
        /// </summary>
        public bool RunActive
        {
            get { return (_runToggle || _shiftHeld) && _world.RunEnergy > 0; }
        }

        /// <summary>
        /// True while the left button is steering the player.
        /// </summary>
        public bool IsHolding
        {
            get { return _holdActive; }
        }

        /// <summary>The tile the held button is pointing at.</summary>
        public int HoldTileX
        {
            get { return _holdX; }
        }

        /// <summary>The tile the held button is pointing at.</summary>
        public int HoldTileY
        {
            get { return _holdY; }
        }

        /// <summary>True when the most recent hold request reached a walkable tile.</summary>
        public bool LastRequestOk
        {
            get { return _lastRequestOk; }
        }

        /// <summary>Switches running on or off and tells the world, so walk packets agree.</summary>
        public void ToggleRun()
        {
            _runToggle = !_runToggle;
            SyncRunState();
        }

        /// <summary>Sets the temporary "run while held" state.</summary>
        public void SetShift(bool held)
        {
            if (_shiftHeld == held) return;

            _shiftHeld = held;
            SyncRunState();
        }

        /// <summary>
        /// Applies the current set of held direction keys, in screen space.
        /// </summary>
        /// <remarks>
        /// A transition from standing still to a direction takes its first step immediately, on
        /// the key press. Anything slower reads as input lag even when the step timing itself
        /// is correct.
        /// </remarks>
        public void SetKeys(bool up, bool down, bool left, bool right, long nowMs)
        {
            SyncRunState();

            int dx = (right ? 1 : 0) - (left ? 1 : 0);
            int dy = (down ? 1 : 0) - (up ? 1 : 0);

            bool wasIdle = _screenDx == 0 && _screenDy == 0;

            _screenDx = dx;
            _screenDy = dy;

            if (dx == 0 && dy == 0)
            {
                _lastStepMs = 0;
                return;
            }

            // While the mouse button is steering, the button wins; the keys take over again
            // as soon as it is released.
            if (_holdActive) return;

            if (wasIdle) TryStep(nowMs);
        }

        /// <summary>Releases every held key, used when the window loses focus.</summary>
        public void ReleaseKeys()
        {
            _screenDx = 0;
            _screenDy = 0;
            _lastStepMs = 0;
        }

        /// <summary>
        /// Advances keyboard stepping and hold-to-walk. Call once per frame.
        /// </summary>
        public void Update(long nowMs)
        {
            SyncRunState();

            if (_holdActive)
            {
                RequestHoldTarget(nowMs);
                return;
            }

            if (_screenDx == 0 && _screenDy == 0) return;

            ClientPlayer me = _world.Me;
            if (me == null) return;

            // Queue the next tile once the current step is past halfway: the path stays
            // continuous and a tap still stops after the step already in progress.
            if (_world.IsLocalWalking && _world.StepFraction < 0.5) return;

            if (_lastStepMs != 0 && nowMs - _lastStepMs < _world.StepIntervalMs / 2) return;

            TryStep(nowMs);
        }

        /// <summary>
        /// Starts steering the player towards a tile while the button is held.
        /// </summary>
        /// <returns>True when a path towards the tile was found and walking started.</returns>
        public bool BeginHoldToWalk(int tileX, int tileY, long nowMs)
        {
            _holdActive = true;
            _holdMoved = false;
            _holdStartedMs = nowMs;
            _holdX = tileX;
            _holdY = tileY;
            _lastRequestX = int.MinValue;
            _lastRequestY = int.MinValue;
            _lastRequestFromX = int.MinValue;
            _lastRequestFromY = int.MinValue;
            _lastRequestOk = false;
            _lastHoldRequestMs = 0;

            RequestHoldTarget(nowMs);

            return _lastRequestOk;
        }

        /// <summary>Moves the steering target as the cursor crosses tiles.</summary>
        public void MoveHoldTarget(int tileX, int tileY)
        {
            if (!_holdActive) return;
            if (tileX == _holdX && tileY == _holdY) return;

            _holdX = tileX;
            _holdY = tileY;
            _holdMoved = true;
        }

        /// <summary>
        /// Ends steering. Returns true when the gesture counted as a hold, in which case the
        /// player stops after the step in progress rather than finishing the old path.
        /// </summary>
        public bool EndHoldToWalk(long nowMs)
        {
            if (!_holdActive) return false;

            _holdActive = false;

            bool wasHold = _holdMoved || nowMs - _holdStartedMs >= HoldThresholdMs;

            if (wasHold) _world.TrimLocalPath(0);

            return wasHold;
        }

        /// <summary>Stops all movement, used by Escape, chat and menu opening.</summary>
        public void Cancel()
        {
            _screenDx = 0;
            _screenDy = 0;
            _lastStepMs = 0;
            _holdActive = false;
            _holdMoved = false;
            _world.TrimLocalPath(0);
        }

        /// <summary>Mirrors the requested run state into the world so walk packets carry it.</summary>
        /// <remarks>
        /// This is the <em>requested</em> state, not whether a run step can be taken right now:
        /// when energy reaches zero the step interval falls back to walking on its own, and the
        /// run indicator still shows that running is switched on. That matches the server,
        /// which keeps <c>RunEnabled</c> set and simply takes one step per tick while the bar
        /// is empty.
        /// </remarks>
        private void SyncRunState()
        {
            _world.RunEnabled = _runToggle || _shiftHeld;
        }

        /// <summary>Takes one tile towards the held screen direction, if it is walkable.</summary>
        /// <remarks>
        /// The direct match is tried first. If that tile is blocked - a wall, or the corner rule
        /// refusing a diagonal while both sides are open - the controller slides along the
        /// nearest direction that still points roughly the same way on screen. Without the
        /// fallback, holding D at the spawn point (where the diagonal is blocked) did literally
        /// nothing, which reads as the keyboard being broken.
        /// </remarks>
        private bool TryStep(long nowMs)
        {
            ClientPlayer me = _world.Me;
            if (me == null) return false;

            _lastStepMs = nowMs;

            if (_walkTo == null) return false;

            for (int rank = 0; rank < 3; rank++)
            {
                int worldDx, worldDy;
                if (!WorldInteraction.TryScreenStep(_world.CameraAngle, _screenDx, _screenDy, rank,
                    out worldDx, out worldDy))
                {
                    break;
                }

                if (_walkTo(me.X + worldDx, me.Y + worldDy)) return true;
            }

            return false;
        }

        /// <summary>Re-paths towards the held tile when it is worth asking again.</summary>
        private void RequestHoldTarget(long nowMs)
        {
            if (_walkTo == null) return;

            int myX = _world.MyX;
            int myY = _world.MyY;

            if (myX == _holdX && myY == _holdY) return;

            bool targetChanged = _holdX != _lastRequestX || _holdY != _lastRequestY;
            bool originChanged = myX != _lastRequestFromX || myY != _lastRequestFromY;

            if (_lastHoldRequestMs != 0 && nowMs - _lastHoldRequestMs < HoldRequestMs) return;

            if (!targetChanged)
            {
                // Same tile as last time: a path that succeeded is still being walked (or the
                // player is already standing on it). Only a failure is worth retrying, and
                // only once the player has moved somewhere the answer could differ.
                if (_lastRequestOk && (_world.IsLocalWalking || !originChanged)) return;
                if (!_lastRequestOk && !originChanged) return;
            }

            _lastRequestX = _holdX;
            _lastRequestY = _holdY;
            _lastRequestFromX = myX;
            _lastRequestFromY = myY;
            _lastHoldRequestMs = nowMs;

            _lastRequestOk = _walkTo(_holdX, _holdY);
        }
    }
}
