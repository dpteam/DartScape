using System;
using System.Collections.Generic;
using DartScape.Client.Rendering;
using DartScape.Game;

namespace DartScape.Tests
{
    /// <summary>
    /// Regression tests for the wall edge table shared by the renderer and collision.
    /// </summary>
    /// <remarks>
    /// A character that appears to walk through walls is the visible symptom of the drawn
    /// edge and the blocked edge disagreeing. These tests build a synthetic collision map,
    /// mark one wall of each config type and rotation, and assert that the collision flags
    /// block exactly the edge or corner that <see cref="WallGeometry"/> maps to that wall.
    /// </remarks>
    public static class WallGeometryTests
    {
        private const int BaseX = 3200;
        private const int BaseY = 3200;
        private const int TileX = 50;
        private const int TileY = 50;

        public static void Run()
        {
            Harness.Section("Wall geometry vs collision");
            StraightWalls();
            DoubleWalls();
            DiagonalWalls();
        }

        private static CollisionMap OpenMap()
        {
            var map = new CollisionMap(BaseX, BaseY);

            for (int y = 0; y < CollisionMap.Size; y++)
            {
                for (int x = 0; x < CollisionMap.Size; x++)
                {
                    map.MarkFloor(BaseX + x, BaseY + y);
                }
            }

            return map;
        }

        private static int WorldX
        {
            get { return BaseX + TileX; }
        }

        private static int WorldY
        {
            get { return BaseY + TileY; }
        }

        /// <summary>Orthogonal neighbour across a tile edge, in world tile offsets.</summary>
        private static void EdgeNeighbour(WallEdge edge, out int dx, out int dy)
        {
            int a = Math.Min(edge.A, edge.B);
            int b = Math.Max(edge.A, edge.B);

            if (a == 0 && b == 2) { dx = -1; dy = 0; return; } // west edge, x = tileX
            if (a == 2 && b == 3) { dx = 0; dy = 1; return; }  // north edge, y = tileY + 1
            if (a == 1 && b == 3) { dx = 1; dy = 0; return; }  // east edge, x = tileX + 1
            if (a == 0 && b == 1) { dx = 0; dy = -1; return; } // south edge, y = tileY

            throw new Exception("not an orthogonal edge: " + edge.A + "-" + edge.B);
        }

        /// <summary>Diagonal neighbour sharing the given corner of the tile.</summary>
        private static void CornerNeighbour(int corner, out int dx, out int dy)
        {
            switch (corner)
            {
                case WallGeometry.SouthWest: dx = -1; dy = -1; return;
                case WallGeometry.SouthEast: dx = 1; dy = -1; return;
                case WallGeometry.NorthWest: dx = -1; dy = 1; return;
                default: dx = 1; dy = 1; return;
            }
        }

        private static bool IsEdgeBlocked(CollisionMap map, int x, int y, WallEdge edge)
        {
            int dx, dy;
            EdgeNeighbour(edge, out dx, out dy);

            return !map.CanStep(x, y, x + dx, y + dy)
                && !map.CanStep(x + dx, y + dy, x, y);
        }

        /// <summary>
        /// Indices of the blocked orthogonal edges around a tile, using the straight-wall
        /// rotation numbering: 0 = west, 1 = north, 2 = east, 3 = south.
        /// </summary>
        private static List<int> BlockedEdgeIndices(CollisionMap map, int x, int y)
        {
            var blocked = new List<int>();

            for (int rotation = 0; rotation < 4; rotation++)
            {
                if (IsEdgeBlocked(map, x, y, WallGeometry.StraightWallEdge(rotation)))
                {
                    blocked.Add(rotation);
                }
            }

            return blocked;
        }

        private static void StraightWalls()
        {
            Harness.Test("straight wall draws the edge collision blocks for every rotation", () =>
            {
                // Explicit corner table: rot 0 west (x=tileX), rot 1 north (y=tileY+1),
                // rot 2 east (x=tileX+1), rot 3 south (y=tileY).
                WallEdge[] expected =
                {
                    new WallEdge(WallGeometry.SouthWest, WallGeometry.NorthWest),
                    new WallEdge(WallGeometry.NorthWest, WallGeometry.NorthEast),
                    new WallEdge(WallGeometry.SouthEast, WallGeometry.NorthEast),
                    new WallEdge(WallGeometry.SouthWest, WallGeometry.SouthEast)
                };

                for (int rotation = 0; rotation < 4; rotation++)
                {
                    CollisionMap map = OpenMap();
                    map.MarkWall(WorldX, WorldY, 0, rotation, false);

                    WallEdge edge = WallGeometry.StraightWallEdge(rotation);
                    Harness.Equal(expected[rotation].A, edge.A, "rot " + rotation + " corner A");
                    Harness.Equal(expected[rotation].B, edge.B, "rot " + rotation + " corner B");

                    int a, b;
                    WallGeometry.WallEdgeCorners(rotation, out a, out b);
                    Harness.Equal(edge.A, a, "rot " + rotation + " WallEdgeCorners A");
                    Harness.Equal(edge.B, b, "rot " + rotation + " WallEdgeCorners B");

                    List<int> blocked = BlockedEdgeIndices(map, WorldX, WorldY);
                    Harness.Equal(1, blocked.Count, "rot " + rotation + " blocked orthogonal edges");
                    Harness.Equal(rotation, blocked[0], "rot " + rotation + " blocked edge index");
                    Harness.True(IsEdgeBlocked(map, WorldX, WorldY, edge),
                        "rot " + rotation + " drawn edge is blocked in both directions");
                }
            });

            Harness.Test("rot 3 is the south edge, not the north edge", () =>
            {
                // The original bug: rotation 3 was drawn on the north edge while collision
                // blocked the south edge (and rotation 1 was the mirror image).
                CollisionMap map = OpenMap();
                map.MarkWall(WorldX, WorldY, 0, 3, false);

                Harness.False(map.CanStep(WorldX, WorldY, WorldX, WorldY - 1), "south step blocked");
                Harness.False(map.CanStep(WorldX, WorldY - 1, WorldX, WorldY), "north into tile blocked");
                Harness.True(map.CanStep(WorldX, WorldY, WorldX, WorldY + 1), "north step allowed");

                WallEdge edge = WallGeometry.StraightWallEdge(3);
                Harness.Equal(WallGeometry.SouthWest, edge.A, "rot 3 corner A is south-west");
                Harness.Equal(WallGeometry.SouthEast, edge.B, "rot 3 corner B is south-east");

                map = OpenMap();
                map.MarkWall(WorldX, WorldY, 0, 1, false);
                Harness.False(map.CanStep(WorldX, WorldY, WorldX, WorldY + 1), "rot 1 north step blocked");
                Harness.True(map.CanStep(WorldX, WorldY, WorldX, WorldY - 1), "rot 1 south step allowed");

                edge = WallGeometry.StraightWallEdge(1);
                Harness.Equal(WallGeometry.NorthWest, edge.A, "rot 1 corner A is north-west");
                Harness.Equal(WallGeometry.NorthEast, edge.B, "rot 1 corner B is north-east");
            });
        }

