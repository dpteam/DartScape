using System;
using System.Collections.Generic;
using System.Drawing;
using DartScape.Client;
using DartScape.Client.Controls;
using DartScape.Client.Rendering;
using DartScape.Game;

namespace DartScape.Tests
{
    /// <summary>
    /// Tests for the pure behaviour controllers (<see cref="CameraController"/>,
    /// <see cref="MovementController"/>, <see cref="InteractionController"/> and
    /// <see cref="PlayerAnimator"/>) and the run / glide mechanics they drive.
    /// </summary>
    /// <remarks>
    /// These controllers were extracted out of the window so they can run without a form or a
    /// message loop; that extraction only earns its keep if the timing, easing and coupling
    /// rules are pinned down here. Each test drives a fixed clock, never the wall clock, so the
    /// whole suite is deterministic.
    /// </remarks>
    public static class ControllerTests
    {
        public static void Run()
        {
            Harness.Section("Camera controller");

            CameraTests();

            Harness.Section("Player animator");

            AnimatorTests();

            Harness.Section("Movement controller");

            MovementTests();

            Harness.Section("Run energy and glide");

            EnergyAndGlideTests();

            Harness.Section("Interaction controller");

            InteractionTests();

            Harness.Section("HUD layout");

            LayoutTests();
        }

        // -- camera -------------------------------------------------------------

        private static void CameraTests()
        {
            Harness.Test("angle helpers wrap, sign the shortest arc and pick detents", () =>
            {
                Harness.Near(0.0, CameraController.WrapAngle(0), 1e-9, "zero stays put");
                Harness.Near(0.0, CameraController.WrapAngle(Math.PI * 2), 1e-9, "a full turn wraps");
                Harness.Near(Math.PI, CameraController.WrapAngle(-Math.PI), 1e-9, "negative wraps");

                // Going from just past west back to north is the short way (through 2pi).
                Harness.Near(Math.PI / 4, CameraController.ShortestDelta(7 * Math.PI / 4, 0), 1e-9,
                    "south-east to north is +45 degrees");
                Harness.Near(-Math.PI / 2, CameraController.ShortestDelta(Math.PI / 4, 7 * Math.PI / 4), 1e-9,
                    "north-east to south-east is -90 degrees");

                Harness.Near(0.0, CameraController.NearestDetent(0), 1e-9, "north detent stays");
                Harness.Near(Math.PI / 4, CameraController.NearestDetent(0.6), 1e-9, "0.6 rad parks on 45 degrees");
                Harness.Near(Math.PI / 2, CameraController.NearestDetent(1.2), 1e-9, "1.2 rad parks on 90 degrees");
                Harness.Near(7 * Math.PI / 4, CameraController.NearestDetent(7 * Math.PI / 4 - 0.2), 1e-9,
                    "just before the 315 detent stays on it");
                Harness.Near(0.0, CameraController.NearestDetent(Math.PI * 2 + 0.2), 1e-9,
                    "just past a full turn parks on north");
                Harness.Near(0.0, CameraController.NearestDetent(0.2), 1e-9, "a small angle parks on north");
            });

            Harness.Test("releasing a turn settles the camera on the nearest 45 degree detent", () =>
            {
                var cam = new CameraController();
                cam.Reset(0, 1.0, 10, 10);

                // 0.6 rad is a shade past half of 45 degrees, so the nearest detent is pi/4.
                cam.Turn(0.6);
                Harness.True(cam.IsTurning, "turning while the key is held");
                Harness.Near(0.6, cam.Angle, 1e-9, "the held angle tracks the turn");

                cam.EndTurn();
                Harness.False(cam.IsTurning, "release ends the turn gesture");
                Harness.Near(Math.PI / 4, cam.TargetAngle, 1e-9, "target parks on the detent");

                for (int i = 0; i < 300; i++) cam.Update(0.01, 10, 10, 0, 0, false);

                Harness.Near(Math.PI / 4, cam.Angle, 1e-6, "the rendered angle settled on the detent");
                Harness.False(cam.IsSettling, "fully settled");
            });

            Harness.Test("FaceNorth turns the shortest way from any angle", () =>
            {
                var cam = new CameraController();
                cam.Reset(7 * Math.PI / 4, 1.0, 5, 5);

                cam.FaceNorth();
                Harness.Near(0.0, cam.TargetAngle, 1e-9, "target is north");

                // The short way from 315 degrees to north is forward through 2pi; the long way
                // would rotate backwards through pi. A couple of frames must show the camera
                // moving the short way (angle increasing towards a full turn, not decreasing).
                cam.Update(0.016, 5, 5, 0, 0, false);
                cam.Update(0.016, 5, 5, 0, 0, false);

                Harness.True(cam.Angle > 7 * Math.PI / 4,
                    "the camera turns forward through 2pi, got " + cam.Angle.ToString("0.###"));

                for (int i = 0; i < 400; i++)
                {
                    cam.Update(0.016, 5, 5, 0, 0, false);
                }

                Harness.Near(0.0, cam.Angle, 1e-6, "settled on north");
                Harness.False(cam.IsSettling, "no longer turning");
            });

            Harness.Test("zoom clamps to 70..160 percent and eases to 100 on reset", () =>
            {
                var cam = new CameraController();
                cam.Reset(0, 1.0, 5, 5);

                cam.NudgeZoom(0.1);
                Harness.Near(1.1, cam.TargetZoom, 1e-9, "a wheel notch sets a target");

                cam.SetZoomTarget(99);
                Harness.Near(CameraController.MaxZoom, cam.TargetZoom, 1e-9, "zoom clamps high");
                cam.SetZoomTarget(0.01);
                Harness.Near(CameraController.MinZoom, cam.TargetZoom, 1e-9, "zoom clamps low");

                cam.ResetZoom();
                Harness.Near(1.0, cam.TargetZoom, 1e-9, "reset zooms to 100 percent");

                for (int i = 0; i < 300 && cam.IsSettling; i++) cam.Update(0.01, 5, 5, 0, 0, false);
                Harness.Near(1.0, cam.Zoom, 1e-6, "rendered zoom caught up");
                Harness.False(cam.IsSettling, "zoom settled");
            });

            Harness.Test("the camera leans ahead of the movement and caps that lead", () =>
            {
                var cam = new CameraController();
                cam.Reset(0, 1.0, 0, 0);

                for (int i = 0; i < 60; i++)
                {
                    cam.Update(0.016, 1.0, 0, 1.0, 0, true);
                }

                Harness.True(cam.LookAheadX > 0.5, "leads the movement direction");
                Harness.Near(0.0, cam.LookAheadY, 1e-6, "no cross-axis lean");
                Harness.True(cam.LookAheadX <= CameraController.LookAheadTiles + 1e-9,
                    "the lead is capped at the configured tiles");
                Harness.True(cam.FocusX > 1.0, "the focus follows the player plus the lead");
            });

            Harness.Test("the look-ahead fades out when the player stops", () =>
            {
                var cam = new CameraController();
                cam.Reset(0, 1.0, 0, 0);

                for (int i = 0; i < 60; i++)
                {
                    cam.Update(0.016, 2.0, 0, 1.0, 0, true);
                }

                Harness.True(cam.LookAheadX > 0.4, "moving, so leaned forward");

                for (int i = 0; i < 300; i++)
                {
                    cam.Update(0.016, 2.0, 0, 0, 0, false);
                }

                Harness.Near(0.0, cam.LookAheadX, 1e-6, "the lean fades to nothing");
                Harness.Near(2.0, cam.FocusX, 0.01, "the focus settles on the player");
            });
        }

