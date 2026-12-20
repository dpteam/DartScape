using System;
using System.Collections.Generic;
using DartScape.Client.Controls;
using DartScape.Game;

namespace DartScape.Client.Rendering
{
    /// <summary>
    /// Draws the world as an isometric heightfield: tiles built from four corner heights,
    /// split into triangles and shaded by slope, with props and entities sorted back to
    /// front.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each tile is drawn from its four corners, not from a single height. That is what makes
    /// hills roll: a corner is shared between four tiles, so the ground is continuous and a
    /// slope is a real ramp rather than a staircase.
    /// </para>
    /// <para>
    /// Drawing order is the whole trick. Tiles are walked by increasing (viewX + viewY),
    /// which is exactly back to front for an isometric camera, and within a row from left to
    /// right. Entities are collected during the tile pass and drawn with the tile they stand
    /// on, so a character behind a hill is occluded by it.
    /// </para>
    /// </remarks>
    public sealed class WorldRenderer
    {
        private readonly FontRenderer _text;

        /// <summary>The projection used by the frame that was drawn last.</summary>
        /// <remarks>
        /// Clicks and hover use this exact projection instead of rebuilding the camera maths
        /// in the input code. Two copies of the formula is how a click ends up one tile off
        /// from the sprite it was aimed at after a rotation or zoom change.
        /// </remarks>
        public IsoProjection LastProjection { get; private set; }

        private readonly List<VisibleTile> _visible = new List<VisibleTile>(1024);
        private static readonly Comparison<VisibleTile> TileOrder = CompareTiles;

        /// <summary>Last screen-facing of the local player, kept for near-vertical steps.</summary>
        private int _localFacing = 1;

        public WorldRenderer(FontRenderer text)
        {
            _text = text;
            LastProjection = IsoProjection.Create(0, 0, 1, 1, 0, 0, 0, 1);
        }

        /// <summary>Draws the scene.</summary>
        public void Draw(Framebuffer target, ClientWorld world, int viewX, int viewY, int viewWidth, int viewHeight,
            double interpolation)
        {
            Draw(target, world, viewX, viewY, viewWidth, viewHeight, interpolation, null);
        }

        /// <summary>Draws the scene with hover, click marker and path feedback on top.</summary>
        public void Draw(Framebuffer target, ClientWorld world, int viewX, int viewY, int viewWidth, int viewHeight,
            double interpolation, WorldOverlay overlay)
        {
            if (target == null || world == null) return;

            // The hit rectangles describe this frame, so they are reset before drawing.
            world.BeginHitTest();

            target.SetClip(viewX, viewY, viewWidth, viewHeight);

            // Sky. Only visible above the horizon where no terrain covers it.
            target.FillRect(viewX, viewY, viewWidth, viewHeight, Framebuffer.Rgb(30, 44, 64));

            // The camera follows the SMOOTH position, not the tile: snapping it to whole tiles
            // makes the entire world lurch once per tick even when the player is drawn smoothly.
            // Its height comes from the same projection builder so the view never tilts when
            // the camera turns: the player stays in the centre of the screen at any angle.
            // When a camera controller is driving it, its focus also carries the look-ahead.
            double cameraX = world.CameraFollow ? world.CameraX : world.MySmoothX;
            double cameraY = world.CameraFollow ? world.CameraY : world.MySmoothY;
            double scale = world.CameraZoom > 0 ? world.CameraZoom : 1.0;

            IsoProjection projection = IsoProjection.Create(viewX, viewY, viewWidth, viewHeight,
                cameraX, cameraY, world.CameraAngle, scale);
            LastProjection = projection;

            List<EntityDrawable> entities = CollectEntities(world, interpolation, projection.Angle);

            // --- candidate tiles -------------------------------------------------
            // With a continuous camera angle the view-space grid is no longer aligned with
            // world tiles, so the old diagonal walk cannot be used. Instead every world tile
            // in a square around the camera is projected and culled against the viewport, then
            // sorted back-to-front by view depth. The radius is the exact worst-case extent
            // of the visible half-extents under rotation, plus a margin for terrain that rises
            // from below the bottom edge into view.
            double halfWidthPx = IsoProjection.HalfWidth * scale;
            double halfHeightPx = IsoProjection.HalfHeight * scale;
            double aMax = (viewWidth / 2.0 + 2) / halfWidthPx;
            double bMax = (viewHeight / 2.0 + 2) / halfHeightPx;
            double diag = Math.Sqrt((aMax * aMax + bMax * bMax) * 0.5);
            int radius = (int)Math.Ceiling(diag) + 12;

            int camTileX = (int)Math.Floor(cameraX);
            int camTileY = (int)Math.Floor(cameraY);
            int viewRight = viewX + viewWidth;
            int viewBottom = viewY + viewHeight;

            _visible.Clear();

            for (int ty = camTileY - radius; ty <= camTileY + radius; ty++)
            {
                for (int tx = camTileX - radius; tx <= camTileX + radius; tx++)
                {
                    double h00 = Terrain.CornerHeight(tx, ty);
                    double h10 = Terrain.CornerHeight(tx + 1, ty);
                    double h01 = Terrain.CornerHeight(tx, ty + 1);
                    double h11 = Terrain.CornerHeight(tx + 1, ty + 1);

                    int x00, y00, x10, y10, x01, y01, x11, y11;
                    projection.Project(tx, ty, h00, out x00, out y00);
                    projection.Project(tx + 1, ty, h10, out x10, out y10);
                    projection.Project(tx, ty + 1, h01, out x01, out y01);
                    projection.Project(tx + 1, ty + 1, h11, out x11, out y11);

                    int minX = Math.Min(Math.Min(x00, x10), Math.Min(x01, x11));
                    int maxX = Math.Max(Math.Max(x00, x10), Math.Max(x01, x11));
                    int minY = Math.Min(Math.Min(y00, y10), Math.Min(y01, y11));
                    int maxY = Math.Max(Math.Max(y00, y10), Math.Max(y01, y11));

                    if (maxX < viewX || minX > viewRight) continue;
                    if (maxY < viewY || minY > viewBottom) continue;

                    double vx, vy;
                    projection.ToView(tx, ty, out vx, out vy);

                    _visible.Add(new VisibleTile
                    {
                        X = tx,
                        Y = ty,
                        Depth = (vx - projection.CameraX) + (vy - projection.CameraY),
                        X00 = x00, Y00 = y00, X10 = x10, Y10 = y10,
                        X01 = x01, Y01 = y01, X11 = x11, Y11 = y11
                    });
                }
            }

            _visible.Sort(TileOrder);

            // --- terrain pass, back to front ---------------------------------
            for (int i = 0; i < _visible.Count; i++)
            {
                DrawTile(target, world, projection, _visible[i], entities);
            }

            // Hover, click marker and route dots sit on top of the terrain and entities:
            // they are interface feedback, not part of the scene, so nothing may occlude them.
            if (overlay != null)
            {
                DrawOverlay(target, world, projection, overlay);
            }

            target.ResetClip();
        }

        private static int CompareTiles(VisibleTile a, VisibleTile b)
        {
            int c = a.Depth.CompareTo(b.Depth);
            if (c != 0) return c;

            // Tiles on the same view diagonal never overlap on screen, so any stable order is
            // visually identical; comparing coordinates keeps the sort deterministic.
            c = a.X.CompareTo(b.X);
            if (c != 0) return c;
            return a.Y.CompareTo(b.Y);
        }

