using System;

namespace DartScape.Client.Controls
{
    /// <summary>
    /// The pose of one humanoid for a single frame.
    /// </summary>
    /// <remarks>
    /// All values are unitless fractions in -1..1 so the renderer can scale them by the
    /// current zoom without the animator needing to know about pixels.
    /// </remarks>
    public struct PlayerPose
    {
        /// <summary>True while the entity is travelling between tiles.</summary>
        public bool Moving;

        /// <summary>True while the entity is running (two tiles per server tick).</summary>
        public bool Running;

        /// <summary>Leg swing, -1 (back) to +1 (forward).</summary>
        public double LegSwing;

        /// <summary>Arm swing, opposite to the legs.</summary>
        public double ArmSwing;

        /// <summary>Body bob, 0 (planted) to 1 (top of the stride).</summary>
        public double BodyBob;

        /// <summary>Idle breathing, -1 to +1. Zero while moving.</summary>
        public double Breath;

        /// <summary>Screen facing: +1 looking right, -1 looking left.</summary>
        public int Facing;
    }

    /// <summary>
    /// Turns step progress into a readable walk / run / idle pose.
    /// </summary>
    /// <remarks>
    /// The phase is the local movement fraction, not a free-running clock. That is what makes
    /// the legs land in step with the travel: the foot is at its furthest when the body is
    /// half way between tiles, so the sprite never looks like it is ice-skating.
    /// </remarks>
    public static class PlayerAnimator
    {
        /// <summary>Radians per second of the idle breathing cycle.</summary>
        public const double BreathRate = 1.6;

        /// <summary>Leg swing amplitude while walking.</summary>
        public const double WalkLegAmplitude = 0.65;

        /// <summary>Leg swing amplitude while running.</summary>
        public const double RunLegAmplitude = 1.0;

        /// <summary>Arm swing amplitude while walking.</summary>
        public const double WalkArmAmplitude = 0.5;

        /// <summary>Arm swing amplitude while running.</summary>
        public const double RunArmAmplitude = 1.0;

        /// <summary>Body bob amplitude while walking.</summary>
        public const double WalkBobAmplitude = 0.6;

        /// <summary>Body bob amplitude while running.</summary>
        public const double RunBobAmplitude = 1.0;

        /// <summary>
        /// Computes the pose for a step fraction in 0..1.
        /// </summary>
        public static PlayerPose Compute(double stepFraction, bool moving, bool running,
            double clockSeconds, int facing)
        {
            var pose = new PlayerPose
            {
                Moving = moving,
                Running = moving && running,
                Facing = facing >= 0 ? 1 : -1
            };

            if (!moving)
            {
                pose.Breath = Math.Sin(clockSeconds * BreathRate);
                return pose;
            }

            double phase = stepFraction;
            if (phase < 0) phase = 0;
            if (phase > 1) phase = 1;

            double angle = phase * Math.PI * 2.0;
            double swing = Math.Sin(angle);

            double legAmplitude = pose.Running ? RunLegAmplitude : WalkLegAmplitude;
            double armAmplitude = pose.Running ? RunArmAmplitude : WalkArmAmplitude;
            double bobAmplitude = pose.Running ? RunBobAmplitude : WalkBobAmplitude;

            pose.LegSwing = swing * legAmplitude;
            pose.ArmSwing = -swing * armAmplitude;

            // Two bobs per stride cycle: the body rises as each leg passes under it.
            pose.BodyBob = Math.Abs(Math.Sin(angle)) * bobAmplitude;
            pose.Breath = 0;

            return pose;
        }

        /// <summary>
        /// Picks a screen facing from a horizontal travel direction, keeping the previous
        /// facing when the movement is nearly vertical.
        /// </summary>
        /// <remarks>
        /// The dead band stops a straight-up walk from flickering left and right as the
        /// fractional screen direction wobbles around zero.
        /// </remarks>
        public static int ChooseFacing(double screenDx, int previousFacing)
        {
            const double DeadBand = 0.15;

            if (screenDx > DeadBand) return 1;
            if (screenDx < -DeadBand) return -1;
            return previousFacing >= 0 ? 1 : -1;
        }
    }
}