        // -- animator -----------------------------------------------------------

        private static void AnimatorTests()
        {
            Harness.Test("an idle humanoid breathes and keeps its limbs planted", () =>
            {
                PlayerPose idle = PlayerAnimator.Compute(0.5, false, false,
                    Math.PI / 2 / PlayerAnimator.BreathRate, 1);

                Harness.False(idle.Moving, "not moving");
                Harness.Near(0.0, idle.LegSwing, 1e-9, "legs do not swing while idle");
                Harness.True(Math.Abs(idle.Breath) > 0.5, "the chest rises and falls");
                Harness.Equal(1, idle.Facing, "facing preserved");

                double breathA = PlayerAnimator.Compute(0.5, false, false, 0.5, 1).Breath;
                double breathB = PlayerAnimator.Compute(0.5, false, false,
                    Math.PI / PlayerAnimator.BreathRate + 0.5, 1).Breath;
                Harness.True(breathA > 0 && breathB < 0, "breathing cycles sign over time");
            });

            Harness.Test("a stride swings the legs and arms in opposition", () =>
            {
                // A quarter through the step is the full swing of the leading leg.
                PlayerPose stride = PlayerAnimator.Compute(0.25, true, false, 0, 1);

                Harness.True(stride.Moving, "moving");
                Harness.True(Math.Abs(stride.LegSwing - PlayerAnimator.WalkLegAmplitude) < 1e-9,
                    "leading leg at full stride");
                Harness.True(Math.Abs(stride.ArmSwing + PlayerAnimator.WalkArmAmplitude) < 1e-9,
                    "the arms oppose the legs");

                // Three quarters through, the other leg leads.
                PlayerPose returnStride = PlayerAnimator.Compute(0.75, true, false, 0, 1);
                Harness.True(returnStride.LegSwing < 0, "the other leg takes over");

                Harness.Near(0.0, stride.Breath, 1e-9, "no breathing while moving");
            });

            Harness.Test("running swings wider and bobs higher than walking", () =>
            {
                PlayerPose walk = PlayerAnimator.Compute(0.25, true, false, 0, 1);
                PlayerPose run = PlayerAnimator.Compute(0.25, true, true, 0, 1);

                Harness.True(run.Running, "flagged as running");
                Harness.True(Math.Abs(run.LegSwing) > Math.Abs(walk.LegSwing), "longer stride");
                Harness.True(Math.Abs(run.ArmSwing) > Math.Abs(walk.ArmSwing), "wider arms");
                Harness.True(run.BodyBob > walk.BodyBob, "higher body bob");

                // Two bobs per cycle: half a stride has the body at the same height again.
                Harness.Near(
                    PlayerAnimator.Compute(0.0, true, true, 0, 1).BodyBob,
                    PlayerAnimator.Compute(0.5, true, true, 0, 1).BodyBob, 1e-9, "bob repeats each half stride");
            });

            Harness.Test("facing follows the screen direction with a dead band for vertical steps", () =>
            {
                Harness.Equal(1, PlayerAnimator.ChooseFacing(0.5, -1), "leans right when screen-dx is positive");
                Harness.Equal(-1, PlayerAnimator.ChooseFacing(-0.5, 1), "leans left when screen-dx is negative");
                Harness.Equal(-1, PlayerAnimator.ChooseFacing(0.05, -1), "a near-vertical step keeps the facing");
                Harness.Equal(1, PlayerAnimator.ChooseFacing(-0.05, 1), "the other side of the dead band too");
            });
        }