        private static void DoubleWalls()
        {
            Harness.Test("two-sided wall draws both edges collision blocks for every rotation", () =>
            {
                // Explicit table derived from MarkWall(position: 2):
                // rot 0 west + north, rot 1 north + east, rot 2 east + south, rot 3 south + west.
                int[][] expected =
                {
                    new[] { 0, 1 },
                    new[] { 1, 2 },
                    new[] { 2, 3 },
                    new[] { 3, 0 }
                };

                for (int rotation = 0; rotation < 4; rotation++)
                {
                    CollisionMap map = OpenMap();
                    map.MarkWall(WorldX, WorldY, 2, rotation, false);

                    WallEdge first, second;
                    WallGeometry.DoubleWallEdges(rotation, out first, out second);

                    WallEdge expectedFirst = WallGeometry.StraightWallEdge(expected[rotation][0]);
                    WallEdge expectedSecond = WallGeometry.StraightWallEdge(expected[rotation][1]);

                    Harness.Equal(expectedFirst.A, first.A, "rot " + rotation + " first A");
                    Harness.Equal(expectedFirst.B, first.B, "rot " + rotation + " first B");
                    Harness.Equal(expectedSecond.A, second.A, "rot " + rotation + " second A");
                    Harness.Equal(expectedSecond.B, second.B, "rot " + rotation + " second B");

                    List<int> blocked = BlockedEdgeIndices(map, WorldX, WorldY);
                    Harness.Equal(2, blocked.Count, "rot " + rotation + " blocked edge count");
                    Harness.True(blocked.Contains(expected[rotation][0]) && blocked.Contains(expected[rotation][1]),
                        "rot " + rotation + " blocked edges match the drawn pair");
                    Harness.True(IsEdgeBlocked(map, WorldX, WorldY, first), "rot " + rotation + " first edge blocked");
                    Harness.True(IsEdgeBlocked(map, WorldX, WorldY, second), "rot " + rotation + " second edge blocked");
                }
            });
        }

        private static void DiagonalWalls()
        {
            Harness.Test("diagonal wall draws the diagonal of the corner collision blocks", () =>
            {
                int[] types = { 1, 3 };

                foreach (int type in types)
                {
                    for (int rotation = 0; rotation < 4; rotation++)
                    {
                        CollisionMap map = OpenMap();
                        map.MarkWall(WorldX, WorldY, type, rotation, false);

                        int corner = WallGeometry.DiagonalWallBlockedCorner(rotation);
                        WallEdge diagonal = WallGeometry.DiagonalWallEdge(rotation);

                        Harness.True(diagonal.A == corner || diagonal.B == corner,
                            "type " + type + " rot " + rotation + " diagonal touches blocked corner");
                        Harness.Equal(3, diagonal.A + diagonal.B,
                            "type " + type + " rot " + rotation + " diagonal joins opposite corners");

                        // Exactly the diagonal step through the blocked corner is refused, in
                        // both directions.
                        for (int c = 0; c < 4; c++)
                        {
                            int dx, dy;
                            CornerNeighbour(c, out dx, out dy);

                            bool outBlocked = !map.CanStep(WorldX, WorldY, WorldX + dx, WorldY + dy);
                            bool inBlocked = !map.CanStep(WorldX + dx, WorldY + dy, WorldX, WorldY);

                            Harness.True(outBlocked == (c == corner),
                                "type " + type + " rot " + rotation + " diagonal out to corner " + c);
                            Harness.True(inBlocked == (c == corner),
                                "type " + type + " rot " + rotation + " diagonal in from corner " + c);
                        }

                        // A diagonal wall never blocks an orthogonal edge.
                        Harness.Equal(0, BlockedEdgeIndices(map, WorldX, WorldY).Count,
                            "type " + type + " rot " + rotation + " blocks no orthogonal edge");
                    }
                }
            });
        }
    }
}
