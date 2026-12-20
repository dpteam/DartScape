using System;

namespace DartScape.Client.Controls
{
    /// <summary>
    /// Owns the camera: where it looks, how far it is turned and how far it is zoomed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The camera is deliberately kept out of the window. Everything here is plain maths over
    /// elapsed seconds, so it can be driven by the frame timer in the game and by a fixed
    /// clock in a test, and neither needs a message loop or a form.
    /// </para>
    /// <para>
    /// Rotation is free while the player is turning, but it always settles onto a 45 degree
    /// detent afterwards. A camera parked at an arbitrary angle (74 degrees, say) makes the
    /// isometric grid cut across the tile edges and the walls stop lining up with the tiles
    /// they stand on; the eight detents are the angles at which the projection stays readable.
    /// </para>
    /// <para>
    /// Zoom is smoothed rather than applied directly: a wheel notch is a target, and the
    /// rendered zoom chases it. Snapping the scale changes every projected coordinate in the
    /// same frame, which reads as a jump cut.
    /// </para>
    /// </remarks>
    public sealed class CameraController
    {
        /// <summary>Distance between rotation detents: 45 degrees.</summary>
        public const double DetentRadians = Math.PI / 4.0;

        /// <summary>Radians per second while Q or E is held.</summary>
        public const double TurnSpeed = 2.6;

        /// <summary>Radians per canvas pixel while the middle button is dragged.</summary>
        public const double DragSpeed = 0.012;

        /// <summary>Closest zoom the renderer supports.</summary>
        public const double MinZoom = 0.70;

        /// <summary>Furthest zoom the renderer supports.</summary>
        public const double MaxZoom = 1.60;

        /// <summary>Default zoom factor (100%).</summary>
        public const double DefaultZoom = 1.0;

        /// <summary>How far ahead of the player the camera leans, in tiles.</summary>
        public const double LookAheadTiles = 0.7;

        /// <summary>Rate at which the rendered angle chases its target, per second.</summary>
        private const double AngleEase = 13.0;

        /// <summary>Rate at which the rendered zoom chases its target, per second.</summary>
        private const double ZoomEase = 11.0;

        /// <summary>Rate at which the look-ahead offset grows and decays.</summary>
        private const double LookAheadEase = 3.2;

        /// <summary>Rate at which the focus point chases the player.</summary>
        private const double FocusEase = 17.0;

        /// <summary>Angles closer than this are treated as settled.</summary>
        private const double AngleEpsilon = 0.0005;

        /// <summary>Zoom values closer than this are treated as settled.</summary>
        private const double ZoomEpsilon = 0.0005;

        private bool _turning;
        private bool _initialised;

        /// <summary>The angle the frame is drawn at, in radians, in [0, 2*pi).</summary>
        public double Angle { get; private set; }

        /// <summary>The detent (or held angle) the rendered angle is easing towards.</summary>
        public double TargetAngle { get; private set; }

        /// <summary>The zoom the frame is drawn at.</summary>
        public double Zoom { get; private set; }

        /// <summary>The zoom the rendered value is easing towards.</summary>
        public double TargetZoom { get; private set; }

        /// <summary>World position the camera is centred on, in tiles.</summary>
        public double FocusX { get; private set; }

        /// <summary>World position the camera is centred on, in tiles.</summary>
        public double FocusY { get; private set; }

        /// <summary>Current look-ahead offset, in tiles.</summary>
        public double LookAheadX { get; private set; }

        /// <summary>Current look-ahead offset, in tiles.</summary>
        public double LookAheadY { get; private set; }

        /// <summary>True while Q/E or a middle-button drag is being held.</summary>
        public bool IsTurning
        {
            get { return _turning; }
        }

        /// <summary>True while the angle or the zoom is still easing towards its target.</summary>
        public bool IsSettling
        {
            get
            {
                return Math.Abs(ShortestDelta(Angle, TargetAngle)) > AngleEpsilon
                    || Math.Abs(TargetZoom - Zoom) > ZoomEpsilon;
            }
        }

        /// <summary>
        /// Places the camera immediately, without easing. Used on login and on logout.
        /// </summary>
        public void Reset(double angle, double zoom, double focusX, double focusY)
        {
            Angle = WrapAngle(angle);
            TargetAngle = Angle;
            Zoom = ClampZoom(zoom);
            TargetZoom = Zoom;
            FocusX = focusX;
            FocusY = focusY;
            LookAheadX = 0;
            LookAheadY = 0;
            _turning = false;
            _initialised = true;
        }

        /// <summary>
        /// Turns the camera by a free angle and keeps it free until <see cref="EndTurn"/>.
        /// </summary>
        /// <remarks>
        /// While a turn is held the target follows the rendered angle exactly, so no detent
        /// fights the player mid-gesture. Releasing is what picks the nearest detent.
        /// </remarks>
        public void Turn(double radians)
        {
            if (radians == 0) return;

            Angle = WrapAngle(Angle + radians);
            TargetAngle = Angle;
            _turning = true;
        }

        /// <summary>Turns by a middle-button drag measured in canvas pixels.</summary>
        public void DragTurn(double pixels)
        {
            Turn(pixels * DragSpeed);
        }