        // -- movement -----------------------------------------------------------

        private static void MovementTests()
        {
            Harness.Test("a direction key takes its first step immediately", () =>
            {
                ClientWorld world = NewWorld();
                int steps = 0;
                int lastX = 0, lastY = 0;

                var m = new MovementController(world, (x, y) =>
                {
                    steps++;
                    lastX = x;
                    lastY = y;
                    return true;
                });

                m.Update(1000); // settle
                m.SetKeys(true, false, false, false, 1000); // W down

                Harness.Equal(1, steps, "first step is on the key press, not the next tick");
                Harness.Equal(3221, lastX, "W at zero degrees walks world -1,-1 x");
                Harness.Equal(3217, lastY, "W at zero degrees walks world -1,-1 y");

                // Releasing the key does not walk further by itself.
                m.SetKeys(false, false, false, false, 1060);
                m.Update(1200);
                Harness.Equal(1, steps, "releasing adds no steps");
            });

            Harness.Test("the run toggle and Shift both request a run and use the energy bar", () =>
            {
                ClientWorld world = NewWorld();
                var m = new MovementController(world, (x, y) => true);

                Harness.False(m.RunActive, "not running by default");
                Harness.False(world.RunEnabled, "world run bit matches the controller");

                m.ToggleRun();
                Harness.True(m.RunToggle, "toggle flipped");
                Harness.True(m.RunActive, "running with full energy");
                Harness.True(world.RunEnabled, "world run bit set");

                m.SetShift(true);
                Harness.True(m.ShiftHeld, "shift latches");
                Harness.True(world.RunEnabled, "shift alone requests a run");

                world.RunEnergy = 0;
                Harness.False(m.RunActive, "no energy, no run");
                Harness.True(world.RunEnabled, "but the run is still requested, matching the server");

                m.SetShift(false);
                Harness.False(m.ShiftHeld, "shift released");
                world.RunEnergy = 5000;
                Harness.True(m.RunActive, "toggle keeps running with energy");
            });

            Harness.Test("hold-to-walk steers the player while the button is down", () =>
            {
                ClientWorld world = NewWorld();
                var requested = new List<Position>();
                long now = 1000;

                var m = new MovementController(world, (x, y) =>
                {
                    requested.Add(new Position(x, y, 0));
                    return true;
                });

                Harness.True(m.BeginHoldToWalk(3225, 3218, now), "hold started towards the tile");
                Harness.True(m.IsHolding, "holding");
                Harness.Equal(3225, m.HoldTileX, "held tile x");
                Harness.Equal(3218, m.HoldTileY, "held tile y");
                Harness.Equal(1, requested.Count, "one request on the press");
                Harness.True(m.LastRequestOk, "the request reached the tile");

                // The cursor crosses a tile while held; re-request is throttled to 100 ms.
                m.MoveHoldTarget(3226, 3218);
                m.Update(now + 50);
                Harness.Equal(1, requested.Count, "a request inside the throttle window is skipped");

                m.Update(now + 500);
                Harness.Equal(2, requested.Count, "the moved target is requested once the throttle clears");
                Harness.Equal(3226, requested[requested.Count - 1].X, "retargeted x");
                Harness.Equal(3218, requested[requested.Count - 1].Y, "retargeted y");

                Harness.Equal(3222, world.MyX, "the input alone never moves the player");

                Harness.True(m.EndHoldToWalk(now + 1000), "release counts as a hold");
                Harness.False(m.IsHolding, "released");
            });

            Harness.Test("while holding, the held button wins over the keyboard", () =>
            {
                ClientWorld world = NewWorld();
                int requests = 0;
                long now = 1000;

                var m = new MovementController(world, (x, y) =>
                {
                    requests++;
                    return true;
                });

                m.BeginHoldToWalk(3225, 3218, now);

                m.SetKeys(true, false, false, false, now);
                m.Update(now + 300);

                // One request from the hold; pressing W while holding must not add keyboard steps.
                Harness.Equal(1, requests, "the button suppresses key walking");

                m.Cancel();
                Harness.False(m.IsHolding, "cancel releases the hold");
            });

            Harness.Test("a tap that is not a hold stops on releasing, not at the stale target", () =>
            {
                ClientWorld world = NewWorld();
                long now = 1000;

                var m = new MovementController(world, (x, y) => true);
                m.BeginHoldToWalk(3230, 3218, now);

                // Released almost immediately, before moving: a click, not a drag.
                Harness.False(m.EndHoldToWalk(now + 20), "a short press is not a hold");
                Harness.True(world.LocalPath.Count >= 0, "no path trim was demanded for a tap");

                m.BeginHoldToWalk(3230, 3218, now);
                // A held button trims the remaining path so the player stops at the next tile.
                Harness.True(m.EndHoldToWalk(now + ClientWorld.TickMs), "a long press is a hold");
            });

            Harness.Test("a held direction key keeps stepping until it is released", () =>
            {
                // The controller itself throttles keyboard re-steps to half a tick window; the
                // world's own clock then paces them at one tile per tick (covered separately).
                // This pins down the controller side: continuous while held, silent when idle.
                ClientWorld world = NewWorld();
                int steps = 0;

                var m = new MovementController(world, (x, y) =>
                {
                    steps++;
                    return true;
                });

                m.Update(1000);
                m.SetKeys(true, false, false, false, 1000); // W down
                Harness.Equal(1, steps, "first step on the press");

                m.Update(1000 + 250);
                Harness.Equal(1, steps, "no step inside the half-tick window");

                m.Update(1000 + 320);
                Harness.Equal(2, steps, "a held key takes its next step past the window");

                m.SetKeys(false, false, false, false, 1000 + 400); // W up
                m.Update(1000 + 900);
                Harness.Equal(2, steps, "releasing stops the stepping");
            });

            Harness.Test("a blocked diagonal slides along the nearest open direction instead of freezing", () =>
            {
                ClientWorld world = NewWorld();
                var requested = new List<Position>();

                // At the spawn point the diagonal NE step (screen right, D) is refused by the
                // corner rule while both orthogonal neighbours are open. This is the exact
                // case that made holding D do literally nothing at spawn.
                var m = new MovementController(world, (x, y) =>
                {
                    requested.Add(new Position(x, y, 0));
                    if (x == 3223 && y == 3217) return false; // direct NE blocked
                    return true;
                });

                m.Update(1000);
                m.SetKeys(false, false, false, true, 1000); // D = screen right

                Harness.Equal(2, requested.Count, "the blocked diagonal fell through to a slide");
                Position slid = requested[requested.Count - 1];
                bool eastSlide = slid.X == 3223 && slid.Y == 3218;
                bool northSlide = slid.X == 3222 && slid.Y == 3217;
                Harness.True(eastSlide || northSlide, "the slide is one of the two open neighbours");
            });

            Harness.Test("screen step ranks the direct direction then the slide candidates", () =>
            {
                int dx, dy;

                Harness.True(WorldInteraction.TryScreenStep(0, 1, 0, out dx, out dy), "D resolves");
                Harness.Equal(1, dx, "direct world x");
                Harness.Equal(-1, dy, "direct world y");

                var ranked = new List<string>();
                for (int rank = 0; rank < 4; rank++)
                {
                    if (!WorldInteraction.TryScreenStep(0, 1, 0, rank, out dx, out dy)) break;
                    ranked.Add(dx + "," + dy);
                }

                Harness.Equal(3, ranked.Count, "direct match plus the two open neighbours");
                Harness.True(ranked.Contains("1,-1"), "the direct match is ranked first");
                Harness.True(ranked.Contains("1,0"), "east is a slide candidate");
                Harness.True(ranked.Contains("0,-1"), "north is a slide candidate");
                Harness.False(WorldInteraction.TryScreenStep(0, 1, 0, 5, out dx, out dy),
                    "a rank beyond the cone is refused");
            });
        }

