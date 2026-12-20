using System;
using System.Collections.Generic;
using DartScape.Client;
using DartScape.Client.Rendering;
using DartScape.Game;

namespace DartScape.Tests
{
    /// <summary>
    /// Tests for the reworked camera, keyboard walking and world interaction.
    /// </summary>
    /// <remarks>
    /// These cover the parts that are easy to get subtly wrong and impossible to eyeball:
    /// the projection inverse at arbitrary rotation and zoom, keyboard direction mapping
    /// through the isometric matrix, and the order of entries in the context menu.
    /// </remarks>
    public static class ClientControlTests
    {
        public static void Run()
        {
            Harness.Section("Client controls and camera");

            Harness.Test("rotation stays in one turn", () =>
            {
                Harness.Near(0.0, WorldInteraction.WrapAngle(0), 1e-9, "zero");
                Harness.Near(0.0, WorldInteraction.WrapAngle(Math.PI * 2), 1e-9, "a full turn wraps to zero");
                Harness.Near(Math.PI, WorldInteraction.WrapAngle(-Math.PI), 1e-9, "negative angle wraps forward");
                Harness.True(WorldInteraction.WrapAngle(-0.5) > 0, "negative input is normalised");
            });

            Harness.Test("zoom is clamped to the supported range", () =>
            {
                var world = new ClientWorld();

                world.AdjustZoom(10);
                Harness.Near(ClientWorld.MaxZoom, world.CameraZoom, 1e-9, "upper clamp");

                world.AdjustZoom(-100);
                Harness.Near(ClientWorld.MinZoom, world.CameraZoom, 1e-9, "lower clamp");

                world.AdjustZoom(0.1);
                Harness.True(world.CameraZoom > ClientWorld.MinZoom, "a normal step moves off the clamp");

                Harness.Near(ClientWorld.MinZoom, ClientWorld.ClampZoom(0.01), 1e-9, "static clamp low");
                Harness.Near(ClientWorld.MaxZoom, ClientWorld.ClampZoom(99), 1e-9, "static clamp high");
                Harness.Near(1.0, ClientWorld.ClampZoom(1.0), 1e-9, "in range passes through");
            });

            Harness.Test("keyboard steps point where the screen says, at any camera angle", () =>
            {
                // At the default camera, W walks up the screen. In the isometric grid that is
                // the diagonal (-1,-1); D walks right on screen, which is (1,-1).
                int dx, dy;

                Harness.True(WorldInteraction.TryScreenStep(0, 0, -1, out dx, out dy), "W resolves");
                Harness.Equal(-1, dx, "W world x");
                Harness.Equal(-1, dy, "W world y");

                Harness.True(WorldInteraction.TryScreenStep(0, 1, 0, out dx, out dy), "D resolves");
                Harness.Equal(1, dx, "D world x");
                Harness.Equal(-1, dy, "D world y");

                Harness.True(WorldInteraction.TryScreenStep(0, -1, 0, out dx, out dy), "A resolves");
                Harness.Equal(-1, dx, "A world x");
                Harness.Equal(1, dy, "A world y");

                Harness.True(WorldInteraction.TryScreenStep(0, 0, 1, out dx, out dy), "S resolves");
                Harness.Equal(1, dx, "S world x");
                Harness.Equal(1, dy, "S world y");

                // The chosen step's projected screen direction must point the way we asked at
                // any camera angle, not just the axis-aligned ones.
                int[] screenDirs = { 0, -1, 1, 0, 0, 1, -1, 0 };
                for (int i = 0; i < 16; i++)
                {
                    double angle = i * Math.PI / 8.0;

                    for (int d = 0; d < 4; d++)
                    {
                        int sx = screenDirs[d * 2];
                        int sy = screenDirs[d * 2 + 1];
                        Harness.True(WorldInteraction.TryScreenStep(angle, sx, sy, out dx, out dy),
                            "direction resolves at angle " + i);

                        double vx, vy;
                        IsoProjection.Rotate(dx, dy, angle, out vx, out vy);
                        double csx = (vx - vy) * IsoProjection.HalfWidth;
                        double csy = (vx + vy) * IsoProjection.HalfHeight;
                        double length = Math.Sqrt(csx * csx + csy * csy);

                        double dot = (csx * sx + csy * sy) / length;
                        Harness.True(dot > 0.7, "the chosen step points on screen at angle " + i + " (dot " + dot + ")");
                    }
                }

                Harness.False(WorldInteraction.TryScreenStep(0, 0, 0, out dx, out dy), "zero input has no step");
            });

            Harness.Test("the camera sits in the centre of the view at any angle and zoom", () =>
            {
                double[] angles = { 0, 0.4, Math.PI / 4, Math.PI / 2, 2.1, Math.PI };
                double[] zooms = { 0.7, 1.0, 1.4 };

                foreach (double angle in angles)
                {
                    foreach (double zoom in zooms)
                    {
                        IsoProjection projection = IsoProjection.Create(0, 0, 575, 351, 3222.35, 3218.8, angle, zoom);

                        double height = Terrain.SmoothHeight(3222.35, 3218.8);
                        int sx, sy;
                        projection.Project(3222.35, 3218.8, height, out sx, out sy);

                        Harness.True(Math.Abs(sx - 287) <= 1, "camera world point lands at view centre x, got " + sx);
                        Harness.True(Math.Abs(sy - 175) <= 1, "camera world point lands at view centre y, got " + sy);
                    }
                }
            });

            Harness.Test("clicking the tile under the cursor finds that tile at any angle and zoom", () =>
            {
                // Find a flat sea tile (all four corners at zero) so height refinement is a
                // no-op and the round trip is exact.
                int tileX = 3000;
                int tileY = 3000;
                while (!IsFlatWater(tileX, tileY)) tileX++;

                double[] angles = { 0, 0.3, Math.PI / 4, Math.PI / 2, 2.4, Math.PI };
                double[] zooms = { 0.7, 1.0, 1.6 };

                foreach (double angle in angles)
                {
                    foreach (double zoom in zooms)
                    {
                        // Centre the camera on the tile so it is inside the viewport at any angle.
                        IsoProjection projection = IsoProjection.Create(0, 0, 575, 351,
                            tileX + 0.5, tileY + 0.5, angle, zoom);

                        int sx, sy;
                        projection.Project(tileX + 0.5, tileY + 0.5, 0, out sx, out sy);

                        // Only assert when the point is inside the viewport.
                        if (sx < 0 || sx >= 575 || sy < 0 || sy >= 351) continue;

                        int foundX, foundY;
                        projection.ScreenToTile(sx, sy, out foundX, out foundY);

                        Harness.Equal(tileX, foundX, "tile x at angle " + angle + " zoom " + zoom);
                        Harness.Equal(tileY, foundY, "tile y at angle " + angle + " zoom " + zoom);
                    }
                }
            });

            Harness.Test("a minimap click maps to the tile the minimap draws there", () =>
            {
                var world = new ClientWorld();
                world.MyX = 3222;
                world.MyY = 3218;
                world.CameraAngle = 0;

                int tx, ty;
                Harness.True(WorldRenderer.MinimapToTile(world, 100, 20, 144, 172, 92, out tx, out ty), "centre maps");
                Harness.Equal(3222, tx, "centre x is the player");
                Harness.Equal(3218, ty, "centre y is the player");

                int ppt = WorldRenderer.MinimapTileSize(144);
                Harness.True(WorldRenderer.MinimapToTile(world, 100, 20, 144, 172 + 3 * ppt + 1, 92, out tx, out ty),
                    "right of centre maps");
                Harness.Equal(3225, tx, "three cells right is three tiles east at zero angle");
                Harness.Equal(3218, ty, "and the same y");

                // At a quarter turn the map rotates with the camera: the same map cell is a
                // world offset that went through Unrotate, not the raw dx/dy.
                world.CameraAngle = Math.PI / 2;
                Harness.True(WorldRenderer.MinimapToTile(world, 100, 20, 144, 172 + 3 * ppt + 1, 92, out tx, out ty),
                    "right of centre maps rotated");
                Harness.Equal(3222, tx, "rotated: map x becomes world y");
                Harness.Equal(3221, ty, "rotated: map y becomes world x");

                Harness.False(WorldRenderer.MinimapToTile(world, 100, 20, 144, 10, 10, out tx, out ty),
                    "a point outside the minimap is rejected");
            });

            Harness.Test("the world menu defaults to the first NPC action and lists the rest", () =>
            {
                var world = new ClientWorld();
                ClientPlayer me = NewLocalPlayer(world);

                var npc = new ClientNpc
                {
                    Index = 100,
                    Name = "Man",
                    X = 3223,
                    Y = 3218,
                    LastX = 3223,
                    LastY = 3218,
                    Actions = new[] { "Talk-to", null, "Pickpocket", null, null }
                };
                world.Npcs[npc.Index] = npc;

                IsoProjection projection = IsoProjection.Create(0, 0, 575, 351, me.X, me.Y, 0, 1.0);

                List<MenuEntry> menu = WorldInteraction.BuildWorldMenu(world, npc, 280, 170, projection);

                Harness.Equal(5, menu.Count, "two actions, examine, walk, cancel");
                Harness.Equal("Talk-to Man", menu[0].Text, "first option is the default");
                Harness.True(menu[0].Kind == MenuKind.NpcAction, "default kind");
                Harness.Equal(100, menu[0].TargetIndex, "npc index");
                Harness.Equal(0, menu[0].Option, "option zero");

                Harness.Equal("Pickpocket Man", menu[1].Text, "second non-empty option");
                Harness.Equal(2, menu[1].Option, "option keeps its cache index");

                Harness.True(menu[2].Kind == MenuKind.Examine, "examine is offered for an NPC");
                Harness.Equal("Examine Man", menu[2].Text, "examine label");
                Harness.True(menu[2].ExamineText.Length > 0, "examine carries a description");
                Harness.Equal(3223, menu[2].X, "examine knows the NPC tile x");
                Harness.Equal(3218, menu[2].Y, "examine knows the NPC tile y");

                Harness.Equal("Walk here", menu[3].Text, "walk entry");
                Harness.True(menu[3].Kind == MenuKind.Walk, "walk kind");
                Harness.Equal("Cancel", menu[4].Text, "cancel is last");
                Harness.True(menu[4].Kind == MenuKind.Cancel, "cancel kind");
            });

            Harness.Test("an NPC without cache actions still yields a usable default", () =>
            {
                var world = new ClientWorld();
                ClientPlayer me = NewLocalPlayer(world);

                var npc = new ClientNpc
                {
                    Index = 101,
                    Name = "Guard",
                    CombatLevel = 21,
                    X = 3223,
                    Y = 3218,
                    LastX = 3223,
                    LastY = 3218,
                    Actions = new string[5]
                };
                world.Npcs[npc.Index] = npc;

                IsoProjection projection = IsoProjection.Create(0, 0, 575, 351, me.X, me.Y, 0, 1.0);
                List<MenuEntry> menu = WorldInteraction.BuildWorldMenu(world, npc, 280, 170, projection);

                Harness.Equal("Attack Guard", menu[0].Text, "combat NPC fallback label");
                Harness.True(menu[0].Kind == MenuKind.NpcAction, "fallback kind");
                Harness.Equal(0, menu[0].Option, "fallback option zero");
            });

            Harness.Test("another player gets an attack option; the local player is just ground", () =>
            {
                var world = new ClientWorld();
                ClientPlayer me = NewLocalPlayer(world);

                var other = new ClientPlayer
                {
                    Index = 5,
                    Name = "Bob",
                    CombatLevel = 42,
                    X = 3223,
                    Y = 3218,
                    LastX = 3223,
                    LastY = 3218
                };
                world.Players[other.Index] = other;

                IsoProjection projection = IsoProjection.Create(0, 0, 575, 351, me.X, me.Y, 0, 1.0);

                List<MenuEntry> menu = WorldInteraction.BuildWorldMenu(world, other, 280, 170, projection);
                Harness.Equal("Attack Bob (level-42)", menu[0].Text, "player default action");
                Harness.True(menu[0].Kind == MenuKind.PlayerAction, "player action kind");
                Harness.Equal(5, menu[0].TargetIndex, "player index");

                List<MenuEntry> own = WorldInteraction.BuildWorldMenu(world, me, 280, 170, projection);
                Harness.Equal("Walk here", own[0].Text, "clicking yourself walks");
                Harness.True(own[0].Kind == MenuKind.Walk, "own player is not attackable");
            });

            Harness.Test("a ground item is picked by default and walking stays an option", () =>
            {
                var world = new ClientWorld();
                ClientPlayer me = NewLocalPlayer(world);

                // The tile just south-east of the camera is unambiguous at zero rotation.
                world.GroundItems.Add(new ClientGroundItem
                {
                    ItemId = 995,
                    Amount = 12,
                    X = 3223,
                    Y = 3218,
                    Plane = 0
                });

                IsoProjection projection = IsoProjection.Create(0, 0, 575, 351, me.X, me.Y, 0, 1.0);

                // Project the centre of the item's tile at the height the renderer draws it
                // at (the smooth terrain height), then verify the click menu picks it up.
                int sx, sy;
                projection.Project(3223.5, 3218.5, Terrain.SmoothHeight(3223.5, 3218.5), out sx, out sy);

                List<MenuEntry> menu = WorldInteraction.BuildWorldMenu(world, null, sx, sy, projection);

                Harness.True(menu[0].Kind == MenuKind.Pickup, "default action is pickup");
                Harness.True(menu[0].Text.StartsWith("Pick up ", StringComparison.Ordinal), "pickup label");
                Harness.Equal(995, menu[0].ItemId, "item id");
                Harness.Equal(3223, menu[0].X, "item x");
                Harness.Equal(3218, menu[0].Y, "item y");
                Harness.True(menu[1].Kind == MenuKind.Examine, "examine is offered for a ground item");
                Harness.Equal("Examine item 995", menu[1].Text, "examine label without cache definitions");
                Harness.Equal("Walk here", menu[2].Text, "walk stays available");
                Harness.Equal("Cancel", menu[3].Text, "cancel last");

                List<MenuEntry> empty = WorldInteraction.BuildWorldMenu(world, null, 0, 0, projection);
                Harness.Equal("Walk here", empty[0].Text, "bare ground walks");
                Harness.True(empty[0].Kind == MenuKind.Walk, "bare ground kind");
            });

            Harness.Test("the inventory menu offers the item action, Drop and Examine", () =>
            {
                var world = new ClientWorld();
                world.Inventory[3] = new ClientWorld.ItemSlot { Id = 995, Amount = 10 };

                List<MenuEntry> menu = WorldInteraction.BuildInventoryMenu(world, 3);

                Harness.Equal(4, menu.Count, "action, drop, examine, cancel");
                Harness.True(menu[0].Kind == MenuKind.InventoryAction, "default is the item action");
                Harness.Equal(3, menu[0].Slot, "slot");
                Harness.Equal(995, menu[0].ItemId, "item id");
                Harness.Equal("Drop item 995", menu[1].Text, "drop label without cache definitions");
                Harness.True(menu[1].Kind == MenuKind.DropInventory, "drop kind");
                Harness.True(menu[2].Kind == MenuKind.Examine, "examine is offered for an inventory item");
                Harness.Equal("Examine item 995", menu[2].Text, "inventory examine label");
                Harness.True(menu[3].Kind == MenuKind.Cancel, "cancel last");

                List<MenuEntry> empty = WorldInteraction.BuildInventoryMenu(world, 4);
                Harness.Equal(0, empty.Count, "an empty slot has no menu");
            });

            Harness.Test("the pause overlay buttons do not overlap and hit their own labels", () =>
            {
                PauseLayout layout = PauseLayout.For(GameWindow.CanvasWidth, GameWindow.CanvasHeight);

                Harness.True(layout.Hit(CentreX(layout.Resume), CentreY(layout.Resume)) == PauseAction.Resume, "resume");
                Harness.True(layout.Hit(CentreX(layout.Options), CentreY(layout.Options)) == PauseAction.Options, "options");
                Harness.True(layout.Hit(CentreX(layout.Logout), CentreY(layout.Logout)) == PauseAction.Logout, "logout");
                Harness.True(layout.Hit(CentreX(layout.Quit), CentreY(layout.Quit)) == PauseAction.Quit, "quit");
                Harness.True(layout.Hit(layout.Panel.X + 2, layout.Panel.Y + 2) == PauseAction.None, "title area");

                LoginRect[] buttons = { layout.Resume, layout.Options, layout.Logout, layout.Quit };
                for (int i = 0; i < buttons.Length; i++)
                {
                    Harness.True(buttons[i].X >= layout.Panel.X && buttons[i].X + buttons[i].Width <= layout.Panel.X + layout.Panel.Width,
                        "button " + i + " is inside the panel horizontally");
                    Harness.True(buttons[i].Y >= layout.Panel.Y && buttons[i].Y + buttons[i].Height <= layout.Panel.Y + layout.Panel.Height,
                        "button " + i + " is inside the panel vertically");

                    for (int j = i + 1; j < buttons.Length; j++)
                    {
                        Harness.False(Overlaps(buttons[i], buttons[j]), "buttons " + i + " and " + j + " do not overlap");
                    }
                }
            });

            Harness.Test("the options tab controls sit inside the sidebar and do not overlap", () =>
            {
                OptionsLayout layout = OptionsLayout.For(GameWindow.CanvasWidth - Hud.SidebarWidth);
                int sidebarX = GameWindow.CanvasWidth - Hud.SidebarWidth;

                LoginRect[] controls =
                {
                    layout.RunToggle, layout.ZoomMinus, layout.ZoomValue, layout.ZoomPlus,
                    layout.FaceNorth, layout.ShowFps
                };

                for (int i = 0; i < controls.Length; i++)
                {
                    Harness.True(controls[i].X >= sidebarX, "control " + i + " starts inside the sidebar");
                    Harness.True(controls[i].X + controls[i].Width <= sidebarX + Hud.SidebarWidth, "control " + i + " fits");
                    Harness.True(controls[i].Y >= 26, "control " + i + " is below the tab strip");

                    for (int j = i + 1; j < controls.Length; j++)
                    {
                        Harness.False(Overlaps(controls[i], controls[j]), "controls " + i + " and " + j + " do not overlap");
                    }
                }
            });

            Harness.Test("the context menu geometry picks exactly the row it drew", () =>
            {
                using (var text = new FontRenderer())
                {
                    var hud = new Hud(text);
                    var entries = new List<MenuEntry>
                    {
                        new MenuEntry { Text = "Talk-to Man", Kind = MenuKind.NpcAction },
                        MenuEntry.Walk(3223, 3218),
                        MenuEntry.Cancel()
                    };

                    ContextMenuGeometry g = hud.MeasureContextMenu(entries, 300, 120,
                        GameWindow.CanvasWidth, GameWindow.CanvasHeight);

                    Harness.True(g.X >= 4 && g.Y >= 4, "inside the canvas top-left");
                    Harness.True(g.X + g.Width <= GameWindow.CanvasWidth - 4, "inside the canvas right");
                    Harness.True(g.Y + g.Height <= GameWindow.CanvasHeight - 4, "inside the canvas bottom");

                    for (int i = 0; i < entries.Count; i++)
                    {
                        LoginRect row = g.RowRect(i);
                        Harness.Equal(i, g.RowAt(CentreX(row), CentreY(row)), "row " + i + " is picked at its centre");
                    }

                    Harness.Equal(-1, g.RowAt(g.X + 4, g.Y + 4), "the header picks no row");
                    Harness.Equal(-1, g.RowAt(g.X - 1, g.Y + 40), "outside the menu picks no row");

                    // A menu opened at the bottom-right corner would run off the canvas and
                    // must be slid back inside.
                    ContextMenuGeometry edge = hud.MeasureContextMenu(entries,
                        GameWindow.CanvasWidth - 10, GameWindow.CanvasHeight - 10,
                        GameWindow.CanvasWidth, GameWindow.CanvasHeight);

                    Harness.True(edge.X + edge.Width <= GameWindow.CanvasWidth - 4, "slid left at the right edge");
                    Harness.True(edge.Y + edge.Height <= GameWindow.CanvasHeight - 4, "slid up at the bottom edge");
                }
            });

            Harness.Test("the renderer draws the world at rotated angles and zoom levels", () =>
            {
                var world = new ClientWorld();
                ClientPlayer me = NewLocalPlayer(world);

                world.Npcs[7] = new ClientNpc
                {
                    Index = 7,
                    Name = "Man",
                    X = me.X + 2,
                    Y = me.Y,
                    LastX = me.X + 2,
                    LastY = me.Y
                };

                using (var framebuffer = new Framebuffer(400, 260))
                using (var text = new FontRenderer())
                {
                    var renderer = new WorldRenderer(text);

                    double[] angles = { 0, 0.5, Math.PI / 4, Math.PI / 2, 2.7 };
                    double[] zooms = { 0.7, 1.0, 1.5 };

                    foreach (double angle in angles)
                    {
                        foreach (double zoom in zooms)
                        {
                            world.CameraAngle = angle;
                            world.CameraZoom = zoom;

                            renderer.Draw(framebuffer, world, 0, 0, 400, 260, 0.5);
                            renderer.DrawMinimap(framebuffer, world, 250, 30, 144);

                            Harness.Near(zoom, renderer.LastProjection.Scale, 1e-9, "last projection matches the zoom");
                            Harness.Near(angle, renderer.LastProjection.Angle, 1e-9, "last projection matches the angle");
                        }
                    }
                }
            });
        }

        private static bool IsFlatWater(int tileX, int tileY)
        {
            return Terrain.CornerHeight(tileX, tileY) == 0
                && Terrain.CornerHeight(tileX + 1, tileY) == 0
                && Terrain.CornerHeight(tileX, tileY + 1) == 0
                && Terrain.CornerHeight(tileX + 1, tileY + 1) == 0;
        }

        private static ClientPlayer NewLocalPlayer(ClientWorld world)
        {
            var me = new ClientPlayer
            {
                Index = 1,
                Name = "Tester",
                IsLocal = true,
                X = 3222,
                Y = 3218,
                LastX = 3222,
                LastY = 3218,
                CombatLevel = 3
            };

            world.Players[me.Index] = me;
            world.MyIndex = me.Index;
            world.ForceLocalPosition(me.X, me.Y, 0);
            return me;
        }

        private static int CentreX(LoginRect r)
        {
            return r.X + r.Width / 2;
        }

        private static int CentreY(LoginRect r)
        {
            return r.Y + r.Height / 2;
        }

        private static bool Overlaps(LoginRect a, LoginRect b)
        {
            return a.X < b.X + b.Width && b.X < a.X + a.Width
                && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
        }
    }
}
