namespace DartScape.Client.Rendering
{
    /// <summary>
    /// One edge or diagonal of a tile, named by its two corner indices.
    /// </summary>
    /// <remarks>
    /// Corners are indexed in world space, not screen space:
    /// 0 = (x, y) south-west, 1 = (x+1, y) south-east,
    /// 2 = (x, y+1) north-west, 3 = (x+1, y+1) north-east.
    /// The same table is used by the renderer and by the tests that compare it with
    /// <see cref="DartScape.Game.CollisionMap.MarkWall"/>.
    /// </remarks>
    public struct WallEdge
    {
        public int A;
        public int B;

        public WallEdge(int a, int b)
        {
            A = a;
            B = b;
        }
    }

    /// <summary>
    /// Maps a wall object's config type and face to the tile edge or diagonal it occupies.
    /// </summary>
    /// <remarks>
    /// This table is the rendering counterpart of <c>CollisionMap.MarkWall</c>. A straight
    /// wall (type 0) blocks the movement across one tile edge; a two-sided wall (type 2)
    /// blocks two adjacent edges; a diagonal wall (type 1 or 3) blocks the diagonal squeeze
    /// past one corner of the tile. Keeping the mapping in one pure function is what lets a
    /// regression test assert that what is drawn is exactly what collision forbids.
    /// </remarks>
    public static class WallGeometry
    {
        /// <summary>Corner (x, y): south-west.</summary>
        public const int SouthWest = 0;

        /// <summary>Corner (x + 1, y): south-east.</summary>
        public const int SouthEast = 1;

        /// <summary>Corner (x, y + 1): north-west.</summary>
        public const int NorthWest = 2;

        /// <summary>Corner (x + 1, y + 1): north-east.</summary>
        public const int NorthEast = 3;

        /// <summary>
        /// Edge of a straight wall (config type 0) for a face 0..3.
        /// </summary>
        /// <remarks>
        /// Matches <c>MarkWall(position: 0)</c>: rotation 0 blocks the west edge (x = tileX),
        /// 1 the north edge (y = tileY + 1), 2 the east edge (x = tileX + 1), 3 the south
        /// edge (y = tileY). In this world +y is north, which is why rotation 1 is the
        /// north edge and rotation 3 the south edge.
        /// </remarks>
        public static WallEdge StraightWallEdge(int rotation)
        {
            switch (rotation & 3)
            {
                case 0: return new WallEdge(SouthWest, NorthWest);   // west edge, x = tileX
                case 1: return new WallEdge(NorthWest, NorthEast);   // north edge, y = tileY + 1
                case 2: return new WallEdge(SouthEast, NorthEast);   // east edge, x = tileX + 1
                default: return new WallEdge(SouthWest, SouthEast);  // south edge, y = tileY
            }
        }

        /// <summary>Corner indices of the edge drawn for a straight wall.</summary>
        public static void WallEdgeCorners(int rotation, out int a, out int b)
        {
            WallEdge edge = StraightWallEdge(rotation);
            a = edge.A;
            b = edge.B;
        }

        /// <summary>
        /// The two edges of a two-sided wall (config type 2) for a face 0..3.
        /// </summary>
        /// <remarks>
        /// Matches <c>MarkWall(position: 2)</c>, which blocks a corner: rotation 0 blocks
        /// west and north, 1 north and east, 2 east and south, 3 south and west. In straight
        /// wall edge numbering that is {rotation, rotation + 1 mod 4}.
        /// </remarks>
        public static void DoubleWallEdges(int rotation, out WallEdge first, out WallEdge second)
        {
            int r = rotation & 3;
            first = StraightWallEdge(r);
            second = StraightWallEdge((r + 1) & 3);
        }

        /// <summary>
        /// Diagonal of a diagonal wall (config type 1 or 3) for a face 0..3.
        /// </summary>
        /// <remarks>
        /// The diagonal runs through the corner whose diagonal squeeze collision blocks (see
        /// <see cref="DiagonalWallBlockedCorner"/>) and the opposite corner of the tile.
        /// </remarks>
        public static WallEdge DiagonalWallEdge(int rotation)
        {
            switch (rotation & 3)
            {
                case 0: return new WallEdge(NorthWest, SouthEast);
                case 1: return new WallEdge(NorthEast, SouthWest);
                case 2: return new WallEdge(SouthEast, NorthWest);
                default: return new WallEdge(SouthWest, NorthEast);
            }
        }

        /// <summary>
        /// Corner of the tile whose diagonal step is blocked by a diagonal wall.
        /// </summary>
        /// <remarks>
        /// Matches <c>MarkWall(position: 1 or 3)</c>: rotation 0 blocks the step to the
        /// north-west neighbour (shared corner (x, y+1)), 1 to the north-east (x+1, y+1),
        /// 2 to the south-east (x+1, y), 3 to the south-west (x, y).
        /// </remarks>
        public static int DiagonalWallBlockedCorner(int rotation)
        {
            switch (rotation & 3)
            {
                case 0: return NorthWest;
                case 1: return NorthEast;
                case 2: return SouthEast;
                default: return SouthWest;
            }
        }
    }
}