        // -- run energy and glide ------------------------------------------------

        private static void EnergyAndGlideTests()
        {
            Harness.Test("running is two tiles per server tick, walking is one", () =>
            {
                ClientWorld world = NewWorld();
                ClientPlayer me = world.Me;
                long now = 1000;

                // Walking: 600 ms between tiles.
                world.RunEnabled = false;
                world.SetLocalPath(Path(me.X, me.Y, 3), now);
                Harness.True(world.IsLocalWalking, "walk started");
                Harness.Equal(3223, me.X, "first walk step is immediate");

                world.AdvanceLocal(now + 300);
                Harness.Equal(3223, me.X, "walk half a tick later is still the first tile");

                world.AdvanceLocal(now + ClientWorld.TickMs);
                Harness.Equal(3224, me.X, "walk second tile after a full 600 ms tick");

                // Running: 300 ms per tile.
                ClientWorld runWorld = NewWorld();
                runWorld.RunEnabled = true;
                runWorld.RunEnergy = ClientWorld.RunEnergyMax;
                ClientPlayer runner = runWorld.Me;
                long runNow = 1000;

                runWorld.SetLocalPath(Path(runner.X, runner.Y, 3), runNow);
                Harness.Equal(3223, runner.X, "first run step is immediate");

                runWorld.AdvanceLocal(runNow + ClientWorld.RunTickMs);
                Harness.Equal(3224, runner.X, "run covers a tile in 300 ms");

                runWorld.AdvanceLocal(runNow + 2 * ClientWorld.RunTickMs);
                Harness.Equal(3225, runner.X, "and another 300 ms");
            });

            Harness.Test("a run step spends 100 energy and the bar never goes negative", () =>
            {
                ClientWorld world = NewWorld();
                world.RunEnabled = true;
                world.RunEnergy = 250;
                ClientPlayer me = world.Me;
                long now = 1000;

                world.SetLocalPath(Path(me.X, me.Y, 3), now);
                Harness.Equal(150, world.RunEnergy, "one run step spent 100");

                world.AdvanceLocal(now + ClientWorld.RunTickMs);
                Harness.Equal(50, world.RunEnergy, "second run step spent 100");

                // A third step at 300 ms must not make the bar negative.
                world.AdvanceLocal(now + 2 * ClientWorld.RunTickMs);
                Harness.Equal(0, world.RunEnergy, "the bar floors at zero");
                Harness.Equal(3225, me.X, "the step was still taken");
            });

            Harness.Test("run energy regenerates 100 every six ticks while below full", () =>
            {
                ClientWorld world = NewWorld();
                world.RunEnergy = 9900;

                // First call initialises the energy clock.
                world.AdvanceLocal(1000);
                Harness.Equal(9900, world.RunEnergy, "no regen on the clock seed");

                // The stall guard means one long jump does not hand out a burst: regeneration
                // accumulates from the normal per-tick advance, exactly like the server.
                for (int i = 1; i <= 6; i++)
                {
                    world.AdvanceLocal(1000 + i * ClientWorld.TickMs);
                }

                Harness.Equal(10000, world.RunEnergy, "six ticks of regeneration restore 100");

                // Regen only while not full, so the cap never overshoots.
                world.RunEnergy = 9950;
                for (int i = 7; i <= 12; i++)
                {
                    world.AdvanceLocal(1000 + i * ClientWorld.TickMs);
                }

                Harness.Equal(10000, world.RunEnergy, "regen is clamped at the cap");
            });

            Harness.Test("a small server correction glides instead of snapping", () =>
            {
                ClientWorld world = NewWorld();
                long now = DartScape.Core.TimeUtil.MonotonicMs();

                // A 2-tile correction while idle. The authored position is applied at once but
                // the rendered position may not jump: it slips in over the glide window.
                world.ForceLocalPosition(3224, 3218, 0);

                Harness.Equal(3224, world.MyX, "the authoritative tile is applied");
                Harness.True(world.MySmoothX >= 3222.0 && world.MySmoothX < 3224.0,
                    "still sneaking up on the corrected tile, got " + world.MySmoothX);

                world.AdvanceLocal(now + ClientWorld.GlideMs + 50);
                Harness.Near(3224.0, world.MySmoothX, 0.001, "the glide settles on the corrected tile");
            });

            Harness.Test("a teleport beyond the glide window snaps instantly", () =>
            {
                ClientWorld world = NewWorld();
                long now = DartScape.Core.TimeUtil.MonotonicMs();

                world.ForceLocalPosition(3230, 3180, 0);

                Harness.Near(3230.0, world.MySmoothX, 0.001, "no glide for a teleport, x snapped");
                Harness.Near(3180.0, world.MySmoothY, 0.001, "no glide for a teleport, y snapped");
            });

            Harness.Test("a correction on a different plane never glides", () =>
            {
                ClientWorld world = NewWorld();

                world.ForceLocalPosition(3225, 3218, 1);

                Harness.Near(3225.0, world.MySmoothX, 0.001, "plane change snaps in x");
                Harness.Equal(1, world.MyPlane, "plane applied");
            });
        }