        /// <summary>A candidate tile with its already-projected corners.</summary>
        private struct VisibleTile
        {
            public int X, Y;
            public double Depth;
            public int X00, Y00, X10, Y10, X01, Y01, X11, Y11;
        }

        /// <summary>Collects players and NPCs with their interpolated world position and pose.</summary>
        private List<EntityDrawable> CollectEntities(ClientWorld world, double localInterpolation, double angle)
        {
            var list = new List<EntityDrawable>(48);
            long now = DartScape.Core.TimeUtil.MonotonicMs();
            double clockSeconds = now / 1000.0;

            for (int i = 0; i < world.Npcs.Length; i++)
            {
                ClientNpc npc = world.Npcs[i];
                if (npc == null || npc.Plane != world.MyPlane) continue;

                // Each entity interpolates against its own last move, not the local tick.
                // Interpolating a remote entity with our tick phase makes it slide backwards
                // whenever the two phases disagree, which is the jitter that was visible.
                double f = ClientWorld.EntityInterpolation(npc.MoveStartedMs, now);
                bool moving = f < 1.0 && (npc.LastX != npc.X || npc.LastY != npc.Y);

                // NPCs have no cache-side facing of their own; the screen direction of the
                // step is the best signal available and it is flipped only past the dead band.
                if (npc.LastX != npc.X || npc.LastY != npc.Y)
                {
                    npc.VisualFacing = FacingFor(npc.X - npc.LastX, npc.Y - npc.LastY, angle, npc.VisualFacing);
                }

                list.Add(new EntityDrawable
                {
                    Npc = npc,
                    WorldX = npc.LastX + (npc.X - npc.LastX) * f,
                    WorldY = npc.LastY + (npc.Y - npc.LastY) * f,
                    Pose = PlayerAnimator.Compute(f, moving, false, clockSeconds, npc.VisualFacing)
                });
            }

            for (int i = 0; i < world.Players.Length; i++)
            {
                ClientPlayer player = world.Players[i];
                if (player == null || player.Plane != world.MyPlane) continue;

                // The local player uses the tick fraction supplied by the caller, because its
                // steps are driven locally and that fraction is in phase with them.
                bool local = player.IsLocal;
                double f = local
                    ? localInterpolation
                    : ClientWorld.EntityInterpolation(player.MoveStartedMs, now);

                bool moving;
                bool running;
                int facing;

                if (local)
                {
                    moving = world.IsLocalWalking;
                    running = moving && world.RunEnabled && world.RunEnergy > 0;

                    if (moving && (player.X != player.LastX || player.Y != player.LastY))
                    {
                        _localFacing = FacingFor(player.X - player.LastX, player.Y - player.LastY, angle, _localFacing);
                    }
                    else if (!moving && world.FaceTargetX != int.MinValue)
                    {
                        // A click that started an interaction turns the character towards what
                        // it clicked, without walking off the tile it is standing on.
                        int tx = world.FaceTargetX - player.X;
                        int ty = world.FaceTargetY - player.Y;

                        if (tx != 0 || ty != 0)
                        {
                            _localFacing = FacingFor(tx, ty, angle, _localFacing);
                        }
                    }

                    facing = _localFacing;
                }
                else
                {
                    moving = f < 1.0 && (player.LastX != player.X || player.LastY != player.Y);

                    if (player.LastX != player.X || player.LastY != player.Y)
                    {
                        player.VisualFacing = FacingFor(player.X - player.LastX, player.Y - player.LastY, angle, player.VisualFacing);
                    }

                    running = false;
                    facing = player.VisualFacing;
                }

                list.Add(new EntityDrawable
                {
                    Player = player,
                    WorldX = player.LastX + (player.X - player.LastX) * f,
                    WorldY = player.LastY + (player.Y - player.LastY) * f,
                    Pose = PlayerAnimator.Compute(f, moving, running, clockSeconds, facing)
                });
            }

            return list;
        }

        /// <summary>Screen-space facing of a world step at the current camera angle.</summary>
        private static int FacingFor(int worldDx, int worldDy, double angle, int previous)
        {
            double vx, vy;
            IsoProjection.Rotate(worldDx, worldDy, angle, out vx, out vy);

            // On-screen horizontal component: the isometric x axis leans by (vx - vy).
            return PlayerAnimator.ChooseFacing(vx - vy, previous);
        }

        private void DrawTile(Framebuffer target, ClientWorld world, IsoProjection projection,
            VisibleTile tile, List<EntityDrawable> entities)
        {
            int tileX = tile.X;
            int tileY = tile.Y;

            bool water = Terrain.IsWater(tileX, tileY);

            // Corner heights are recomputed here rather than carried in VisibleTile: the struct
            // stays small, and the lookup is a cache hit in the terrain height grid.
            double h00 = Terrain.CornerHeight(tileX, tileY);
            double h10 = Terrain.CornerHeight(tileX + 1, tileY);
            double h01 = Terrain.CornerHeight(tileX, tileY + 1);
            double h11 = Terrain.CornerHeight(tileX + 1, tileY + 1);

            int x00 = tile.X00, y00 = tile.Y00;
            int x10 = tile.X10, y10 = tile.Y10;
            int x01 = tile.X01, y01 = tile.Y01;
            int x11 = tile.X11, y11 = tile.Y11;

            double scale = projection.Scale > 0 ? projection.Scale : 1.0;

            int baseColour = Terrain.ColourAt(tileX, tileY);

            // Two triangles, each flat-shaded from its own slope. The split runs along the
            // diagonal that keeps the facet edges pointing the way the light does.
            int colourA = Terrain.Shade(baseColour, SlopeLight(h00, h10, h11));
            int colourB = Terrain.Shade(baseColour, SlopeLight(h00, h11, h01));

            target.FillTriangle(x00, y00, x10, y10, x11, y11, colourA);
            target.FillTriangle(x00, y00, x11, y11, x01, y01, colourB);

            // A thin darker line along the two far edges separates tiles without drawing a
            // visible grid. Water gets none: the sea reads better as one plane.
            if (!water)
            {
                int edge = Terrain.Shade(baseColour, -0.18);
                DrawLine(target, x00, y00, x10, y10, edge);
                DrawLine(target, x00, y00, x01, y01, edge);
            }

            int centreX = (x00 + x11) / 2;
            int centreY = (y00 + y11) / 2;

            // --- cliffs --------------------------------------------------------
            // A tile whose neighbour is lower has a visible vertical face between them. Without
            // it the gap shows the sky through the terrain, which reads as a hole in the world
            // rather than a cliff — and Lumbridge is built almost entirely on one.
            //
            // The face is drawn from this tile's edge down to the neighbour's height, and it is
            // drawn before the scenery so a tree at the bottom of a cliff is not covered.
            DrawCliffFaces(target, projection, tileX, tileY,
                x00, y00, x10, y10, x01, y01, x11, y11);

            // --- scenery -------------------------------------------------------
            // Drawn before the entities so a player standing in a doorway is not hidden by the
            // wall behind them.
            PropInfo prop;
            if (Terrain.TryGetProp(tileX, tileY, out prop))
            {
                if (prop.Kind == PropKind.Wall || (prop.Walls != null && prop.Walls.Count > 0))
                {
                    DrawWall(target, prop, tileX, tileY, x00, y00, x10, y10, x01, y01, x11, y11, scale);
                }

                switch (prop.Kind)
                {
                    case PropKind.Tree:
                        DrawTree(target, centreX, centreY, tileX, tileY, scale);
                        break;

                    case PropKind.Rock:
                        DrawBoulder(target, centreX, centreY, tileX, tileY, scale);
                        break;
                }
            }

            // --- ground items --------------------------------------------------
            DrawGroundItems(target, world, tileX, tileY, centreX, centreY, scale);

            // --- entities standing on this tile --------------------------------
            for (int i = 0; i < entities.Count; i++)
            {
                EntityDrawable entity = entities[i];

                if ((int)Math.Round(entity.WorldX) != tileX) continue;
                if ((int)Math.Round(entity.WorldY) != tileY) continue;

                int ex, ey;

                // The height is sampled at the entity's fractional position, not at the tile it
                // is standing on. A whole-tile height makes the sprite hop a height unit the
                // moment it crosses a tile boundary on a slope, which is very visible.
                projection.Project(entity.WorldX, entity.WorldY,
                    Terrain.SmoothHeight(entity.WorldX, entity.WorldY), out ex, out ey);

                if (entity.Player != null) DrawPlayer(target, entity.Player, ex, ey, scale, entity.Pose);
                else DrawNpc(target, entity.Npc, ex, ey, scale, entity.Pose);

                // Record where it landed, so a click can hit the sprite rather than the tile
                // under it. The sprite stands up from the tile, so on a slope its head is many
                // pixels above the tile it belongs to and a tile-based test misses. The box
                // scales with the sprite, otherwise hit-testing drifts off at non-default zoom.
                int spriteWidth = (int)Math.Round(22 * scale);
                int spriteHeight = (int)Math.Round(52 * scale);
                int spriteFoot = (int)Math.Round(6 * scale);

                world.AddHit(new ClientWorld.EntityHit
                {
                    Npc = entity.Npc,
                    Player = entity.Player,
                    X = ex - spriteWidth / 2,
                    Y = ey - spriteHeight,
                    Width = spriteWidth,
                    Height = spriteHeight + spriteFoot
                });
            }
        }

