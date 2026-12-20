using System;
using System.Collections.Generic;
using DartScape.Client.Rendering;
using DartScape.Game.Definitions;

namespace DartScape.Client
{
    /// <summary>What choosing a context-menu entry does.</summary>
    public enum MenuKind
    {
        Cancel,
        Walk,
        NpcAction,
        PlayerAction,
        Pickup,
        InventoryAction,
        DropInventory
    }

    /// <summary>
    /// One context-menu entry.
    /// </summary>
    /// <remarks>
    /// A menu is stored top to bottom in display order, so index zero is both the row drawn
    /// first and the action a plain left click performs. The original keeps the default action
    /// at the highest array index and reverses the array when drawing; storing the list in
    /// display order avoids that reversal in every caller.
    /// </remarks>
    public sealed class MenuEntry
    {
        public string Text = "";
        public MenuKind Kind;

        /// <summary>NPC or player index, depending on <see cref="Kind"/>.</summary>
        public int TargetIndex = -1;

        /// <summary>Zero-based NPC or player option index.</summary>
        public int Option = -1;

        public int ItemId = -1;
        public int Slot = -1;
        public int X;
        public int Y;

        public static MenuEntry Cancel()
        {
            return new MenuEntry { Text = "Cancel", Kind = MenuKind.Cancel };
        }

        public static MenuEntry Walk(int x, int y)
        {
            return new MenuEntry { Text = "Walk here", Kind = MenuKind.Walk, X = x, Y = y };
        }
    }

    /// <summary>
    /// Turns what is under the cursor into the list of actions the player can take.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This mirrors the original's <c>build3dScreenMenu</c>: the menu is built from the
    /// entity whose sprite covers the point, then the ground item on the tile, then the
    /// tile itself. The default entry is the first option, which is option zero of the
    /// cache's action array for an NPC, attack for another player, pick up for a ground
    /// item, and walk for bare ground.
    /// </para>
    /// <para>
    /// The logic lives here rather than inside the window so it can be tested without
    /// creating a form or a message loop.
    /// </para>
    /// </remarks>
    public static class WorldInteraction
    {
        /// <summary>Radians per second the camera turns while Q or E is held.</summary>
        public const double CameraRotateSpeed = 2.6;

        /// <summary>Radians per canvas pixel while the middle mouse button is dragged.</summary>
        public const double CameraDragSpeed = 0.012;

        /// <summary>The eight tile directions a keyboard step can pick from.</summary>
        private static readonly int[][] Directions8 =
        {
            new[] { 1, 0 }, new[] { -1, 0 }, new[] { 0, 1 }, new[] { 0, -1 },
            new[] { 1, 1 }, new[] { 1, -1 }, new[] { -1, 1 }, new[] { -1, -1 }
        };

        /// <summary>Normalises an angle to the range [0, 2*pi).</summary>
        public static double WrapAngle(double angle)
        {
            const double FullTurn = Math.PI * 2.0;

            angle %= FullTurn;
            if (angle < 0) angle += FullTurn;
            return angle;
        }

        /// <summary>
        /// Converts one step of screen-space movement to the world tile step that appears
        /// closest to that direction for the current camera angle.
        /// </summary>
        /// <remarks>
        /// Screen-space intent (up, down, left, right, or a diagonal) is not the same as a
        /// world direction once the isometric squash and the camera angle are involved. Each
        /// of the eight world steps is projected through the current camera and the one whose
        /// on-screen direction points most nearly the same way wins. That keeps W meaning
        /// "up the screen" at every camera angle and zoom instead of moving in whichever
        /// world axis happens to be nearest in world space.
        /// </remarks>
        public static bool TryScreenStep(double cameraAngle, int screenDx, int screenDy,
            out int worldDx, out int worldDy)
        {
            worldDx = 0;
            worldDy = 0;

            if (screenDx == 0 && screenDy == 0) return false;

            double targetLength = Math.Sqrt(screenDx * (double)screenDx + screenDy * (double)screenDy);
            double bestDot = double.NegativeInfinity;

            for (int i = 0; i < Directions8.Length; i++)
            {
                int dx = Directions8[i][0];
                int dy = Directions8[i][1];

                double vx, vy;
                IsoProjection.Rotate(dx, dy, cameraAngle, out vx, out vy);

                // On-screen direction of this world step, without the pixel scale: the scale
                // is uniform and cancels out of the direction comparison.
                double sx = (vx - vy) * IsoProjection.HalfWidth;
                double sy = (vx + vy) * IsoProjection.HalfHeight;

                double length = Math.Sqrt(sx * sx + sy * sy);
                if (length < 1e-9) continue;

                double dot = (sx * screenDx + sy * screenDy) / (length * targetLength);
                if (dot > bestDot)
                {
                    bestDot = dot;
                    worldDx = dx;
                    worldDy = dy;
                }
            }

            return worldDx != 0 || worldDy != 0;
        }