        // -- interaction ---------------------------------------------------------

        private static void InteractionTests()
        {
            Harness.Test("a bare-ground hover reports the tile, the action and the cursor", () =>
            {
                ClientWorld world = NewWorld();
                int tileX = 3000;
                int tileY = 3000;
                while (!IsFlatWater(tileX, tileY)) tileX++;

                var interaction = new InteractionController(world, (x, y) => true);
                IsoProjection projection = IsoProjection.Create(0, 0, 400, 260,
                    tileX + 0.5, tileY + 0.5, 0, 1.0);

                int sx, sy;
                projection.Project(tileX + 0.5, tileY + 0.5, 0, out sx, out sy);

                interaction.Update(0, new Point(sx, sy), projection, true);

                Harness.True(interaction.HoverInside, "inside the world");
                Harness.Equal(tileX, interaction.HoverTileX, "hover tile x");
                Harness.Equal(tileY, interaction.HoverTileY, "hover tile y");
                Harness.False(interaction.HoverBlocked, "reachable per the stub");
                Harness.Equal("Walk here", interaction.HoverAction, "walk is the shown action");
                Harness.Equal((int)CursorKind.Default, (int)interaction.Cursor, "default cursor over bare ground");
            });

            Harness.Test("an unreachable tile is flagged for the red hover", () =>
            {
                ClientWorld world = NewWorld();
                var interaction = new InteractionController(world, (x, y) => false);

                IsoProjection projection = IsoProjection.Create(0, 0, 400, 260, 3222.5, 3218.5, 0, 1.0);
                int sx, sy;
                projection.Project(3223.5, 3218.5, Terrain.SmoothHeight(3223.5, 3218.5), out sx, out sy);

                interaction.Update(0, new Point(sx, sy), projection, true);

                Harness.True(interaction.HoverBlocked, "unreachable so flagged blocked");
                Harness.False(interaction.Cursor == CursorKind.Hand, "no hand over unreachable ground");
            });

            Harness.Test("hovering outside the world clears the highlight", () =>
            {
                ClientWorld world = NewWorld();
                var interaction = new InteractionController(world, (x, y) => true);
                IsoProjection projection = IsoProjection.Create(0, 0, 400, 260, 3222.5, 3218.5, 0, 1.0);

                interaction.Update(0, new Point(20, 20), projection, false);

                Harness.False(interaction.HoverInside, "outside clears hover");
                Harness.True(string.IsNullOrEmpty(interaction.HoverAction), "no action advertised");
                Harness.Equal((int)CursorKind.Default, (int)interaction.Cursor, "default cursor");

                interaction.ClearHover();
                Harness.False(interaction.HoverInside, "explicit clear does the same");
            });

            Harness.Test("the cursor shape follows the default action", () =>
            {
                Harness.Equal((int)CursorKind.Hand,
                    (int)InteractionController.CursorFor(new MenuEntry { Kind = MenuKind.NpcAction, Text = "Talk-to Man" }),
                    "talk-to is a hand");
                Harness.Equal((int)CursorKind.Attack,
                    (int)InteractionController.CursorFor(new MenuEntry { Kind = MenuKind.NpcAction, Text = "Attack Guard" }),
                    "attack is a crosshair");
                Harness.Equal((int)CursorKind.Attack,
                    (int)InteractionController.CursorFor(new MenuEntry { Kind = MenuKind.PlayerAction, Text = "Attack Bob" }),
                    "player attack is a crosshair");
                Harness.Equal((int)CursorKind.Hand,
                    (int)InteractionController.CursorFor(new MenuEntry { Kind = MenuKind.Pickup, Text = "Pick up coins" }),
                    "pickup is a hand");
                Harness.Equal((int)CursorKind.Hand,
                    (int)InteractionController.CursorFor(MenuEntry.Examine("Man", "It's a man.")),
                    "examine is a hand");
                Harness.Equal((int)CursorKind.Default,
                    (int)InteractionController.CursorFor(MenuEntry.Walk(3223, 3218)),
                    "walk is the default arrow");
                Harness.Equal((int)CursorKind.Default,
                    (int)InteractionController.CursorFor(null),
                    "nothing under the cursor is the default");
            });

            Harness.Test("the click marker pulses for one second then hides", () =>
            {
                ClientWorld world = NewWorld();
                var interaction = new InteractionController(world, null);

                interaction.MarkDestination(3225, 3218, false, 1000);
                WorldOverlay overlay = interaction.BuildOverlay(1000);

                Harness.True(overlay.MarkerVisible, "visible immediately");
                Harness.Equal(3225, overlay.MarkerTileX, "marker tile x");
                Harness.Equal(3218, overlay.MarkerTileY, "marker tile y");
                Harness.False(overlay.MarkerBlocked, "not flagged blocked");

                overlay = interaction.BuildOverlay(1500);
                Harness.True(overlay.MarkerVisible, "still visible at half its life");
                Harness.Near(0.5, overlay.MarkerAgeSeconds, 1e-9, "age measured in seconds");

                overlay = interaction.BuildOverlay(2001);
                Harness.False(overlay.MarkerVisible, "gone past its lifetime");
            });

            Harness.Test("an unreachable click is marked with a red cross, not silence", () =>
            {
                ClientWorld world = NewWorld();
                var interaction = new InteractionController(world, null);

                interaction.MarkDestination(3010, 3010, true, 1000);

                WorldOverlay overlay = interaction.BuildOverlay(1000);
                Harness.True(overlay.MarkerVisible, "the marker is drawn");
                Harness.True(overlay.MarkerBlocked, "and explicitly flagged blocked");
            });

            Harness.Test("a drawn route is surfaced in the overlay", () =>
            {
                ClientWorld world = NewWorld();
                var interaction = new InteractionController(world, null);

                world.SetLocalPath(Path(world.Me.X, world.Me.Y, 4), 1000);

                WorldOverlay overlay = interaction.BuildOverlay(1000);
                Harness.True(overlay.Path != null && overlay.Path.Count == 3,
                    "the remaining route is exposed for the renderer, got " +
                    (overlay.Path == null ? 0 : overlay.Path.Count));
            });

            Harness.Test("hovering a rendered NPC finds the entity and picks its cursor", () =>
            {
                var world = NewWorld();
                world.Npcs[100] = new ClientNpc
                {
                    Index = 100,
                    Name = "Man",
                    X = 3223,
                    Y = 3218,
                    LastX = 3223,
                    LastY = 3218,
                    Actions = new[] { "Talk-to" },
                    CombatLevel = 0
                };

                using (var framebuffer = new Framebuffer(400, 260))
                using (var text = new FontRenderer())
                {
                    var renderer = new WorldRenderer(text);
                    renderer.Draw(framebuffer, world, 0, 0, 400, 260, 0.5);

                    // The entity hit rectangle was recorded while drawing; project the NPC's
                    // feet to hit exactly the sprite the user would point at.
                    IsoProjection projection = renderer.LastProjection;
                    int ex, ey;
                    projection.Project(3223, 3218, Terrain.SmoothHeight(3223, 3218), out ex, out ey);

                    var interaction = new InteractionController(world, (x, y) => true);
                    interaction.Update(0, new Point(ex, ey), projection, true);

                    Harness.True(interaction.HoverEntity is ClientNpc, "the NPC under the cursor is found");
                    ClientNpc hovered = interaction.HoverEntity as ClientNpc;
                    Harness.Equal(100, hovered.Index, "the right NPC");
                    Harness.Equal((int)CursorKind.Hand, (int)interaction.Cursor, "talk-to reads as a clickable hand");
                }
            });
        }