        /// <summary>
        /// Draws the vertical faces where a tile drops to a lower neighbour.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Four edges are tested independently because a tile can be a cliff on one side and
        /// flush on another — a terrace, which is common on the Lumbridge ridge. Each face is a
        /// quad from this tile's edge down to the neighbour's height at the same corners.
        /// </para>
        /// <para>
        /// The faces are shaded darker than the top: they are vertical, so they catch less of
        /// the light. That contrast is what makes the terrain read as solid instead of painted.
        /// </para>
        /// </remarks>
        private void DrawCliffFaces(Framebuffer target, IsoProjection projection,
            int tileX, int tileY,
            int x00, int y00, int x10, int y10, int x01, int y01, int x11, int y11)
        {
            // Water has no cliffs of its own. The sea bed is not drawn, so a drop between two
            // water tiles is invisible — but a drop *out* of water would be a wall of blue,
            // which is exactly the underwater canyon that used to appear in every river.
            if (Terrain.IsWater(tileX, tileY)) return;

            int floorColour = Terrain.ColourAt(tileX, tileY);

            // West edge (x-1), south edge (y-1), east edge (x+1), north edge (y+1). The bottom
            // of each face is projected from the two shared corners at the neighbour's height,
            // which stays correct for any camera angle and zoom.
            int bax, bay, bbx, bby;

            projection.Project(tileX, tileY, Terrain.CornerHeight(tileX - 1, tileY), out bax, out bay);
            projection.Project(tileX, tileY + 1, Terrain.CornerHeight(tileX - 1, tileY), out bbx, out bby);
            DrawCliffFace(target, floorColour, x00, y00, x01, y01, bax, bay, bbx, bby, -0.20);

            projection.Project(tileX, tileY, Terrain.CornerHeight(tileX, tileY - 1), out bax, out bay);
            projection.Project(tileX + 1, tileY, Terrain.CornerHeight(tileX, tileY - 1), out bbx, out bby);
            DrawCliffFace(target, floorColour, x00, y00, x10, y10, bax, bay, bbx, bby, -0.30);

            projection.Project(tileX + 1, tileY, Terrain.CornerHeight(tileX + 1, tileY), out bax, out bay);
            projection.Project(tileX + 1, tileY + 1, Terrain.CornerHeight(tileX + 1, tileY), out bbx, out bby);
            DrawCliffFace(target, floorColour, x10, y10, x11, y11, bax, bay, bbx, bby, -0.16);

            projection.Project(tileX, tileY + 1, Terrain.CornerHeight(tileX, tileY + 1), out bax, out bay);
            projection.Project(tileX + 1, tileY + 1, Terrain.CornerHeight(tileX, tileY + 1), out bbx, out bby);
            DrawCliffFace(target, floorColour, x01, y01, x11, y11, bax, bay, bbx, bby, -0.26);
        }

        /// <summary>
        /// Draws one cliff face, if the neighbour really is lower.
        /// </summary>
        private void DrawCliffFace(Framebuffer target, int floorColour,
            int ax, int ay, int bx, int by,
            int bottomAX, int bottomAY, int bottomBX, int bottomBY, double shade)
        {
            // Nothing to draw when the neighbour is level with us or higher: its own face
            // handles the drop, and drawing here would double-shade the seam.
            if (bottomAY <= ay && bottomBY <= by) return;

            int colour = Terrain.CliffColour(floorColour, shade);

            target.FillQuad(ax, ay, bx, by, bottomBX, bottomBY, bottomAX, bottomAY, colour);

            // A darker line along the bottom edge separates the cliff from whatever is below
            // it. Without it two cliffs meeting at the same height merge into one shape.
            DrawLine(target, ax, bottomAY, bx, bottomBY, Terrain.Shade(colour, -0.30));
        }

        /// <summary>
        /// Draws a wall standing on one edge of a tile.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Walls are not billboards: they sit on a tile edge and have to be projected as a quad
        /// between two corners, otherwise they drift off the tile as the camera rotates. The
        /// face is picked by the object's rotation, which is the same value the collision map
        /// uses, so a wall you can see is a wall you cannot walk through.
        /// </para>
        /// <para>
        /// Until real object models are loaded this is a plain slab. The colour and outline are
        /// doing all the work of making it read as masonry rather than as a blank panel: a
        /// flat light fill with no edge is indistinguishable from a hole in the screen.
        /// </para>
        /// </remarks>
        private void DrawWall(Framebuffer target, PropInfo prop, int tileX, int tileY,
            int x00, int y00, int x10, int y10, int x01, int y01, int x11, int y11, double scale)
        {
            // A wall standing in water is not a wall: it is a fence along a bank whose tile
            // happens to be water, or a bridge pier. Drawing it as masonry puts a grey slab in
            // the middle of the river, which is far worse than omitting it.
            if (Terrain.IsWater(tileX, tileY)) return;

            if (prop.Walls != null && prop.Walls.Count > 0)
            {
                for (int i = 0; i < prop.Walls.Count; i++)
                {
                    DrawWallPiece(target, prop.Walls[i], x00, y00, x10, y10, x01, y01, x11, y11, scale);
                }

                return;
            }

            // Fallback for a PropInfo built by hand without the Walls list.
            DrawWallPiece(target,
                new WallPiece { Type = prop.ObjectType, Rotation = prop.Rotation, Solid = true },
                x00, y00, x10, y10, x01, y01, x11, y11, scale);
        }

