using System.Collections.Generic;
using DartScape.Game;

namespace DartScape.Client.Rendering
{
    /// <summary>
    /// Everything the renderer needs on top of the terrain: what the cursor is over, where the
    /// last click landed and which tiles are still queued.
    /// </summary>
    /// <remarks>
    /// This is a plain data bag filled by the interaction controller and read by the world
    /// renderer. Keeping it separate from <see cref="ClientWorld"/> means the renderer never
    /// has to guess whether a highlight is stale, and the overlay can be rebuilt per frame
    /// without touching world state.
    /// </remarks>
    public sealed class WorldOverlay
    {
        /// <summary>True when the cursor is inside the world view.</summary>
        public bool HoverVisible;

        /// <summary>Tile under the cursor.</summary>
        public int HoverTileX;
        public int HoverTileY;

        /// <summary>True when the hovered tile cannot be reached from where the player stands.</summary>
        public bool HoverBlocked;

        /// <summary>The NPC or player under the cursor, or null.</summary>
        public object HoverEntity;

        /// <summary>True while a click marker should be drawn.</summary>
        public bool MarkerVisible;

        /// <summary>Tile the last click was aimed at.</summary>
        public int MarkerTileX;
        public int MarkerTileY;

        /// <summary>True when the last click landed somewhere unreachable.</summary>
        public bool MarkerBlocked;

        /// <summary>Seconds since the marker was placed.</summary>
        public double MarkerAgeSeconds;

        /// <summary>Remaining predicted path, excluding the tile the player is on.</summary>
        public List<Position> Path;
    }
}
