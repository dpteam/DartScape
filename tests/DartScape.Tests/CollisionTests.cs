using System;
using System.Collections.Generic;
using DartScape.Game;

namespace DartScape.Tests
{
    /// <summary>
    /// Tests for collision flags and the BFS pathfinder.
    /// </summary>
    /// <remarks>
    /// These encode the original's rules rather than whatever the implementation happens to do:
    /// an orthogonal step needs the destination free for that direction, a diagonal step
    /// additionally needs both orthogonal neighbours free, and an unreachable target falls back
    /// to the closest reachable tile. The diagonal rule is the one that stops characters cutting
    /// through wall corners, and it is the most visible difference between a real pathfinder and
    /// a straight line.
    /// </remarks>
    public static class CollisionTests
    {
        private const int BaseX = 3200;
        private const int BaseY = 3200;

        public static void Run()
        {
            Harness.Section("Collision map");
            CollisionMapTests();

            Harness.Section("Pathfinding");
            PathFinderTests();
        }

        /// <summary>
        /// A map with a floor everywhere, i.e. open ground. A freshly reset map is all void, so
        /// the tests have to clear that bit before anything can move.
        /// </summary>
        private static CollisionMap EmptyMap()
        {
            var map = new CollisionMap(BaseX, BaseY);

            for (int y = BaseY; y < BaseY + CollisionMap.Size; y++)
            {
                for (int x = BaseX; x < BaseX + CollisionMap.Size; x++)
                {
                    map.MarkFloor(x, y);
                }
            }

            return map;
        }