        /// <summary>Display name of an item id, falling back to a readable placeholder.</summary>
        public static string ItemName(int itemId)
        {
            ItemDefinition definition = DefinitionLoader.Item(itemId);
            if (definition != null && !string.IsNullOrEmpty(definition.Name) && definition.Name != "null")
            {
                return definition.Name;
            }

            return "item " + itemId;
        }

        /// <summary>
        /// Builds the world context menu for a canvas point.
        /// </summary>
        /// <param name="entity">
        /// The entity returned by <see cref="ClientWorld.EntityAt"/> for the same point, or
        /// <c>null</c>. Passed in rather than looked up here because the hit rectangles only
        /// cover the rectangle the renderer recorded.
        /// </param>
        public static List<MenuEntry> BuildWorldMenu(ClientWorld world, object entity, int screenX,
            int screenY, IsoProjection projection)
        {
            var entries = new List<MenuEntry>(6);
            if (world == null) return entries;

            int tileX, tileY;
            projection.ScreenToTile(screenX, screenY, out tileX, out tileY);

            ClientNpc npc = entity as ClientNpc;
            if (npc != null)
            {
                world.EnsureNpcActions(npc);
                string name = string.IsNullOrEmpty(npc.Name) ? "NPC" : npc.Name;

                if (npc.Actions != null)
                {
                    for (int i = 0; i < npc.Actions.Length; i++)
                    {
                        if (string.IsNullOrEmpty(npc.Actions[i])) continue;

                        entries.Add(new MenuEntry
                        {
                            Text = npc.Actions[i] + " " + name,
                            Kind = MenuKind.NpcAction,
                            TargetIndex = npc.Index,
                            Option = i,
                            X = npc.X,
                            Y = npc.Y
                        });
                    }
                }

                if (entries.Count == 0)
                {
                    // No cache definition on this client: the server still has one and treats
                    // option zero as the default action, so send that and label it plausibly.
                    entries.Add(new MenuEntry
                    {
                        Text = (npc.CombatLevel > 0 ? "Attack " : "Talk-to ") + name,
                        Kind = MenuKind.NpcAction,
                        TargetIndex = npc.Index,
                        Option = 0,
                        X = npc.X,
                        Y = npc.Y
                    });
                }

                entries.Add(MenuEntry.Walk(tileX, tileY));
                entries.Add(MenuEntry.Cancel());
                return entries;
            }

            ClientPlayer player = entity as ClientPlayer;
            if (player != null && !player.IsLocal)
            {
                string label = string.IsNullOrEmpty(player.Name) ? "Player" : player.Name;
                if (player.CombatLevel > 0) label += " (level-" + player.CombatLevel + ")";

                entries.Add(new MenuEntry
                {
                    Text = "Attack " + label,
                    Kind = MenuKind.PlayerAction,
                    TargetIndex = player.Index,
                    Option = 0,
                    X = player.X,
                    Y = player.Y
                });

                entries.Add(MenuEntry.Walk(tileX, tileY));
                entries.Add(MenuEntry.Cancel());
                return entries;
            }

            ClientGroundItem ground = world.GroundItemAt(tileX, tileY, world.MyPlane);
            if (ground != null)
            {
                entries.Add(new MenuEntry
                {
                    Text = "Pick up " + ItemName(ground.ItemId),
                    Kind = MenuKind.Pickup,
                    ItemId = ground.ItemId,
                    X = tileX,
                    Y = tileY
                });

                entries.Add(MenuEntry.Walk(tileX, tileY));
                entries.Add(MenuEntry.Cancel());
                return entries;
            }

            entries.Add(MenuEntry.Walk(tileX, tileY));
            entries.Add(MenuEntry.Cancel());
            return entries;
        }

        /// <summary>
        /// Builds the context menu for an inventory slot: the item's first action and Drop.
        /// </summary>
        /// <returns>An empty list when the slot holds nothing.</returns>
        public static List<MenuEntry> BuildInventoryMenu(ClientWorld world, int slot)
        {
            var entries = new List<MenuEntry>(4);
            if (world == null) return entries;
            if (slot < 0 || slot >= world.Inventory.Length) return entries;

            ClientWorld.ItemSlot item = world.Inventory[slot];
            if (item.IsEmpty) return entries;

            string name = ItemName(item.Id);

            string action = "Use";
            ItemDefinition definition = DefinitionLoader.Item(item.Id);
            if (definition != null && definition.InventoryActions != null)
            {
                for (int i = 0; i < definition.InventoryActions.Length; i++)
                {
                    if (!string.IsNullOrEmpty(definition.InventoryActions[i]))
                    {
                        action = definition.InventoryActions[i];
                        break;
                    }
                }
            }

            entries.Add(new MenuEntry
            {
                Text = action + " " + name,
                Kind = MenuKind.InventoryAction,
                ItemId = item.Id,
                Slot = slot
            });

            entries.Add(new MenuEntry
            {
                Text = "Drop " + name,
                Kind = MenuKind.DropInventory,
                ItemId = item.Id,
                Slot = slot
            });

            entries.Add(MenuEntry.Cancel());
            return entries;
        }
    }
}