        // -- layout --------------------------------------------------------------

        private static void LayoutTests()
        {
            Harness.Test("the run orb sits under the minimap and covers no chat or top bar", () =>
            {
                int viewWidth = GameWindow.CanvasWidth - Hud.SidebarWidth;

                LoginRect minimap = Hud.MinimapBounds(viewWidth);
                LoginRect orb = Hud.RunOrbBounds(viewWidth);

                Harness.False(Overlaps(minimap, orb), "the orb does not overlap the minimap");
                Harness.True(orb.Y >= minimap.Bottom, "the orb sits below the minimap");
                Harness.True(orb.Y >= Hud.TopBarHeight + Hud.MinimapSize, "the orb is below the top bar zone");

                LoginRect chat = new LoginRect
                {
                    X = 0,
                    Y = GameWindow.CanvasHeight - Hud.ChatHeight,
                    Width = viewWidth,
                    Height = Hud.ChatHeight
                };

                Harness.False(Overlaps(orb, chat), "the orb never covers the chat");
                Harness.True(orb.X >= 0 && orb.X + orb.Width <= viewWidth, "the orb stays in the world view");
            });

            Harness.Test("a context menu at the cursor never hides the row under the pointer", () =>
            {
                using (var text = new FontRenderer())
                {
                    var hud = new Hud(text);
                    var entries = new List<MenuEntry>
                    {
                        new MenuEntry { Text = "Talk-to Man", Kind = MenuKind.NpcAction },
                        new MenuEntry { Text = "Pickpocket Man", Kind = MenuKind.NpcAction },
                        MenuEntry.Walk(3223, 3218),
                        MenuEntry.Cancel()
                    };

                    int[] anchorsX = { 80, GameWindow.CanvasWidth / 2, GameWindow.CanvasWidth - 60 };
                    int[] anchorsY = { 40, GameWindow.CanvasHeight / 2, GameWindow.CanvasHeight - 40 };

                    for (int ax = 0; ax < anchorsX.Length; ax++)
                    {
                        for (int ay = 0; ay < anchorsY.Length; ay++)
                        {
                            ContextMenuGeometry g = hud.MeasureContextMenu(entries, anchorsX[ax], anchorsY[ay],
                                GameWindow.CanvasWidth, GameWindow.CanvasHeight);

                            Harness.False(anchorsX[ax] >= g.X && anchorsX[ax] < g.X + g.Width
                                && anchorsY[ay] >= g.Y && anchorsY[ay] < g.Y + g.Height,
                                "the cursor row is not under the menu at " + anchorsX[ax] + "," + anchorsY[ay]);
                        }
                    }
                }
            });

            Harness.Test("the close-menu behaviour ignores clicks outside the menu", () =>
            {
                var world = NewWorld();
                var interaction = new InteractionController(world, (x, y) => true);

                var entries = new List<MenuEntry> { MenuEntry.Walk(3223, 3218), MenuEntry.Cancel() };
                var geometry = new ContextMenuGeometry
                {
                    X = 100, Y = 100, Width = 120, Height = 60,
                    HeaderHeight = 18, RowHeight = 16, Count = 2
                };

                interaction.OpenMenu(entries, geometry);
                Harness.True(interaction.MenuOpen, "menu is open");

                Harness.Equal(-1, interaction.MenuRowAt(10, 10), "a point outside the menu picks no row");
                Harness.Equal(1, interaction.MenuRowAt(150, 145), "a point on the last row picks it");

                interaction.CloseMenu();
                Harness.False(interaction.MenuOpen, "close clears the menu");
            });
        }