        private static void CollisionMapTests()
        {
            Harness.Test("an empty map allows every step", () =>
            {
                CollisionMap map = EmptyMap();

                Harness.True(map.CanStep(3210, 3210, 3211, 3210), "east");
                Harness.True(map.CanStep(3210, 3210, 3209, 3210), "west");
                Harness.True(map.CanStep(3210, 3210, 3210, 3211), "north");
                Harness.True(map.CanStep(3210, 3210, 3210, 3209), "south");
                Harness.True(map.CanStep(3210, 3210, 3211, 3211), "diagonal");
            });

            Harness.Test("a fresh map is void, so nothing moves until a floor is marked", () =>
            {
                // A reset collision map has no floor, and nothing is walkable until the loader
                // clears the void bit per tile. A map that only marks obstacles produces a world
                // where nobody can move at all.
                var map = new CollisionMap(BaseX, BaseY);

                Harness.False(map.CanStep(3210, 3210, 3211, 3210), "void blocks movement");

                map.MarkFloor(3210, 3210);
                map.MarkFloor(3211, 3210);

                Harness.True(map.CanStep(3210, 3210, 3211, 3210), "walkable once both tiles have a floor");
            });

            Harness.Test("a solid tile cannot be entered from any side", () =>
            {
                CollisionMap map = EmptyMap();
                map.MarkSolid(3211, 3210);

                Harness.False(map.CanStep(3210, 3210, 3211, 3210), "from the west");
                Harness.False(map.CanStep(3212, 3210, 3211, 3210), "from the east");
                Harness.False(map.CanStep(3211, 3211, 3211, 3210), "from the north");
                Harness.False(map.CanStep(3211, 3209, 3211, 3210), "from the south");
            });

            Harness.Test("a straight wall blocks one direction but not the other", () =>
            {
                CollisionMap map = EmptyMap();

                // Rotation 0 puts the wall on the west edge of the tile: movement east into the
                // tile is blocked, and movement west out of it is blocked from the other side.
                map.MarkWall(3210, 3210, 0, 0, false);

                Harness.False(map.CanStep(3209, 3210, 3210, 3210), "cannot move east through it");
                Harness.False(map.CanStep(3210, 3210, 3209, 3210), "cannot move west back through it");
                Harness.True(map.CanStep(3210, 3210, 3210, 3211), "can still walk north");
            });

            Harness.Test("a diagonal step needs both orthogonal neighbours free", () =>
            {
                CollisionMap map = EmptyMap();

                // Block the tile directly east of the start. A diagonal north-east step would cut
                // the corner of that block, which must be refused.
                map.MarkSolid(3211, 3210);

                Harness.False(map.CanStep(3210, 3210, 3211, 3211),
                    "diagonal past a blocked orthogonal neighbour");
            });

            Harness.Test("diagonal destination masks include the two adjacent direction bits", () =>
            {
                // Client.cs doWalkTo uses 0x12801e0 (NE), 0x1280138 (NW), 0x1280183 (SE) and
                // 0x128010e (SW): base | diagonal | the two adjacent direction bits. A tile with
                // just one of those adjacent bits set must refuse the diagonal step. MarkSolid
                // cannot test this because it sets every direction bit at once.
                int[][] cases =
                {
                    new[] { 1, 1, CollisionMap.BlockMoveNorth, CollisionMap.BlockMoveNorthEast, CollisionMap.BlockMoveEast },
                    new[] { -1, 1, CollisionMap.BlockMoveNorth, CollisionMap.BlockMoveNorthWest, CollisionMap.BlockMoveWest },
                    new[] { 1, -1, CollisionMap.BlockMoveSouthEast, CollisionMap.BlockMoveSouth, CollisionMap.BlockMoveEast },
                    new[] { -1, -1, CollisionMap.BlockMoveSouthWest, CollisionMap.BlockMoveSouth, CollisionMap.BlockMoveWest }
                };

                foreach (int[] c in cases)
                {
                    int dx = c[0];
                    int dy = c[1];

                    for (int i = 2; i < c.Length; i++)
                    {
                        CollisionMap map = EmptyMap();
                        map.AddFlags(3210 + dx, 3210 + dy, c[i]);

                        Harness.False(map.CanStep(3210, 3210, 3210 + dx, 3210 + dy),
                            "direction bit 0x" + c[i].ToString("X") + " on destination (" + dx + "," + dy + ")");
                    }

                    // The step is allowed when the destination has none of those bits.
                    CollisionMap open = EmptyMap();
                    Harness.True(open.CanStep(3210, 3210, 3210 + dx, 3210 + dy),
                        "open diagonal (" + dx + "," + dy + ")");
                }
            });

            Harness.Test("a diagonal step into a blocked tile is refused", () =>
            {
                CollisionMap map = EmptyMap();
                map.MarkSolid(3211, 3211);

                Harness.False(map.CanStep(3210, 3210, 3211, 3211), "into a solid tile");
            });

            Harness.Test("a rotated object swaps its footprint", () =>
            {
                CollisionMap map = EmptyMap();

                // Two tiles wide, one tall, rotated: it must occupy one wide and two tall.
                map.MarkObject(3210, 3210, 2, 1, 1, false);

                Harness.True((map.FlagsAt(3210, 3210) & CollisionMap.Solid) != 0, "first tile");
                Harness.True((map.FlagsAt(3210, 3211) & CollisionMap.Solid) != 0, "second tile north");
                Harness.True((map.FlagsAt(3211, 3210) & CollisionMap.Solid) == 0, "east tile is free");
            });

            Harness.Test("reading outside the map is treated as solid", () =>
            {
                CollisionMap map = EmptyMap();

                Harness.True((map.FlagsAt(BaseX - 1, BaseY) & CollisionMap.Solid) != 0, "west of the map");
                Harness.True((map.FlagsAt(BaseX, BaseY + 9999) & CollisionMap.Solid) != 0, "north of the map");
            });

            Harness.Test("non-adjacent steps are refused", () =>
            {
                CollisionMap map = EmptyMap();

                Harness.False(map.CanStep(3210, 3210, 3212, 3210), "two tiles east");
                Harness.False(map.CanStep(3210, 3210, 3210, 3210), "same tile");
            });

            Harness.Test("standing next to a footprint counts as reaching it", () =>
            {
                CollisionMap map = EmptyMap();

                // A 2x2 object at (3210, 3210).
                Harness.True(map.ReachedFacingObject(3210, 3210, 3210, 3210, 2, 2, 0), "inside");
                Harness.True(map.ReachedFacingObject(3211, 3211, 3210, 3210, 2, 2, 0), "inside far corner");
                Harness.True(map.ReachedFacingObject(3209, 3210, 3210, 3210, 2, 2, 0), "west of it");
                Harness.True(map.ReachedFacingObject(3212, 3211, 3210, 3210, 2, 2, 0), "east of it");
                Harness.True(map.ReachedFacingObject(3210, 3209, 3210, 3210, 2, 2, 0), "south of it");
                Harness.True(map.ReachedFacingObject(3211, 3212, 3210, 3210, 2, 2, 0), "north of it");
                Harness.False(map.ReachedFacingObject(3208, 3210, 3210, 3210, 2, 2, 0), "two tiles west");
            });

            Harness.Test("reached-facing-object uses the object's face bit order for surroundings", () =>
            {
                // CollisionMap.cs reachedFacingObject tests surroundings with 8 (west), 2 (east),
                // 4 (south) and 1 (north). Those are face bits, not the BlockMove* masks.
                CollisionMap map = EmptyMap();

                Harness.False(map.ReachedFacingObject(3209, 3210, 3210, 3210, 2, 2, 8), "west side refused by bit 8");
                Harness.False(map.ReachedFacingObject(3212, 3210, 3210, 3210, 2, 2, 2), "east side refused by bit 2");
                Harness.False(map.ReachedFacingObject(3210, 3209, 3210, 3210, 2, 2, 4), "south side refused by bit 4");
                Harness.False(map.ReachedFacingObject(3210, 3212, 3210, 3210, 2, 2, 1), "north side refused by bit 1");

                // The old implementation used BlockMoveEast (0x80) for the east side; an
                // unrelated face bit must not block it.
                Harness.True(map.ReachedFacingObject(3212, 3210, 3210, 3210, 2, 2, 0x80), "east side ignores bit 0x80");
                Harness.True(map.ReachedFacingObject(3210, 3209, 3210, 3210, 2, 2, 0x02), "south side ignores bit 2");
                Harness.True(map.ReachedFacingObject(3210, 3212, 3210, 3210, 2, 2, 0x04), "north side ignores bit 4");
            });
        }