        /// <summary>
        /// Draws one wall object according to its config type and face.
        /// </summary>
        /// <remarks>
        /// The edge table lives in <see cref="WallGeometry"/> and mirrors
        /// <c>CollisionMap.MarkWall</c>: type 0 is one tile edge, type 2 is two adjacent
        /// edges, and types 1 and 3 are a diagonal across the tile. This is what keeps a
        /// drawn wall on the same edge the player cannot walk through.
        /// </remarks>
        private void DrawWallPiece(Framebuffer target, WallPiece piece,
            int x00, int y00, int x10, int y10, int x01, int y01, int x11, int y11, double scale)
        {
            int rotation = piece.Rotation & 3;

            switch (piece.Type)
            {
                case 0:
                    DrawWallEdge(target, WallGeometry.StraightWallEdge(rotation), rotation,
                        x00, y00, x10, y10, x01, y01, x11, y11, scale);
                    break;

                case 2:
                {
                    WallEdge first, second;
                    WallGeometry.DoubleWallEdges(rotation, out first, out second);

                    DrawWallEdge(target, first, rotation,
                        x00, y00, x10, y10, x01, y01, x11, y11, scale);
                    DrawWallEdge(target, second, (rotation + 1) & 3,
                        x00, y00, x10, y10, x01, y01, x11, y11, scale);
                    break;
                }

                case 1:
                case 3:
                    DrawDiagonalWall(target, WallGeometry.DiagonalWallEdge(rotation), rotation,
                        x00, y00, x10, y10, x01, y01, x11, y11, scale);
                    break;
            }
        }

        private void DrawWallEdge(Framebuffer target, WallEdge edge, int edgeRotation,
            int x00, int y00, int x10, int y10, int x01, int y01, int x11, int y11, double scale)
        {
            int ax, ay, bx, by;
            CornerScreen(edge.A, x00, y00, x10, y10, x01, y01, x11, y11, out ax, out ay);
            CornerScreen(edge.B, x00, y00, x10, y10, x01, y01, x11, y11, out bx, out by);

            // Face lighting keyed to the world edge rather than the object rotation: the
            // south edge catches the light, the north edge is in shadow and the side edges
            // sit between. A corner therefore keeps the same contrast at any camera angle.
            double shade = edgeRotation == 3 ? 0.02 : edgeRotation == 1 ? -0.18 : -0.08;

            DrawWallQuad(target, ax, ay, bx, by, shade, scale);
        }

        private void DrawDiagonalWall(Framebuffer target, WallEdge edge, int rotation,
            int x00, int y00, int x10, int y10, int x01, int y01, int x11, int y11, double scale)
        {
            int ax, ay, bx, by;
            CornerScreen(edge.A, x00, y00, x10, y10, x01, y01, x11, y11, out ax, out ay);
            CornerScreen(edge.B, x00, y00, x10, y10, x01, y01, x11, y11, out bx, out by);

            double shade = (rotation & 1) == 0 ? -0.04 : -0.14;

            DrawWallQuad(target, ax, ay, bx, by, shade, scale);
        }

        private void DrawWallQuad(Framebuffer target, int ax, int ay, int bx, int by, double shade, double scale)
        {
            // Wall height in pixels. Low on purpose: without object models a tall slab reads as
            // a floating panel rather than masonry, and it hides the floor behind it.
            int wallPixels = Math.Max(2, (int)Math.Round(18 * scale));

            int colour = Terrain.Shade(0x7E7466, shade);
            int cap = Terrain.Shade(colour, 0.14);
            int dark = Terrain.Shade(colour, -0.30);

            // Face.
            target.FillQuad(ax, ay, bx, by, bx, by - wallPixels, ax, ay - wallPixels, colour);

            // Top face, inset by a couple of pixels so the wall reads as having thickness. A
            // wall drawn as a single flat quad looks like a beam no matter how it is coloured.
            int thickness = Math.Max(1, (int)Math.Round(3 * scale));

            target.FillQuad(ax, ay - wallPixels, bx, by - wallPixels,
                bx, by - wallPixels - thickness, ax, ay - wallPixels - thickness, cap);

            // Base and end seams. The base grounds the wall; the seams stop two segments
            // reading as one long slab.
            DrawLine(target, ax, ay, bx, by, dark);
            DrawLine(target, ax, ay, ax, ay - wallPixels, dark);
            DrawLine(target, bx, by, bx, by - wallPixels, dark);
        }

        /// <summary>Projects a <see cref="WallGeometry"/> corner index to the tile's screen corners.</summary>
        private static void CornerScreen(int corner, int x00, int y00, int x10, int y10,
            int x01, int y01, int x11, int y11, out int x, out int y)
        {
            switch (corner)
            {
                case WallGeometry.SouthWest: x = x00; y = y00; break;
                case WallGeometry.SouthEast: x = x10; y = y10; break;
                case WallGeometry.NorthWest: x = x01; y = y01; break;
                default: x = x11; y = y11; break;
            }
        }

        /// <summary>
        /// Lighting term for one triangle, from the elevation of its three corners.
        /// </summary>
        private static double SlopeLight(double h0, double h1, double h2)
        {
            // Gradient across the triangle in tile space. The two edges share corner 0.
            double dh1 = h1 - h0;
            double dh2 = h2 - h0;

            // Gentle, and asymmetric on purpose: a face turned away from the light is shaded,
            // but nothing is ever brightened past the floor's own colour. The cache's colours
            // are already the "lit" values — the original rebuilds them through an HSL palette
            // at 96/128 lightness rather than adding light — so brightening here washes the
            // dark surfaces out to grey and leaves the walls looking like blank panels.
            double light = -(dh1 * 0.030) - (dh2 * 0.042);

            if (light > 0.02) light = 0.02;
            if (light < -0.20) light = -0.20;

            return light;
        }

        /// <summary>Draws a one-pixel line, used for tile edges and wall feet.</summary>
        private static void DrawLine(Framebuffer target, int x0, int y0, int x1, int y1, int argb)
        {
            int dx = Math.Abs(x1 - x0);
            int dy = Math.Abs(y1 - y0);
            int sx = x0 < x1 ? 1 : -1;
            int sy = y0 < y1 ? 1 : -1;
            int err = dx - dy;

            while (true)
            {
                target.FillSpan(x0, x0 + 1, y0, argb);

                if (x0 == x1 && y0 == y1) break;

                int e2 = err * 2;
                if (e2 > -dy) { err -= dy; x0 += sx; }
                if (e2 < dx) { err += dx; y0 += sy; }
            }
        }

        private void DrawGroundItems(Framebuffer target, ClientWorld world,
            int tileX, int tileY, int cx, int cy, double scale)
        {
            for (int i = 0; i < world.GroundItems.Count; i++)
            {
                ClientGroundItem item = world.GroundItems[i];
                if (item.X != tileX || item.Y != tileY || item.Plane != world.MyPlane) continue;

                target.FillDiamond(cx, cy + Scaled(2, scale), Scaled(6, scale), Scaled(3, scale),
                    Framebuffer.Argb(100, 0, 0, 0));
                target.FillDiamond(cx, cy - Scaled(3, scale), Scaled(5, scale), Scaled(4, scale),
                    Framebuffer.Rgb(234, 198, 98));

                if (item.Amount > 1)
                {
                    _text.Draw(target, item.Amount.ToString(), cx + Scaled(7, scale), cy - Scaled(16, scale),
                        unchecked((int)0xFFFFFF00), FontRenderer.Size.Small);
                }
            }
        }