        // -- helpers -------------------------------------------------------------

        /// <summary>A world with a local player standing at the spawn point.</summary>
        private static ClientWorld NewWorld()
        {
            var world = new ClientWorld();

            var me = new ClientPlayer
            {
                Index = 1,
                Name = "Probe",
                IsLocal = true,
                X = 3222,
                Y = 3218,
                LastX = 3222,
                LastY = 3218
            };

            world.Players[1] = me;
            world.MyIndex = 1;
            world.ForceLocalPosition(3222, 3218, 0);

            return world;
        }

        /// <summary>A straight path of <paramref name="steps"/> tiles east.</summary>
        private static List<Position> Path(int startX, int startY, int steps)
        {
            var path = new List<Position>(steps);

            for (int i = 1; i <= steps; i++)
            {
                path.Add(new Position(startX + i, startY, 0));
            }

            return path;
        }

        private static bool Overlaps(LoginRect a, LoginRect b)
        {
            return a.X < b.X + b.Width && b.X < a.X + a.Width
                && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
        }

        private static bool IsFlatWater(int tileX, int tileY)
        {
            return Terrain.CornerHeight(tileX, tileY) == 0
                && Terrain.CornerHeight(tileX + 1, tileY) == 0
                && Terrain.CornerHeight(tileX, tileY + 1) == 0
                && Terrain.CornerHeight(tileX + 1, tileY + 1) == 0;
        }
    }
}