        private static void PathFinderTests()
        {
            Harness.Test("a clear straight path is produced", () =>
            {
                var finder = new PathFinder(EmptyMap());

                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3215, 3210, 0));

                Harness.Equal(5, path.Count, "five steps");
                Harness.True(path[path.Count - 1] == new Position(3215, 3210, 0), "ends at the target");
            });

            Harness.Test("the path does not include the starting tile", () =>
            {
                var finder = new PathFinder(EmptyMap());

                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3211, 3210, 0));

                Harness.Equal(1, path.Count, "one step");
                Harness.True(path[0] == new Position(3211, 3210, 0), "the step, not the origin");
            });

            Harness.Test("every consecutive pair of waypoints is adjacent", () =>
            {
                // The single most useful invariant: a path with a gap in it teleports the
                // player, and the gap is invisible unless it is asserted.
                var finder = new PathFinder(EmptyMap());

                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3220, 3218, 0));

                Position previous = new Position(3210, 3210, 0);
                foreach (Position step in path)
                {
                    int dx = Math.Abs(step.X - previous.X);
                    int dy = Math.Abs(step.Y - previous.Y);

                    Harness.True(dx <= 1 && dy <= 1 && (dx + dy) > 0,
                        "step from " + previous + " to " + step + " is a single tile");

                    previous = step;
                }
            });

            Harness.Test("a wall is walked around, not through", () =>
            {
                var map = EmptyMap();

                // A vertical wall from (3213, 3208) to (3213, 3214), with the ends open.
                for (int y = 3208; y <= 3214; y++) map.MarkSolid(3213, y);

                var finder = new PathFinder(map);
                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3216, 3210, 0));

                Harness.True(path.Count > 0, "a path exists");

                Position previous = new Position(3210, 3210, 0);
                foreach (Position step in path)
                {
                    Harness.True(map.CanStep(previous.X, previous.Y, step.X, step.Y),
                        "step from " + previous + " to " + step + " is legal");
                    Harness.True((map.FlagsAt(step.X, step.Y) & CollisionMap.Solid) == 0,
                        "step " + step + " is not inside the wall");
                    previous = step;
                }

                Harness.True(previous == new Position(3216, 3210, 0), "reaches the target");
            });

            Harness.Test("an unreachable target falls back to the closest reachable tile", () =>
            {
                var map = EmptyMap();

                // Box the target in completely.
                map.MarkSolid(3219, 3220);
                map.MarkSolid(3221, 3220);
                map.MarkSolid(3220, 3219);
                map.MarkSolid(3220, 3221);

                var finder = new PathFinder(map);
                List<Position> path = finder.Find(new Position(3210, 3220, 0), new Position(3220, 3220, 0));

                Harness.True(path.Count > 0, "walks as far as it can");
                Harness.True(finder.LastTargetUnreachable, "reports that it stopped short");

                Position last = path[path.Count - 1];
                Harness.True(last != new Position(3220, 3220, 0), "does not reach the boxed tile");

                int distance = last.ChebyshevDistance(new Position(3220, 3220, 0));
                Harness.True(distance <= 2, "stops near the target, got distance " + distance);
            });

            Harness.Test("a long straight path is returned per tile without a tile cap", () =>
            {
                var finder = new PathFinder(EmptyMap());

                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3210, 3290, 0));

                Harness.Equal(80, path.Count, "all 80 tiles");
                Harness.True(path[path.Count - 1] == new Position(3210, 3290, 0), "ends at the destination");
            });

            Harness.Test("a 30-tile straight path collapses to one waypoint at the destination", () =>
            {
                // The reference caps corner waypoints at 25, not tiles. A straight run of any
                // length collapses to the destination alone, so the walk packet carries it in
                // full instead of stopping at tile 25.
                var finder = new PathFinder(EmptyMap());
                Position from = new Position(3210, 3210, 0);
                Position destination = new Position(3240, 3210, 0);

                List<Position> path = finder.Find(from, destination);
                Harness.Equal(30, path.Count, "full per-tile path");

                List<Position> waypoints = PathFinder.CollapseWaypoints(from, path);
                Harness.Equal(1, waypoints.Count, "one corner waypoint");
                Harness.True(waypoints[0] == destination, "the waypoint is the full destination");
            });

            Harness.Test("collapsed waypoints keep corners and cap at 25", () =>
            {
                // A staircase path E,N,E,N,... has a corner at every tile, so the cap applies.
                Position from = new Position(3210, 3210, 0);
                var path = new List<Position>();
                int x = 3210;
                int y = 3210;

                for (int i = 0; i < 40; i++)
                {
                    if ((i & 1) == 0) x++;
                    else y++;
                    path.Add(new Position(x, y, 0));
                }

                List<Position> waypoints = PathFinder.CollapseWaypoints(from, path);
                Harness.Equal(PathFinder.MaxPathLength, waypoints.Count, "capped at 25 corner waypoints");

                // The retained part starts at the player's end, matching the reference's
                // maxPathSize cap on the backtrack queue.
                Harness.True(waypoints[0].ChebyshevDistance(from) == 1,
                    "the first waypoint is next to the player, got " + waypoints[0]);
            });

            Harness.Test("a path longer than the cap still starts next to the player", () =>
            {
                // Truncating at the near end would leave a gap between the player and the first
                // waypoint, which teleports them — silently, because every remaining pair of
                // waypoints is still adjacent.
                var finder = new PathFinder(EmptyMap());

                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3250, 3210, 0));

                Position first = path[0];
                Harness.True(first.ChebyshevDistance(new Position(3210, 3210, 0)) == 1,
                    "the first waypoint is adjacent to the player, got " + first);
            });

            Harness.Test("expansion order prefers west before north for equal-length paths", () =>
            {
                // With the direct north-west diagonal blocked, the two 2-step paths to
                // (3209, 3211) are W+N and N+W. Client.cs doWalkTo expands W before N, so the
                // first step must be west. The old N,E,S,W order produced the north step first.
                var map = EmptyMap();
                map.AddFlags(3209, 3211, CollisionMap.BlockMoveNorthWest);

                var finder = new PathFinder(map);
                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3209, 3211, 0));

                Harness.Equal(2, path.Count, "two steps");
                Harness.True(path[0] == new Position(3209, 3210, 0),
                    "first step is west, got " + path[0]);
                Harness.True(path[1] == new Position(3209, 3211, 0), "then north");
            });

            Harness.Test("an already adjacent target produces an empty path, not a walk around", () =>
            {
                var finder = new PathFinder(EmptyMap());
                Position from = new Position(3209, 3210, 0);
                Position target = new Position(3210, 3210, 0);

                List<Position> path = finder.FindAdjacent(from, target, 1, 1);

                Harness.Equal(0, path.Count, "already adjacent, so no steps");
                Harness.False(finder.LastTargetUnreachable, "the target was reached (at the origin)");
            });

            Harness.Test("the unreachable fallback stops at the closest tile and does not oscillate", () =>
            {
                var map = EmptyMap();

                // Box the target in completely.
                map.MarkSolid(3219, 3220);
                map.MarkSolid(3221, 3220);
                map.MarkSolid(3220, 3219);
                map.MarkSolid(3220, 3221);

                var finder = new PathFinder(map);
                Position target = new Position(3220, 3220, 0);

                List<Position> first = finder.Find(new Position(3210, 3220, 0), target);
                Harness.True(first.Count > 0, "walks as far as it can");
                Harness.True(finder.LastTargetUnreachable, "reports that it stopped short");

                Position stop = first[first.Count - 1];
                List<Position> second = finder.Find(stop, target);

                // Now standing on the closest reachable tile, the fallback scans the 3x3 around
                // the target, selects the origin (distance 0), and returns no steps. Skipping
                // the origin made it pick another tile and the caller re-path forever.
                Harness.Equal(0, second.Count, "no steps once at the closest tile");
                Harness.True(finder.LastTargetUnreachable, "still unreachable");
            });

            Harness.Test("walking to the current tile produces nothing", () =>
            {
                var finder = new PathFinder(EmptyMap());

                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3210, 3210, 0));

                Harness.Equal(0, path.Count, "no steps");
            });

            Harness.Test("a different plane is refused", () =>
            {
                var finder = new PathFinder(EmptyMap());

                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3211, 3210, 1));

                Harness.Equal(0, path.Count, "no steps across planes");
            });

            Harness.Test("a fully enclosed player cannot move", () =>
            {
                var map = EmptyMap();

                map.MarkSolid(3211, 3210);
                map.MarkSolid(3209, 3210);
                map.MarkSolid(3210, 3211);
                map.MarkSolid(3210, 3209);

                var finder = new PathFinder(map);
                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3215, 3215, 0));

                Harness.Equal(0, path.Count, "nowhere to go");
            });

            Harness.Test("a diagonal path is taken when the ground is open", () =>
            {
                var finder = new PathFinder(EmptyMap());

                List<Position> path = finder.Find(new Position(3210, 3210, 0), new Position(3215, 3215, 0));

                // A BFS on an open field moves diagonally, so this is five steps, not ten.
                Harness.Equal(5, path.Count, "diagonal steps, got " + path.Count);
            });

            Harness.Test("an adjacent search stops next to the target, not on it", () =>
            {
                var finder = new PathFinder(EmptyMap());

                // A 1x1 "NPC" at (3215, 3210): the path should end on one of its eight
                // neighbours, never on the tile itself.
                List<Position> path = finder.FindAdjacent(
                    new Position(3210, 3210, 0), new Position(3215, 3210, 0), 1, 1);

                Harness.True(path.Count > 0, "a path exists");

                Position last = path[path.Count - 1];
                Harness.True(last != new Position(3215, 3210, 0), "does not stand on the target");
                Harness.True(last.ChebyshevDistance(new Position(3215, 3210, 0)) == 1,
                    "ends adjacent to it, got " + last);
            });
        }
    }
}