        private static int Scaled(int pixels, double scale)
        {
            return (int)Math.Round(pixels * scale);
        }

        /// <summary>
        /// A tree with a layered canopy, drawn so it reads as a volume rather than a stamp.
        /// </summary>
        private void DrawTree(Framebuffer target, int cx, int cy, int tileX, int tileY, double scale)
        {
            int variation = (tileX * 7 + tileY * 13) & 3;
            int trunkHeight = Scaled(18 + variation * 4, scale);
            int canopyWidth = Math.Max(2, Scaled(17 + variation * 2, scale));

            target.FillDiamond(cx, cy + Scaled(1, scale), Scaled(11, scale), Scaled(5, scale),
                Framebuffer.Argb(95, 0, 0, 0));

            // Trunk with a lit left edge.
            int trunkTop = cy - trunkHeight;
            int trunkWidth = Math.Max(2, Scaled(6, scale));
            target.FillRect(cx - trunkWidth / 2, trunkTop, trunkWidth, trunkHeight, Framebuffer.Rgb(76, 54, 32));
            target.FillRect(cx - trunkWidth / 2, trunkTop, Math.Max(1, Scaled(2, scale)), trunkHeight,
                Framebuffer.Rgb(98, 72, 44));

            // Canopy: three overlapping masses, lightest at the top left.
            target.FillDiamond(cx, trunkTop - Scaled(2, scale), canopyWidth, canopyWidth / 2 + Scaled(2, scale),
                Framebuffer.Rgb(40, 72, 36));
            target.FillDiamond(cx - Scaled(2, scale), trunkTop - Scaled(9, scale), Math.Max(2, canopyWidth - Scaled(3, scale)),
                Math.Max(1, canopyWidth / 2), Framebuffer.Rgb(52, 92, 46));
            target.FillDiamond(cx - Scaled(3, scale), trunkTop - Scaled(15, scale), Math.Max(2, canopyWidth - Scaled(8, scale)),
                Math.Max(1, canopyWidth / 3 + 1), Framebuffer.Rgb(66, 112, 56));
        }

        private void DrawBoulder(Framebuffer target, int cx, int cy, int tileX, int tileY, double scale)
        {
            int variation = (tileX * 5 + tileY * 11) & 3;
            int size = Math.Max(2, Scaled(8 + variation * 2, scale));

            target.FillDiamond(cx, cy + Scaled(1, scale), size + Scaled(3, scale), Scaled(4, scale),
                Framebuffer.Argb(100, 0, 0, 0));
            target.FillDiamond(cx, cy - size / 2, size, Math.Max(1, size / 2 + Scaled(3, scale)),
                Framebuffer.Rgb(100, 100, 106));
            target.FillDiamond(cx - Scaled(2, scale), cy - size / 2 - Scaled(3, scale),
                Math.Max(1, size - Scaled(3, scale)), Math.Max(1, size / 3), Framebuffer.Rgb(134, 134, 140));
        }

        private void DrawPlayer(Framebuffer target, ClientPlayer player, int cx, int cy, double scale, PlayerPose pose)
        {
            DrawHumanoid(target, cx, cy, player.Colours, player.EquipmentIds, player.Skulled, player.IsLocal, scale, pose);

            string label = player.Name;
            if (player.CombatLevel > 0) label = player.Name + " (" + player.CombatLevel + ")";

            int labelColour = player.Privilege >= 2 ? unchecked((int)0xFFFF6B6B)
                : player.Privilege == 1 ? unchecked((int)0xFF7BE07B)
                : unchecked((int)0xFFFFFFFF);

            _text.DrawCentred(target, label, cx - 70, cy - Scaled(78, scale), 140, labelColour, FontRenderer.Size.Small);

            DrawOverhead(target, player.OverheadText, player.OverheadUntilMs, cx, cy - Scaled(94, scale));
            DrawHitBar(target, player.Hitpoints, player.MaxHitpoints, player.DamageToShow, cx, cy - Scaled(64, scale));
        }

        private void DrawNpc(Framebuffer target, ClientNpc npc, int cx, int cy, double scale, PlayerPose pose)
        {
            int body = npc.CombatLevel <= 0 ? Framebuffer.Rgb(150, 160, 170)
                : npc.CombatLevel < 20 ? Framebuffer.Rgb(126, 168, 112)
                : npc.CombatLevel < 60 ? Framebuffer.Rgb(190, 160, 92)
                : Framebuffer.Rgb(190, 96, 84);

            DrawHumanoid(target, cx, cy, null, null, false, false, scale, pose, body);

            string label = npc.Name;
            if (npc.CombatLevel > 0) label = npc.Name + " (" + npc.CombatLevel + ")";

            _text.DrawCentred(target, label, cx - 70, cy - Scaled(78, scale), 140, unchecked((int)0xFFFFFF66), FontRenderer.Size.Small);

            DrawOverhead(target, npc.OverheadText, npc.OverheadUntilMs, cx, cy - Scaled(94, scale));
            DrawHitBar(target, npc.Hitpoints, npc.MaxHitpoints, npc.DamageToShow, cx, cy - Scaled(64, scale));
        }

