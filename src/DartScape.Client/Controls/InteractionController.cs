using System;
using System.Collections.Generic;
using System.Drawing;
using DartScape.Client.Rendering;

namespace DartScape.Client.Controls
{
    /// <summary>What the mouse pointer should look like.</summary>
    public enum CursorKind
    {
        /// <summary>Plain arrow: bare ground, or nothing to do.</summary>
        Default = 0,

        /// <summary>Pointing hand: talk, pick up, use, open.</summary>
        Hand,

        /// <summary>Crosshair: an attack is the default action.</summary>
        Attack
    }

    /// <summary>
    /// Owns everything about pointing at the world: the hover highlight, the cursor shape,
    /// the context menu, the click marker and the predicted path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The feedback is the feature here. A click that produces no visible acknowledgement is
    /// indistinguishable from a click that was lost, so every gesture leaves a trace: a tile
    /// outline under the cursor, a pulsing marker where the click landed, a red cross when the
    /// destination cannot be reached, and dots along the route the player is about to take.
    /// </para>
    /// <para>
    /// This class does not draw and does not know about WinForms. It is handed a canvas point
    /// and the projection from the frame that was just drawn, and it returns state; the window
    /// maps that to a <see cref="System.Windows.Forms.Cursor"/> and the renderer maps it to
    /// pixels.
    /// </para>
    /// </remarks>
    public sealed class InteractionController
    {
        /// <summary>How long a click marker stays on screen.</summary>
        public const double MarkerLifetimeSeconds = 1.0;

        private readonly ClientWorld _world;
        private readonly Func<int, int, bool> _canReach;

        private int _reachTileX = int.MinValue;
        private int _reachTileY = int.MinValue;
        private int _reachFromX = int.MinValue;
        private int _reachFromY = int.MinValue;
        private bool _reachBlocked;

        private bool _markerVisible;
        private int _markerX;
        private int _markerY;
        private bool _markerBlocked;
        private long _markerAtMs;

        public InteractionController(ClientWorld world, Func<int, int, bool> canReach)
        {
            if (world == null) throw new ArgumentNullException("world");

            _world = world;
            _canReach = canReach;
        }

        /// <summary>True when the cursor is inside the world view.</summary>
        public bool HoverInside { get; private set; }

        /// <summary>Tile under the cursor.</summary>
        public int HoverTileX { get; private set; }

        /// <summary>Tile under the cursor.</summary>
        public int HoverTileY { get; private set; }

        /// <summary>True when the hovered tile is not reachable from the player.</summary>
        public bool HoverBlocked { get; private set; }

        /// <summary>The NPC or player under the cursor, or null.</summary>
        public object HoverEntity { get; private set; }

        /// <summary>The action a left click would take, for the status bar.</summary>
        public string HoverAction { get; private set; }

        /// <summary>The cursor shape the window should show.</summary>
        public CursorKind Cursor { get; private set; }

        /// <summary>Open context menu, in display order, or null.</summary>
        public List<MenuEntry> Menu { get; private set; }

        /// <summary>Placement of the open menu, shared with the renderer.</summary>
        public ContextMenuGeometry MenuGeometry { get; private set; }

        /// <summary>True while a context menu is open.</summary>
        public bool MenuOpen
        {
            get { return Menu != null; }
        }

        /// <summary>
        /// Recomputes hover state from the frame that was just drawn.
        /// </summary>
        public void Update(long nowMs, Point canvas, IsoProjection projection, bool insideWorld)
        {
            if (!insideWorld || _world.Me == null)
            {
                HoverInside = false;
                HoverEntity = null;
                HoverAction = null;
                Cursor = CursorKind.Default;
                return;
            }

            int tileX, tileY;
            projection.ScreenToTile(canvas.X, canvas.Y, out tileX, out tileY);

            HoverInside = true;
            HoverTileX = tileX;
            HoverTileY = tileY;
            HoverEntity = _world.EntityAt(canvas.X, canvas.Y);

            List<MenuEntry> menu = BuildWorldMenu(canvas, projection);
            HoverAction = menu.Count > 0 ? menu[0].Text : null;
            Cursor = CursorFor(menu.Count > 0 ? menu[0] : null);

            UpdateReachability(tileX, tileY);
        }

        /// <summary>Clears hover state, used when the pointer leaves the window.</summary>
        public void ClearHover()
        {
            HoverInside = false;
            HoverEntity = null;
            HoverAction = null;
            Cursor = CursorKind.Default;
        }