        /// <summary>Ends a free turn and settles on the nearest 45 degree detent.</summary>
        public void EndTurn()
        {
            _turning = false;
            TargetAngle = NearestDetent(Angle);
        }

        /// <summary>Turns the camera to face north (0 degrees) by the shortest arc.</summary>
        public void FaceNorth()
        {
            _turning = false;
            TargetAngle = 0;
        }

        /// <summary>Nudges the zoom target by one step.</summary>
        public void NudgeZoom(double delta)
        {
            TargetZoom = ClampZoom(TargetZoom + delta);
        }

        /// <summary>Sets the zoom target, clamped to the supported range.</summary>
        public void SetZoomTarget(double zoom)
        {
            TargetZoom = ClampZoom(zoom);
        }

        /// <summary>Returns the zoom target to 100%.</summary>
        public void ResetZoom()
        {
            TargetZoom = DefaultZoom;
        }

        /// <summary>
        /// Advances the smoothing, the look-ahead and the focus point.
        /// </summary>
        /// <param name="dtSeconds">Elapsed time since the previous frame, clamped internally.</param>
        /// <param name="playerX">The player's smooth world x, in tiles.</param>
        /// <param name="playerY">The player's smooth world y, in tiles.</param>
        /// <param name="velocityX">Player velocity in tiles per second, for look-ahead.</param>
        /// <param name="velocityY">Player velocity in tiles per second, for look-ahead.</param>
        /// <param name="moving">True while the player is actually travelling.</param>
        public void Update(double dtSeconds, double playerX, double playerY,
            double velocityX, double velocityY, bool moving)
        {
            double dt = dtSeconds;
            if (dt < 0) dt = 0;
            if (dt > 0.1) dt = 0.1;

            if (!_initialised)
            {
                Reset(0, DefaultZoom, playerX, playerY);
                return;
            }

            // --- rotation -----------------------------------------------------
            if (!_turning)
            {
                double delta = ShortestDelta(Angle, TargetAngle);
                if (Math.Abs(delta) <= AngleEpsilon)
                {
                    Angle = WrapAngle(TargetAngle);
                }
                else
                {
                    Angle = WrapAngle(Angle + delta * Ease(AngleEase, dt));
                }
            }

            // --- zoom ---------------------------------------------------------
            double zoomDelta = TargetZoom - Zoom;
            if (Math.Abs(zoomDelta) <= ZoomEpsilon) Zoom = TargetZoom;
            else Zoom += zoomDelta * Ease(ZoomEase, dt);

            // --- look-ahead ---------------------------------------------------
            double targetLookX = 0;
            double targetLookY = 0;

            if (moving)
            {
                double speed = Math.Sqrt(velocityX * velocityX + velocityY * velocityY);
                if (speed > 0.0001)
                {
                    // Cap the lean so a very fast correction glide cannot throw the camera.
                    double scale = LookAheadTiles / speed;
                    targetLookX = velocityX * scale;
                    targetLookY = velocityY * scale;
                }
            }

            double lookEase = Ease(LookAheadEase, dt);
            LookAheadX += (targetLookX - LookAheadX) * lookEase;
            LookAheadY += (targetLookY - LookAheadY) * lookEase;

            // --- focus --------------------------------------------------------
            double desiredX = playerX + LookAheadX;
            double desiredY = playerY + LookAheadY;

            double focusEase = Ease(FocusEase, dt);
            FocusX += (desiredX - FocusX) * focusEase;
            FocusY += (desiredY - FocusY) * focusEase;
        }

        /// <summary>Wraps an angle into [0, 2*pi).</summary>
        public static double WrapAngle(double angle)
        {
            const double FullTurn = Math.PI * 2.0;

            angle %= FullTurn;
            if (angle < 0) angle += FullTurn;
            return angle;
        }

        /// <summary>The signed shortest rotation from <paramref name="from"/> to <paramref name="to"/>.</summary>
        public static double ShortestDelta(double from, double to)
        {
            double delta = WrapAngle(to - from);

            if (delta > Math.PI) delta -= Math.PI * 2.0;

            return delta;
        }

        /// <summary>The nearest 45 degree detent to an angle.</summary>
        public static double NearestDetent(double angle)
        {
            double steps = Math.Round(WrapAngle(angle) / DetentRadians);

            return WrapAngle(steps * DetentRadians);
        }

        /// <summary>Clamps a zoom factor to the range the renderer supports.</summary>
        public static double ClampZoom(double zoom)
        {
            if (zoom < MinZoom) return MinZoom;
            if (zoom > MaxZoom) return MaxZoom;
            return zoom;
        }

        /// <summary>
        /// Fraction of a remaining difference to remove this frame for a given rate.
        /// </summary>
        /// <remarks>
        /// Exponential rather than linear: it is frame-rate independent and it has no overshoot,
        /// so the camera can never wobble around a detent.
        /// </remarks>
        private static double Ease(double ratePerSecond, double dt)
        {
            double amount = 1.0 - Math.Exp(-ratePerSecond * dt);

            if (amount < 0) return 0;
            if (amount > 1) return 1;
            return amount;
        }
    }
}