        /// <summary>
        /// A stylised humanoid: shadow, legs, torso, arms, head, with the weapon visible.
        /// </summary>
        /// <remarks>
        /// Without model data this is the honest option, and it carries what a player needs —
        /// who, friend or foe, what they are wearing — without pretending to be a 3D render.
        /// The shape is deliberately chunky so it reads at a glance in a crowded scene.
        /// The pose drives the stride, arm swing, body bob and facing, so the character reads
        /// as walking or running rather than sliding rigidly.
        /// </remarks>
        private void DrawHumanoid(Framebuffer target, int cx, int baseY, int[] colours, int[] equipment,
            bool skulled, bool isLocal, double scale, PlayerPose pose, int? overrideBody = null)
        {
            int height = Scaled(46, scale);
            int bodyWidth = Math.Max(4, Scaled(16, scale));
            int headRadius = Math.Max(2, Scaled(6, scale));
            int facing = pose.Facing < 0 ? -1 : 1;

            int top = baseY - height;

            // Ground shadow stays planted while the body moves above it.
            target.FillDiamond(cx, baseY, Scaled(9, scale), Scaled(4, scale), Framebuffer.Argb(105, 0, 0, 0));

            int torso = overrideBody ?? (colours != null ? Palette.Part(Palette.Torso, colours[1]) : Framebuffer.Rgb(92, 112, 152));
            int legs = overrideBody ?? (colours != null ? Palette.Part(Palette.Legs, colours[2]) : Framebuffer.Rgb(68, 68, 88));
            int skin = colours != null ? Palette.Part(Palette.Skin, colours[4]) : Framebuffer.Rgb(226, 188, 150);
            int hair = colours != null ? Palette.Part(Palette.Hair, colours[0]) : Framebuffer.Rgb(82, 56, 36);

            int legHeight = Math.Max(2, Scaled(16, scale));
            int legWidth = Math.Max(1, Scaled(5, scale));
            int legOffset = Math.Max(1, Scaled(6, scale));
            int legGap = Math.Max(1, Scaled(2, scale));

            // Animated offsets, all in zoomed pixels so the pose reads the same at 70% and 160%.
            int bob = (int)Math.Round(pose.BodyBob * 2.2 * scale);
            int breath = pose.Moving ? 0 : (int)Math.Round(pose.Breath * 1.2 * scale);
            int stride = (int)Math.Round(pose.LegSwing * 2.5 * scale);
            int legLiftA = (int)Math.Round(Math.Max(0, pose.LegSwing) * 3.5 * scale);
            int legLiftB = (int)Math.Round(Math.Max(0, -pose.LegSwing) * 3.5 * scale);
            int armSwing = (int)Math.Round(pose.ArmSwing * 3.0 * scale);

            // Legs, with a dark seam between them. The swinging leg lifts and shifts into the
            // stride while the other plants; that alternation is what makes walking read.
            int legAY = top + height - legHeight - legLiftA;
            int legBY = top + height - legHeight - legLiftB;
            target.FillRect(cx - legOffset + stride * facing, legAY, legWidth, legHeight, legs);
            target.FillRect(cx + legOffset - legWidth + 1 - stride * facing, legBY, legWidth, legHeight, legs);
            target.FillRect(cx - legGap / 2, top + height - legHeight, legGap, legHeight, Terrain.Shade(legs, -0.38));

            // Torso, with a darker side so it reads as a cylinder. Breathing swells it while
            // idle; the bob lifts it with the stride.
            int torsoTop = top + Scaled(15, scale) - bob;
            int torsoHeight = Math.Max(4, Scaled(21, scale) + breath);
            int torsoShade = Math.Max(1, Scaled(5, scale));
            target.FillRect(cx - bodyWidth / 2, torsoTop, bodyWidth, torsoHeight, torso);
            target.FillRect(cx + bodyWidth / 2 - torsoShade, torsoTop, torsoShade, torsoHeight, Terrain.Shade(torso, -0.24));

            // Arms swing in opposition to each other and to the legs. The near arm (on the
            // facing side) is shaded.
            int armWidth = Math.Max(1, Scaled(4, scale));
            int armHeight = Math.Max(2, Scaled(15, scale));
            int leftArmX = cx - bodyWidth / 2 - armWidth;
            int rightArmX = cx + bodyWidth / 2;

            if (facing > 0)
            {
                target.FillRect(leftArmX, torsoTop + 1 + armSwing, armWidth, armHeight, skin);
                target.FillRect(rightArmX, torsoTop + 1 - armSwing, armWidth, armHeight, Terrain.Shade(skin, -0.16));
            }
            else
            {
                target.FillRect(rightArmX, torsoTop + 1 + armSwing, armWidth, armHeight, skin);
                target.FillRect(leftArmX, torsoTop + 1 - armSwing, armWidth, armHeight, Terrain.Shade(skin, -0.16));
            }

            // Head and hair. A small lean into the facing direction and a single dark eye make
            // which way the character is looking readable at a glance.
            int headX = cx + facing * Math.Max(1, Scaled(1, scale));
            int headCy = top + Scaled(8, scale) - bob + (pose.Moving ? 0 : breath / 2);
            target.FillCircle(headX, headCy, headRadius, skin);
            target.FillRect(headX - headRadius, headCy - headRadius, headRadius * 2, Math.Max(1, Scaled(5, scale)), hair);
            target.FillRect(headX + facing * Math.Max(1, headRadius - Math.Max(2, Scaled(2, scale))), headCy - 1,
                Math.Max(1, Scaled(1, scale)), Math.Max(1, Scaled(2, scale)), Framebuffer.Rgb(30, 26, 24));

            // Weapon in the leading hand. It follows the bob and the arm swing so the blade
            // does not stay frozen while the arm below it moves.
            if (equipment != null && equipment.Length > 3 && equipment[3] > 0)
            {
                int weaponWidth = Math.Max(1, Scaled(2, scale));
                int weaponHeight = Math.Max(3, Scaled(24, scale));
                int weaponDy = -bob - armSwing;
                int weaponX = facing > 0
                    ? cx + bodyWidth / 2 + Scaled(3, scale)
                    : cx - bodyWidth / 2 - Scaled(3, scale) - weaponWidth;

                target.FillRect(weaponX, top + Scaled(3, scale) + weaponDy, weaponWidth, weaponHeight,
                    Framebuffer.Rgb(198, 204, 214));

                int hiltX = facing > 0
                    ? cx + bodyWidth / 2 + Scaled(2, scale)
                    : cx - bodyWidth / 2 - Scaled(2, scale) - Math.Max(2, Scaled(4, scale));

                target.FillRect(hiltX, top + Scaled(22, scale) + weaponDy, Math.Max(2, Scaled(4, scale)),
                    Math.Max(1, Scaled(3, scale)), Framebuffer.Rgb(118, 88, 48));
            }

            if (skulled)
            {
                target.FillRect(cx - Scaled(4, scale), top + Scaled(5, scale) - bob, Math.Max(1, Scaled(3, scale)),
                    Math.Max(1, Scaled(3, scale)), Framebuffer.Rgb(222, 44, 44));
                target.FillRect(cx + Scaled(2, scale), top + Scaled(5, scale) - bob, Math.Max(1, Scaled(3, scale)),
                    Math.Max(1, Scaled(3, scale)), Framebuffer.Rgb(222, 44, 44));
            }

            if (isLocal)
            {
                target.FillDiamond(cx, baseY + Scaled(1, scale), Scaled(8, scale), Scaled(3, scale),
                    Framebuffer.Argb(150, 255, 232, 120));
            }
        }