        /// <summary>Builds the world menu for a canvas point.</summary>
        public List<MenuEntry> BuildWorldMenu(Point canvas, IsoProjection projection)
        {
            object entity = _world.EntityAt(canvas.X, canvas.Y);

            return WorldInteraction.BuildWorldMenu(_world, entity, canvas.X, canvas.Y, projection);
        }

        /// <summary>Opens a menu that the caller has already measured.</summary>
        public void OpenMenu(List<MenuEntry> entries, ContextMenuGeometry geometry)
        {
            Menu = entries;
            MenuGeometry = geometry;
            HoverAction = entries != null && entries.Count > 0 ? entries[0].Text : null;
        }

        /// <summary>Closes the menu without acting on it.</summary>
        public void CloseMenu()
        {
            Menu = null;
            MenuGeometry = default(ContextMenuGeometry);
        }

        /// <summary>The row under a canvas point, or -1.</summary>
        public int MenuRowAt(int x, int y)
        {
            return MenuOpen ? MenuGeometry.RowAt(x, y) : -1;
        }

        /// <summary>Records where a click was aimed so it can be acknowledged on screen.</summary>
        public void MarkDestination(int tileX, int tileY, bool blocked, long nowMs)
        {
            _markerVisible = true;
            _markerX = tileX;
            _markerY = tileY;
            _markerBlocked = blocked;
            _markerAtMs = nowMs;
        }

        /// <summary>Removes the click marker.</summary>
        public void ClearMarker()
        {
            _markerVisible = false;
        }

        /// <summary>Builds the per-frame overlay the renderer draws.</summary>
        public WorldOverlay BuildOverlay(long nowMs)
        {
            var overlay = new WorldOverlay
            {
                HoverVisible = HoverInside,
                HoverTileX = HoverTileX,
                HoverTileY = HoverTileY,
                HoverBlocked = HoverBlocked,
                HoverEntity = HoverEntity,
                Path = _world.LocalPath
            };

            if (_markerVisible)
            {
                double age = (nowMs - _markerAtMs) / 1000.0;

                if (age >= 0 && age < MarkerLifetimeSeconds)
                {
                    overlay.MarkerVisible = true;
                    overlay.MarkerTileX = _markerX;
                    overlay.MarkerTileY = _markerY;
                    overlay.MarkerBlocked = _markerBlocked;
                    overlay.MarkerAgeSeconds = age;
                }
                else
                {
                    _markerVisible = false;
                }
            }

            return overlay;
        }

        /// <summary>
        /// Maps the default menu entry to a cursor shape.
        /// </summary>
        public static CursorKind CursorFor(MenuEntry entry)
        {
            if (entry == null) return CursorKind.Default;

            switch (entry.Kind)
            {
                case MenuKind.NpcAction:
                case MenuKind.PlayerAction:
                    return entry.Text != null && entry.Text.StartsWith("Attack", StringComparison.Ordinal)
                        ? CursorKind.Attack
                        : CursorKind.Hand;

                case MenuKind.Pickup:
                case MenuKind.InventoryAction:
                case MenuKind.DropInventory:
                case MenuKind.Examine:
                    return CursorKind.Hand;

                default:
                    return CursorKind.Default;
            }
        }

        /// <summary>
        /// Caches whether the hovered tile is reachable.
        /// </summary>
        /// <remarks>
        /// Reachability is a breadth-first search over the collision window, which is far too
        /// expensive to run every frame. It is recomputed only when the cursor changes tile or
        /// the player has stepped, which is exactly when the answer can change.
        /// </remarks>
        private void UpdateReachability(int tileX, int tileY)
        {
            if (_canReach == null)
            {
                HoverBlocked = false;
                return;
            }

            bool sameTile = tileX == _reachTileX && tileY == _reachTileY;
            bool sameOrigin = _world.MyX == _reachFromX && _world.MyY == _reachFromY;

            if (sameTile && sameOrigin) 
            {
                HoverBlocked = _reachBlocked;
                return;
            }

            _reachTileX = tileX;
            _reachTileY = tileY;
            _reachFromX = _world.MyX;
            _reachFromY = _world.MyY;
            _reachBlocked = !_canReach(tileX, tileY);

            HoverBlocked = _reachBlocked;
        }
    }
}