        /// <summary>
        /// Draws the interaction overlay: predicted route dots, the hovered tile diamond, a
        /// ring around the hovered entity and the pulsing click marker.
        /// </summary>
        private void DrawOverlay(Framebuffer target, ClientWorld world, IsoProjection projection, WorldOverlay overlay)
        {
            double scale = projection.Scale > 0 ? projection.Scale : 1.0;

            // --- predicted route ------------------------------------------------
            // One dot per queued tile, fading with distance so the near part of the path
            // reads strongest and a long run does not paint a solid line across the screen.
            List<Position> path = overlay.Path;
            if (path != null && path.Count > 0)
            {
                int max = Math.Min(path.Count, 32);

                for (int i = 0; i < max; i++)
                {
                    Position tile = path[i];
                    double h = Terrain.SmoothHeight(tile.X + 0.5, tile.Y + 0.5);

                    int sx, sy;
                    projection.Project(tile.X + 0.5, tile.Y + 0.5, h, out sx, out sy);

                    int fade = 235 - i * 6;
                    if (fade < 70) fade = 70;

                    int radius = Math.Max(1, Scaled(2, scale));
                    target.FillCircle(sx, sy + Math.Max(1, Scaled(1, scale)), radius + 1, Framebuffer.Argb(fade / 2, 0, 0, 0));
                    target.FillCircle(sx, sy, radius, Framebuffer.Argb(fade, 255, 226, 130));
                }
            }

            // --- hovered tile ---------------------------------------------------
            if (overlay.HoverVisible)
            {
                int tx = overlay.HoverTileX;
                int ty = overlay.HoverTileY;

                int ax, ay, bx, by, cx, cy, dx, dy;
                projection.Project(tx, ty, Terrain.CornerHeight(tx, ty), out ax, out ay);
                projection.Project(tx + 1, ty, Terrain.CornerHeight(tx + 1, ty), out bx, out by);
                projection.Project(tx + 1, ty + 1, Terrain.CornerHeight(tx + 1, ty + 1), out cx, out cy);
                projection.Project(tx, ty + 1, Terrain.CornerHeight(tx, ty + 1), out dx, out dy);

                int r = overlay.HoverBlocked ? 255 : 120;
                int g = overlay.HoverBlocked ? 84 : 245;
                int b = overlay.HoverBlocked ? 84 : 140;

                // Soft fill plus a crisp outline: the fill reads over busy grass, the outline
                // pins the exact tile even at 70% zoom.
                target.FillQuad(ax, ay, bx, by, cx, cy, dx, dy, Framebuffer.Argb(42, r, g, b));

                int edge = Framebuffer.Argb(225, r, g, b);
                DrawBlendLine(target, ax, ay, bx, by, edge);
                DrawBlendLine(target, bx, by, cx, cy, edge);
                DrawBlendLine(target, cx, cy, dx, dy, edge);
                DrawBlendLine(target, dx, dy, ax, ay, edge);
            }

            // --- hovered entity ring at the feet ----------------------------------
            if (overlay.HoverEntity != null)
            {
                ClientNpc npc = overlay.HoverEntity as ClientNpc;
                ClientPlayer player = npc == null ? overlay.HoverEntity as ClientPlayer : null;

                if (npc != null || player != null)
                {
                    double px, py;
                    if (npc != null)
                    {
                        px = npc.X + npc.Size * 0.5;
                        py = npc.Y + npc.Size * 0.5;
                    }
                    else
                    {
                        px = player.X + 0.5;
                        py = player.Y + 0.5;
                    }

                    int ex, ey;
                    projection.Project(px, py, Terrain.SmoothHeight(px, py), out ex, out ey);
                    ey += Math.Max(1, Scaled(1, scale));

                    int rx = Scaled(npc != null && npc.Size > 1 ? 15 : 11, scale);
                    int ry = Math.Max(2, rx / 2);

                    DrawRing(target, ex, ey, rx, ry, Framebuffer.Argb(235, 255, 248, 180), 2);
                }
            }

            // --- click marker -----------------------------------------------------
            if (overlay.MarkerVisible)
            {
                double t = overlay.MarkerAgeSeconds / InteractionController.MarkerLifetimeSeconds;
                if (t < 0) t = 0;
                if (t > 1) t = 1;

                double px = overlay.MarkerTileX + 0.5;
                double py = overlay.MarkerTileY + 0.5;

                int sx, sy;
                projection.Project(px, py, Terrain.SmoothHeight(px, py), out sx, out sy);

                double eased = 1.0 - (1.0 - t) * (1.0 - t);
                int fade = (int)Math.Round(255 * (1.0 - t * 0.85));
                if (fade < 0) fade = 0;

                int g = overlay.MarkerBlocked ? 72 : 230;
                int b = overlay.MarkerBlocked ? 72 : 120;

                int rx = Scaled((int)Math.Round(5 + eased * 12), scale);
                int ry = Math.Max(2, rx / 2);

                DrawRing(target, sx, sy, rx, ry, Framebuffer.Argb(fade, 255, g, b), 2);

                if (overlay.MarkerBlocked)
                {
                    // An unreachable click is not silence: the tile gets a red cross that
                    // shrinks nothing and pulses with the ring, clear enough to say "no".
                    int arm = Math.Max(3, Scaled(5, scale));
                    int cross = Framebuffer.Argb(Math.Min(255, fade + 20), 255, 60, 60);

                    DrawBlendLine(target, sx - arm, sy - arm, sx + arm, sy + arm, cross);
                    DrawBlendLine(target, sx - arm, sy + arm, sx + arm, sy - arm, cross);
                    DrawBlendLine(target, sx - arm + 1, sy - arm, sx + arm + 1, sy + arm, cross);
                    DrawBlendLine(target, sx - arm + 1, sy + arm, sx + arm + 1, sy - arm, cross);
                }
                else
                {
                    int dot = Math.Max(2, Scaled(2, scale));
                    target.FillCircle(sx, sy, dot, Framebuffer.Argb(Math.Min(255, fade + 20), 255, g, b));
                }
            }
        }

        /// <summary>Draws an outlined ellipse as a closed ring, one pixel or two thick.</summary>
        private static void DrawRing(Framebuffer target, int cx, int cy, int rx, int ry, int argb, int thickness)
        {
            const int Segments = 24;

            int prevX = cx + rx, prevY = cy;

            for (int i = 1; i <= Segments; i++)
            {
                double a = i * Math.PI * 2.0 / Segments;
                int x = cx + (int)Math.Round(Math.Cos(a) * rx);
                int y = cy + (int)Math.Round(Math.Sin(a) * ry);

                DrawBlendLine(target, prevX, prevY, x, y, argb);
                if (thickness > 1) DrawBlendLine(target, prevX, prevY + 1, x, y + 1, argb);

                prevX = x;
                prevY = y;
            }
        }

        /// <summary>Draws a one-pixel blended line (Bresenham, alpha honoured per pixel).</summary>
        private static void DrawBlendLine(Framebuffer target, int x0, int y0, int x1, int y1, int argb)
        {
            int dx = Math.Abs(x1 - x0);
            int dy = Math.Abs(y1 - y0);
            int sx = x0 < x1 ? 1 : -1;
            int sy = y0 < y1 ? 1 : -1;
            int err = dx - dy;

            while (true)
            {
                target.BlendPixel(x0, y0, argb);

                if (x0 == x1 && y0 == y1) break;

                int e2 = err * 2;
                if (e2 > -dy) { err -= dy; x0 += sx; }
                if (e2 < dx) { err += dx; y0 += sy; }
            }
        }

        private void DrawOverhead(Framebuffer target, string text, long untilMs, int cx, int y)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (DartScape.Core.TimeUtil.MonotonicMs() > untilMs) return;

            int width = (int)_text.Measure(text, FontRenderer.Size.Small).Width + 8;

            target.BlendRect(cx - width / 2, y - 2, width, 14, Framebuffer.Argb(190, 0, 0, 0));
            _text.DrawCentred(target, text, cx - width / 2, y, width, unchecked((int)0xFFFFFF00), FontRenderer.Size.Small);
        }

        private void DrawHitBar(Framebuffer target, int hitpoints, int maxHitpoints, int damage, int cx, int y)
        {
            if (maxHitpoints <= 0) return;
            if (hitpoints >= maxHitpoints && damage <= 0) return;

            const int width = 30;
            int filled = (int)((double)Math.Max(0, hitpoints) / maxHitpoints * width);

            target.FillRect(cx - width / 2, y, width, 4, Framebuffer.Argb(200, 60, 0, 0));
            target.FillRect(cx - width / 2, y, filled, 4, Framebuffer.Rgb(0, 200, 60));
            target.DrawRect(cx - width / 2, y, width, 4, Framebuffer.Argb(200, 0, 0, 0));

            if (damage > 0)
            {
                _text.DrawCentred(target, "-" + damage, cx - 20, y - 16, 40, unchecked((int)0xFFFF4040),
                    FontRenderer.Size.Bold);
            }
        }

        /// <summary>
        /// Draws the minimap: a square map of the surrounding tiles, rotated with the camera.
        /// </summary>
        /// <remarks>
        /// Square rather than circular, and sized in tiles so it scales with the screen. The
        /// circle looked tidier but wasted the corners, and on a 640x480 handheld every pixel
        /// of the map matters.
        /// </remarks>
        public void DrawMinimap(Framebuffer target, ClientWorld world, int x, int y, int size)
        {
            if (world == null) return;

            int pixelsPerTile = MinimapTileSize(size);
            int radius = size / 2 / pixelsPerTile;

            target.FillRect(x, y, size, size, Framebuffer.Rgb(16, 22, 16));

            int centre = size / 2;
            double angle = world.CameraAngle;

            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    // The minimap rotates with the camera, so up on the map is always where
                    // the player is looking. Rotate the offset relative to the player, not the
                    // player's world position: unrotating MyX + offset moved the map's centre
                    // to Unrotate(My) and left the player on the wrong tile whenever the
                    // camera was rotated.
                    double wx, wy;
                    IsoProjection.Unrotate(dx, dy, angle, out wx, out wy);

                    int tileX = world.MyX + (int)Math.Round(wx);
                    int tileY = world.MyY + (int)Math.Round(wy);

                    // The minimap is drawn from the same terrain the world is, so it shows the
                    // real coastline and the real paths. Inventing a separate palette here is
                    // how a map ends up disagreeing with the ground it claims to describe.
                    int colour = Terrain.ColourAt(tileX, tileY);

                    target.FillRect(x + centre + dx * pixelsPerTile, y + centre + dy * pixelsPerTile,
                        pixelsPerTile, pixelsPerTile, colour);
                }
            }

            // NPCs. The dots go through the same rotation as the terrain: the terrain maps a
            // map offset back to world space with Unrotate, so a world offset maps to the
            // screen with the inverse (Rotate).
            for (int i = 0; i < world.Npcs.Length; i++)
            {
                ClientNpc npc = world.Npcs[i];
                if (npc == null || npc.Plane != world.MyPlane) continue;

                int mapDx, mapDy;
                RotateForMinimap(npc.X - world.MyX, npc.Y - world.MyY, angle, out mapDx, out mapDy);
                if (Math.Abs(mapDx) > radius || Math.Abs(mapDy) > radius) continue;

                target.FillRect(x + centre + mapDx * pixelsPerTile - 1, y + centre + mapDy * pixelsPerTile - 1,
                    3, 3, npc.CombatLevel > 0 ? Framebuffer.Rgb(222, 84, 62) : Framebuffer.Rgb(200, 200, 92));
            }

            // Other players.
            for (int i = 0; i < world.Players.Length; i++)
            {
                ClientPlayer player = world.Players[i];
                if (player == null || player.IsLocal || player.Plane != world.MyPlane) continue;

                int mapDx, mapDy;
                RotateForMinimap(player.X - world.MyX, player.Y - world.MyY, angle, out mapDx, out mapDy);
                if (Math.Abs(mapDx) > radius || Math.Abs(mapDy) > radius) continue;

                target.FillRect(x + centre + mapDx * pixelsPerTile - 1, y + centre + mapDy * pixelsPerTile - 1,
                    3, 3, Framebuffer.Rgb(92, 200, 255));
            }

            // The local player, always dead centre.
            target.FillRect(x + centre - 2, y + centre - 2, 4, 4, Framebuffer.Rgb(255, 255, 255));

            // Compass: the world's north direction in map space. It must use the same Rotate
            // as the dots above, otherwise the letter points opposite to the map it sits on
            // after a rotation. It sits on a dark disc so it stays legible over pale sand
            // and is obviously a control that can be clicked to face north.
            int nx, ny;
            MinimapCompassPosition(angle, size, out nx, out ny);

            target.FillCircle(x + centre + nx, y + centre + ny, 8, Framebuffer.Argb(190, 18, 22, 30));
            _text.DrawCentred(target, "N", x + centre + nx - 6, y + centre + ny - 6,
                12, unchecked((int)0xFFFFD24A), FontRenderer.Size.Small);

            target.DrawRect(x, y, size, size, Framebuffer.Rgb(170, 160, 120));
        }

        /// <summary>Offset of the north compass from the minimap centre, in pixels.</summary>
        public static void MinimapCompassPosition(double angle, int size, out int offsetX, out int offsetY)
        {
            int centre = size / 2;

            double nvx, nvy;
            IsoProjection.Rotate(0, -1, angle, out nvx, out nvy);

            offsetX = (int)Math.Round(nvx * (centre - 10));
            offsetY = (int)Math.Round(nvy * (centre - 10));
        }

        /// <summary>
        /// True when a canvas point is on the minimap's compass button (click = face north).
        /// </summary>
        public static bool MinimapCompassHit(ClientWorld world, int x, int y, int size,
            int pointX, int pointY)
        {
            if (world == null) return false;
            if (pointX < x || pointY < y || pointX >= x + size || pointY >= y + size) return false;

            int nx, ny;
            MinimapCompassPosition(world.CameraAngle, size, out nx, out ny);

            int dx = pointX - (x + size / 2 + nx);
            int dy = pointY - (y + size / 2 + ny);

            return dx * dx + dy * dy <= 12 * 12;
        }

        /// <summary>Pixels per tile in the minimap of the given size.</summary>
        public static int MinimapTileSize(int size)
        {
            return Math.Max(1, size / 72);
        }

        /// <summary>
        /// Converts a point inside the minimap rectangle to the world tile shown there.
        /// </summary>
        /// <remarks>
        /// The inverse of <see cref="DrawMinimap"/>: map offsets are rotated into world space
        /// with the camera angle, exactly like the terrain cells. Sharing the mapping means a
        /// click on the map always walks where the map shows, at any camera angle.
        /// </remarks>
        public static bool MinimapToTile(ClientWorld world, int x, int y, int size,
            int pointX, int pointY, out int tileX, out int tileY)
        {
            tileX = 0;
            tileY = 0;

            if (world == null) return false;
            if (pointX < x || pointY < y || pointX >= x + size || pointY >= y + size) return false;

            int pixelsPerTile = MinimapTileSize(size);
            int centre = size / 2;

            int mapDx = (int)Math.Floor((pointX - x - centre) / (double)pixelsPerTile);
            int mapDy = (int)Math.Floor((pointY - y - centre) / (double)pixelsPerTile);

            double wx, wy;
            IsoProjection.Unrotate(mapDx, mapDy, world.CameraAngle, out wx, out wy);

            tileX = world.MyX + (int)Math.Round(wx);
            tileY = world.MyY + (int)Math.Round(wy);
            return true;
        }

        /// <summary>Rotates a world-space offset into a minimap pixel-tile offset.</summary>
        private static void RotateForMinimap(int worldDx, int worldDy, double angle, out int mapDx, out int mapDy)
        {
            double rx, ry;
            IsoProjection.Rotate(worldDx, worldDy, angle, out rx, out ry);
            mapDx = (int)Math.Round(rx);
            mapDy = (int)Math.Round(ry);
        }

        /// <summary>A player or NPC paired with the interpolated position it is drawn at.</summary>
        private sealed class EntityDrawable
        {
            public ClientPlayer Player;
            public ClientNpc Npc;
            public double WorldX;
            public double WorldY;
            public PlayerPose Pose;
        }
    }
}
