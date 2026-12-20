using System;
using System.Collections.Generic;
using DartScape.Client.Rendering;

namespace DartScape.Client.Rendering
{
    /// <summary>
    /// Draws the interface: chat box, sidebar tabs, skill list, inventory and the
    /// connection overlay.
    /// </summary>
    /// <remarks>
    /// The layout follows the original game's proportions — a fixed 765x503 canvas with
    /// the sidebar on the right and the chat box bottom-left — because that is the shape
    /// people recognise, and because a fixed layout means the interface never reflows into
    /// something unreadable at an odd window size. The framebuffer is scaled to the window
    /// instead.
    /// </remarks>
    public sealed class Hud
    {
        /// <summary>Width of the sidebar.</summary>
        public const int SidebarWidth = 190;

        /// <summary>Height of the chat box.</summary>
        public const int ChatHeight = 152;

        private readonly FontRenderer _text;

        private static readonly int PanelBg = Framebuffer.Argb(228, 40, 44, 52);
        private static readonly int PanelEdge = Framebuffer.Argb(255, 78, 84, 96);
        private static readonly int HeaderBg = Framebuffer.Argb(255, 54, 60, 72);
        private static readonly int TextColour = unchecked((int)0xFFE8E8E8);
        private static readonly int MutedColour = unchecked((int)0xFFA0A8B4);
        private static readonly int AccentColour = unchecked((int)0xFFFFD24A);
        private static readonly int ActionColour = unchecked((int)0xFFFFF0B0);
        private static readonly int MenuHoverBg = Framebuffer.Argb(255, 92, 74, 40);

        /// <summary>Names of the sidebar tabs, in display order.</summary>
        public static readonly string[] Tabs = { "Skills", "Inventory", "Equipment", "Magic", "Prayer", "Options" };

        /// <summary>Height of the status bar drawn across the top of the world view.</summary>
        /// <remarks>
        /// The bar is drawn over the world, not beside it, so anything else placed in the
        /// top-left of the view has to start below this. The minimap did not, which is why
        /// the bar appeared to overlap it.
        /// </remarks>
        public const int TopBarHeight = 22;

        /// <summary>Size of the minimap overlay in the corner of the world view.</summary>
        public const int MinimapSize = 144;

        /// <summary>Margin between the minimap and the view edges.</summary>
        public const int MinimapMargin = 6;

        /// <summary>
        /// Rectangle the minimap occupies inside the world view, shared by the renderer and
        /// the input code so a click on the map lands where the map is actually drawn.
        /// </summary>
        public static LoginRect MinimapBounds(int viewWidth)
        {
            return new LoginRect
            {
                X = viewWidth - MinimapSize - MinimapMargin,
                Y = TopBarHeight + MinimapMargin,
                Width = MinimapSize,
                Height = MinimapSize
            };
        }

        /// <summary>Diameter of the clickable run indicator orb.</summary>
        public const int RunOrbSize = 36;

        /// <summary>
        /// Rectangle of the run indicator / toggle tucked under the minimap in the world view.
        /// Shared by the renderer and the click handler, like every other control.
        /// </summary>
        public static LoginRect RunOrbBounds(int viewWidth)
        {
            LoginRect minimap = MinimapBounds(viewWidth);

            return new LoginRect
            {
                X = minimap.X,
                Y = minimap.Bottom + 6,
                Width = 48,
                Height = 54
            };
        }

        public Hud(FontRenderer text)
        {
            _text = text;
        }

        /// <summary>Draws the whole interface.</summary>
        /// <param name="statusLine">Transient text shown in the top bar, such as chat input.</param>
        /// <param name="actionText">
        /// The action a click would perform on whatever is under the cursor, shown top-left
        /// the way the original shows its hover action.
        /// </param>
        public void Draw(Framebuffer target, ClientWorld world, int width, int height, string statusLine,
            string actionText = null)
        {
            DrawChatBox(target, world, 0, height - ChatHeight, width - SidebarWidth, ChatHeight);
            DrawSidebar(target, world, width - SidebarWidth, 0, SidebarWidth, height);
            DrawTopBar(target, world, 0, 0, width - SidebarWidth, TopBarHeight, statusLine, actionText);

            if (world.Me != null) DrawRunOrb(target, world, width - SidebarWidth);
        }

        /// <summary>
        /// Draws the run / walk orb under the minimap: energy percentage, colour by state, and
        /// a label that says which mode a click will switch to.
        /// </summary>
        private void DrawRunOrb(Framebuffer target, ClientWorld world, int viewWidth)
        {
            LoginRect bounds = RunOrbBounds(viewWidth);
            int cx = bounds.X + bounds.Width / 2;
            int cy = bounds.Y + RunOrbSize / 2;

            bool running = world.RunEnabled;
            int energy = world.RunEnergy;

            int edge = running ? AccentColour : PanelEdge;
            int fill = energy <= 0
                ? Framebuffer.Rgb(120, 52, 48)
                : !running
                    ? Framebuffer.Rgb(70, 82, 100)
                    : energy < 2500 ? Framebuffer.Rgb(214, 142, 58) : Framebuffer.Rgb(92, 178, 86);

            target.FillCircle(cx, cy, RunOrbSize / 2 + 1, edge);
            target.FillCircle(cx, cy, RunOrbSize / 2 - 1, Framebuffer.Rgb(16, 20, 26));
            target.FillCircle(cx, cy, RunOrbSize / 2 - 4, fill);

            // Glass highlight, so the orb reads as a button rather than a flat dot.
            target.FillCircle(cx - 4, cy - 6, 3, Framebuffer.Argb(70, 255, 255, 255));

            int percent = (energy + 50) / 100;
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;

            _text.DrawCentred(target, percent + "%", bounds.X, bounds.Y + 12, bounds.Width,
                unchecked((int)0xFFFFFFFF), FontRenderer.Size.Small);

            _text.DrawCentred(target, running ? "Run" : "Walk", bounds.X, bounds.Y + 39, bounds.Width,
                running ? AccentColour : MutedColour, FontRenderer.Size.Small);
        }

        private void DrawTopBar(Framebuffer target, ClientWorld world, int x, int y, int width, int height, string status,
            string actionText)
        {
            target.FillRect(x, y, width, height, HeaderBg);
            target.FillRect(x, y + height - 1, width, 1, PanelEdge);

            if (!string.IsNullOrEmpty(actionText) && string.IsNullOrEmpty(status))
            {
                _text.Draw(target, actionText, x + 8, y + 3, ActionColour, FontRenderer.Size.Small);
            }
            else if (!string.IsNullOrEmpty(status))
            {
                _text.Draw(target, "DartScape", x + 8, y + 3, AccentColour, FontRenderer.Size.Bold);
            }
            else
            {
                // Idle hint strip: compact enough to leave the coordinates on the right room.
                _text.Draw(target, "WASD/click walk  Q/E turn  R run  Enter chat  Esc menu",
                    x + 8, y + 3, MutedColour, FontRenderer.Size.Small);
            }

            if (world.Me != null)
            {
                ClientPlayer me = world.Me;
                string info = me.X + ", " + me.Y + "  |  combat " + me.CombatLevel;
                _text.DrawRight(target, info, x + width - 8, y + 3, MutedColour, FontRenderer.Size.Small);
            }

            if (!string.IsNullOrEmpty(status))
            {
                _text.DrawCentred(target, status, x, y + 3, width, unchecked((int)0xFFFF8080), FontRenderer.Size.Small);
            }
        }

        // -- chat -------------------------------------------------------------

        private void DrawChatBox(Framebuffer target, ClientWorld world, int x, int y, int width, int height)
        {
            target.BlendRect(x, y, width, height, PanelBg);
            target.FillRect(x, y, width, 1, PanelEdge);
            target.FillRect(x, y, 1, height, PanelEdge);
            target.FillRect(x + width - 1, y, 1, height, PanelEdge);

            const int lineHeight = 14;
            int visibleLines = (height - 8) / lineHeight;

            int start = Math.Max(0, world.Chat.Count - visibleLines);
            int drawY = y + height - 6 - lineHeight;

            for (int i = world.Chat.Count - 1; i >= start; i--)
            {
                ChatLine line = world.Chat[i];

                int colour = TextColour;
                if (line.Type == 1) colour = unchecked((int)0xFF9AD8FF);        // other players
                else if (line.Type == 2) colour = unchecked((int)0xFFFFD24A);   // system
                else if (line.Type == 3) colour = unchecked((int)0xFFFF9A9A);   // errors

                // Fade older lines slightly so the newest message reads first.
                int age = world.Chat.Count - 1 - i;
                if (age > visibleLines / 2) colour = Framebuffer.Lerp(colour, PanelBg, 0.35);

                _text.Draw(target, line.Text, x + 6, drawY, colour, FontRenderer.Size.Small);
                drawY -= lineHeight;
            }

            if (world.Chat.Count == 0)
            {
                _text.Draw(target, "WASD/arrows or click to walk. Enter to chat, Esc for menu.",
                    x + 6, y + height - 20, MutedColour, FontRenderer.Size.Small);
            }
        }

        // -- sidebar ----------------------------------------------------------

        private void DrawSidebar(Framebuffer target, ClientWorld world, int x, int y, int width, int height)
        {
            target.FillRect(x, y, width, height, PanelBg);
            target.FillRect(x, y, 1, height, PanelEdge);

            // Tab strip. world.Tab is public state that anything could set, so clamp it rather
            // than indexing Tabs with a stray value and throwing inside the render loop.
            int tabWidth = width / Tabs.Length;
            int activeTab = world.Tab;
            if (activeTab < 0 || activeTab >= Tabs.Length) activeTab = 0;

            for (int i = 0; i < Tabs.Length; i++)
            {
                bool active = activeTab == i;
                int tx = x + i * tabWidth;

                target.FillRect(tx, y, tabWidth - 1, 22, active ? PanelEdge : HeaderBg);
                _text.DrawCentred(target, Tabs[i].Substring(0, Math.Min(3, Tabs[i].Length)),
                    tx, y + 4, tabWidth - 1, active ? AccentColour : MutedColour, FontRenderer.Size.Small);
            }

            int contentY = y + 26;

            switch (activeTab)
            {
                case 0: DrawSkills(target, world, x, contentY, width); break;
                case 1: DrawInventory(target, world, x, contentY, width); break;
                case 2: DrawEquipment(target, world, x, contentY, width); break;
                case 5: DrawOptions(target, world, x, contentY, width); break;
                default: DrawPlaceholder(target, x, contentY, width, Tabs[activeTab]); break;
            }
        }

        /// <summary>
        /// Draws the Options tab: a key reference plus the switches that change how the
        /// camera and controls behave.
        /// </summary>
        private void DrawOptions(Framebuffer target, ClientWorld world, int x, int y, int width)
        {
            _text.Draw(target, "Controls", x + 10, y + 2, AccentColour, FontRenderer.Size.Small);

            string[] help =
            {
                "WASD/Arrows - walk",
                "Click tile - walk there",
                "Hold LMB - follow cursor",
                "Q/E or mid-drag - turn",
                "Wheel or +/- - zoom",
                "Shift / R - run",
                "Right-click - actions",
                "Enter chat  Esc menu",
                "F1-F6 - switch tabs"
            };

            int lineY = y + 20;
            for (int i = 0; i < help.Length; i++)
            {
                _text.Draw(target, help[i], x + 10, lineY, MutedColour, FontRenderer.Size.Small);
                lineY += 13;
            }

            OptionsLayout layout = OptionsLayout.For(x);
            DrawOptionButton(target, layout.RunToggle, "Run: " + (world.RunEnabled ? "On" : "Off"),
                world.RunEnabled);

            // Zoom row: minus, current value (click to reset), plus.
            DrawOptionButton(target, layout.ZoomMinus, "-", false);
            DrawOptionButton(target, layout.ZoomValue, "Zoom " + (int)Math.Round(world.CameraZoom * 100) + "%", false);
            DrawOptionButton(target, layout.ZoomPlus, "+", false);

            DrawOptionButton(target, layout.FaceNorth, "Face north", false);
            DrawOptionButton(target, layout.ShowFps, "Show FPS: " + (world.ShowFps ? "On" : "Off"), world.ShowFps);
        }

        private void DrawOptionButton(Framebuffer target, LoginRect r, string text, bool active)
        {
            target.FillRect(r.X, r.Y, r.Width, r.Height, active ? PanelEdge : HeaderBg);
            target.DrawRect(r.X, r.Y, r.Width, r.Height, Framebuffer.Argb(140, 90, 96, 108));
            _text.DrawCentred(target, text, r.X, r.Y + (r.Height - 12) / 2, r.Width,
                active ? AccentColour : TextColour, FontRenderer.Size.Small);
        }

        /// <summary>Draws the pause / game menu overlay.</summary>
        public void DrawPause(Framebuffer target, int width, int height)
        {
            target.BlendRect(0, 0, width, height, Framebuffer.Argb(165, 8, 12, 18));

            PauseLayout layout = PauseLayout.For(width, height);
            LoginRect p = layout.Panel;

            target.BlendRect(p.X + 3, p.Y + 3, p.Width, p.Height, Framebuffer.Argb(120, 0, 0, 0));
            target.BlendRect(p.X, p.Y, p.Width, p.Height, Framebuffer.Argb(242, 34, 38, 48));
            target.DrawRect(p.X, p.Y, p.Width, p.Height, PanelEdge);

            _text.DrawCentred(target, "Game Menu", p.X, p.Y + 12, p.Width, AccentColour, FontRenderer.Size.Bold);
            _text.DrawCentred(target, "ESC to resume", p.X, p.Y + 32, p.Width, MutedColour, FontRenderer.Size.Small);

            DrawPauseButton(target, layout.Resume, "Resume", true);
            DrawPauseButton(target, layout.Options, "Options", false);
            DrawPauseButton(target, layout.Logout, "Log out", false);
            DrawPauseButton(target, layout.Quit, "Exit to desktop", false);
        }

        private void DrawPauseButton(Framebuffer target, LoginRect r, string text, bool primary)
        {
            target.FillRect(r.X, r.Y, r.Width, r.Height, primary ? Framebuffer.Rgb(58, 92, 140) : HeaderBg);
            target.DrawRect(r.X, r.Y, r.Width, r.Height, primary ? Framebuffer.Argb(255, 200, 170, 74) : PanelEdge);
            _text.DrawCentred(target, text, r.X, r.Y + (r.Height - 13) / 2, r.Width,
                primary ? unchecked((int)0xFFFFFFFF) : TextColour, FontRenderer.Size.Normal);
        }

        /// <summary>Measures a context menu and places it inside the canvas.</summary>
        public ContextMenuGeometry MeasureContextMenu(IList<MenuEntry> entries, int anchorX, int anchorY,
            int canvasWidth, int canvasHeight)
        {
            int count = entries == null ? 0 : entries.Count;

            int width = (int)Math.Ceiling(_text.Measure("Choose Option", FontRenderer.Size.Small).Width) + 16;
            for (int i = 0; i < count; i++)
            {
                int w = (int)Math.Ceiling(_text.Measure(entries[i].Text, FontRenderer.Size.Small).Width) + 16;
                if (w > width) width = w;
            }

            if (width < 96) width = 96;

            const int headerHeight = 18;
            const int rowHeight = 16;
            const int gap = 4;
            int height = headerHeight + count * rowHeight + 4;

            // Try the four sides of the cursor, clamping each candidate into the canvas. The
            // first one that does not cover the cursor wins, so the row the pointer is on is
            // never hidden behind the menu that just opened; at an edge the menu flips to the
            // other side instead of sliding under the hand.
            int maxX = Math.Max(4, canvasWidth - width - 4);
            int maxY = Math.Max(4, canvasHeight - height - 4);

            int[] candidateX = { anchorX + gap, anchorX - width - gap, anchorX + gap, anchorX - width - gap };
            int[] candidateY = { anchorY + gap, anchorY + gap, anchorY - height - gap, anchorY - height - gap };

            int x = Math.Min(Math.Max(candidateX[0], 4), maxX);
            int y = Math.Min(Math.Max(candidateY[0], 4), maxY);

            for (int i = 0; i < 4; i++)
            {
                int cx = Math.Min(Math.Max(candidateX[i], 4), maxX);
                int cy = Math.Min(Math.Max(candidateY[i], 4), maxY);

                bool coversCursor = anchorX >= cx && anchorX < cx + width
                    && anchorY >= cy && anchorY < cy + height;

                if (!coversCursor)
                {
                    x = cx;
                    y = cy;
                    break;
                }

                // Remember the least cramped clamp in case every candidate covers the cursor
                // (only possible on a canvas barely larger than the menu itself).
                if (i == 3)
                {
                    x = cx;
                    y = cy;
                }
            }

            return new ContextMenuGeometry
            {
                X = x,
                Y = y,
                Width = width,
                Height = height,
                HeaderHeight = headerHeight,
                RowHeight = rowHeight,
                Count = count
            };
        }

        /// <summary>Draws an open context menu with the hovered row highlighted.</summary>
        public void DrawContextMenu(Framebuffer target, IList<MenuEntry> entries, ContextMenuGeometry geometry,
            int mouseX, int mouseY)
        {
            if (entries == null || entries.Count == 0) return;

            ContextMenuGeometry g = geometry;

            target.BlendRect(g.X + 3, g.Y + 3, g.Width, g.Height, Framebuffer.Argb(110, 0, 0, 0));
            target.FillRect(g.X, g.Y, g.Width, g.Height, Framebuffer.Argb(246, 42, 46, 56));
            target.DrawRect(g.X, g.Y, g.Width, g.Height, PanelEdge);

            target.FillRect(g.X + 1, g.Y + 1, g.Width - 2, g.HeaderHeight - 1, HeaderBg);
            _text.Draw(target, "Choose Option", g.X + 6, g.Y + 2, AccentColour, FontRenderer.Size.Small);

            int hover = g.RowAt(mouseX, mouseY);

            for (int i = 0; i < entries.Count; i++)
            {
                LoginRect row = g.RowRect(i);
                bool active = i == hover;
                if (active) target.FillRect(row.X, row.Y, row.Width, row.Height, MenuHoverBg);

                int colour = active ? AccentColour
                    : entries[i].Kind == MenuKind.Cancel ? MutedColour
                    : TextColour;

                _text.Draw(target, entries[i].Text, row.X + 5, row.Y + 1, colour, FontRenderer.Size.Small);
            }
        }

        private void DrawSkills(Framebuffer target, ClientWorld world, int x, int y, int width)
        {
            _text.Draw(target, "Total level: " + TotalLevel(world), x + 8, y, AccentColour, FontRenderer.Size.Small);
            y += 18;

            for (int i = 0; i < 21; i++)
            {
                int column = i % 2;
                int row = i / 2;

                int sx = x + 8 + column * (width / 2 - 6);
                int sy = y + row * 16;

                int level = world.BaseLevel[i];
                int current = world.CurrentLevel[i];

                int colour = current < level ? unchecked((int)0xFFFF7070) : TextColour;

                string name = SkillNames[i];
                _text.Draw(target, name, sx, sy, MutedColour, FontRenderer.Size.Small);
                _text.DrawRight(target, level.ToString(), sx + width / 2 - 20, sy, colour, FontRenderer.Size.Small);
            }
        }

        private static string[] SkillNames =
        {
            "Attack", "Defence", "Strength", "Hitpoints", "Ranged", "Prayer", "Magic",
            "Cooking", "Woodcutting", "Fletching", "Fishing", "Firemaking", "Crafting",
            "Smithing", "Mining", "Herblore", "Agility", "Thieving", "Slayer", "Farming",
            "Runecraft"
        };

        private static int TotalLevel(ClientWorld world)
        {
            int total = 0;
            for (int i = 0; i < 21; i++) total += world.BaseLevel[i];
            return total;
        }

        private void DrawInventory(Framebuffer target, ClientWorld world, int x, int y, int width)
        {
            const int cell = 34;
            const int columns = 4;

            int gridWidth = columns * cell;
            int startX = x + (width - gridWidth) / 2;

            for (int slot = 0; slot < 28; slot++)
            {
                int column = slot % columns;
                int row = slot / columns;

                int cx = startX + column * cell;
                int cy = y + row * cell;

                bool selected = world.SelectedSlot == slot;

                target.FillRect(cx, cy, cell - 2, cell - 2, selected ? PanelEdge : HeaderBg);
                target.DrawRect(cx, cy, cell - 2, cell - 2, Framebuffer.Argb(120, 90, 96, 108));

                ClientWorld.ItemSlot item = world.Inventory[slot];
                if (item.IsEmpty) continue;

                // Without item sprites, a colour-coded token plus the amount is the honest
                // representation: it shows at a glance that something is there and which
                // slot it occupies.
                int tokenColour = ItemColour(item.Id);
                target.FillCircle(cx + cell / 2 - 1, cy + cell / 2 - 3, 8, tokenColour);

                if (item.Amount > 1)
                {
                    _text.Draw(target, item.Amount > 99999 ? (item.Amount / 1000) + "K" : item.Amount.ToString(),
                        cx + cell - 12, cy + cell - 14, unchecked((int)0xFFFFFF00), FontRenderer.Size.Small);
                }
            }

            _text.Draw(target, "Inventory", x + 8, y + 7 * cell + 4, MutedColour, FontRenderer.Size.Small);
        }

        /// <summary>A stable, readable colour per item id, so stacks are distinguishable.</summary>
        private static int ItemColour(int itemId)
        {
            uint h = (uint)itemId * 2654435761u;
            h ^= h >> 15;

            int r = 90 + (int)(h & 0x7F);
            int g = 90 + (int)((h >> 8) & 0x7F);
            int b = 90 + (int)((h >> 16) & 0x7F);

            return Framebuffer.Rgb(r, g, b);
        }

        private void DrawEquipment(Framebuffer target, ClientWorld world, int x, int y, int width)
        {
            string[] slots = { "Head", "Cape", "Neck", "Weapon", "Body", "Shield", "-", "Legs", "-", "Hands", "Feet", "-" };

            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] == "-") continue;

                int sy = y + i * 20;
                _text.Draw(target, slots[i], x + 10, sy, MutedColour, FontRenderer.Size.Small);

                int itemId = world.Me != null && world.Me.EquipmentIds.Length > i ? world.Me.EquipmentIds[i] : 0;
                _text.DrawRight(target, itemId > 0 ? "item " + itemId : "empty", x + width - 10, sy,
                    itemId > 0 ? TextColour : Framebuffer.Lerp(TextColour, PanelBg, 0.5), FontRenderer.Size.Small);
            }
        }

        private void DrawPlaceholder(Framebuffer target, int x, int y, int width, string tab)
        {
            _text.DrawCentred(target, tab, x, y + 40, width, MutedColour, FontRenderer.Size.Normal);
            _text.DrawCentred(target, "Not implemented yet", x, y + 60, width, Framebuffer.Lerp(MutedColour, PanelBg, 0.4),
                FontRenderer.Size.Small);
        }

        /// <summary>Draws the login screen.</summary>
        public void DrawLogin(Framebuffer target, int width, int height, string name, string password,
            string status, bool busy)
        {
            target.VerticalGradient(0, 0, width, height, Framebuffer.Rgb(12, 22, 38), Framebuffer.Rgb(30, 58, 92));

            _text.DrawCentred(target, "DartScape", 0, height / 2 - 150, width, AccentColour, FontRenderer.Size.Title);

            // The panel geometry lives in LoginLayout so the mouse hit test and the
            // renderer cannot disagree about where a field is.
            LoginLayout layout = LoginLayout.For(width, height);

            int panelWidth = layout.PanelWidth;
            int panelX = layout.PanelX;
            int panelY = layout.PanelY;

            target.BlendRect(panelX - 16, panelY - 16, panelWidth + 32, 210, Framebuffer.Argb(210, 16, 24, 36));
            target.DrawRect(panelX - 16, panelY - 16, panelWidth + 32, 210, Framebuffer.Argb(180, 200, 170, 74));

            _text.Draw(target, "Username", panelX, panelY, MutedColour, FontRenderer.Size.Small);
            target.FillRect(panelX, panelY + 16, panelWidth, 24, Framebuffer.Argb(255, 28, 36, 50));
            target.DrawRect(panelX, panelY + 16, panelWidth, 24, Framebuffer.Argb(255, 90, 100, 118));
            _text.Draw(target, name ?? string.Empty, panelX + 6, panelY + 20, TextColour);

            _text.Draw(target, "Password", panelX, panelY + 52, MutedColour, FontRenderer.Size.Small);
            target.FillRect(panelX, panelY + 68, panelWidth, 24, Framebuffer.Argb(255, 28, 36, 50));
            target.DrawRect(panelX, panelY + 68, panelWidth, 24, Framebuffer.Argb(255, 90, 100, 118));
            _text.Draw(target, new string('*', (password ?? string.Empty).Length), panelX + 6, panelY + 72, TextColour);

            int buttonY = layout.Button.Y;
            target.FillRect(panelX, buttonY, panelWidth, 32, busy ? Framebuffer.Rgb(60, 66, 78) : Framebuffer.Rgb(58, 92, 140));
            target.DrawRect(panelX, buttonY, panelWidth, 32, Framebuffer.Argb(255, 200, 170, 74));
            _text.DrawCentred(target, busy ? "Connecting..." : "Log in", panelX, buttonY + 8, panelWidth,
                busy ? MutedColour : unchecked((int)0xFFFFFFFF), FontRenderer.Size.Bold);

            if (!string.IsNullOrEmpty(status))
            {
                // Wrapped: a real error message is longer than one line, and clipping it
                // turns a useful message into a useless one.
                int statusY = layout.Button.Bottom + 14;

                foreach (string line in _text.Wrap(status, width - 80, FontRenderer.Size.Small))
                {
                    _text.DrawCentred(target, line, 0, statusY, width, unchecked((int)0xFFFF9A9A), FontRenderer.Size.Small);
                    statusY += 15;
                }
            }

            _text.DrawCentred(target, "Enter to log in  |  Tab to switch field  |  click a field to focus it",
                0, height - 40, width,
                Framebuffer.Lerp(MutedColour, Framebuffer.Rgb(12, 22, 38), 0.2), FontRenderer.Size.Small);
        }
    }

    /// <summary>A rectangle in canvas coordinates.</summary>
    public struct LoginRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;

        /// <summary>Y coordinate of the first row below the rectangle.</summary>
        public int Bottom
        {
            get { return Y + Height; }
        }

        public bool Contains(int x, int y)
        {
            return x >= X && x < X + Width && y >= Y && y < Y + Height;
        }
    }

    /// <summary>
    /// Geometry of the login screen.
    /// </summary>
    /// <remarks>
    /// The renderer and the hit test both read this. Drawing a field in one place and
    /// making it clickable in another is a bug you only find when a user reports "the
    /// mouse does not work", so the two must share one definition.
    /// </remarks>
    public struct LoginLayout
    {
        public int PanelX;
        public int PanelY;
        public int PanelWidth;
        public LoginRect NameField;
        public LoginRect PasswordField;
        public LoginRect Button;

        /// <summary>Computes the layout for a canvas of the given size.</summary>
        public static LoginLayout For(int width, int height)
        {
            const int panelWidth = 320;

            int panelX = (width - panelWidth) / 2;
            int panelY = height / 2 - 60;

            return new LoginLayout
            {
                PanelX = panelX,
                PanelY = panelY,
                PanelWidth = panelWidth,
                NameField = new LoginRect { X = panelX, Y = panelY + 16, Width = panelWidth, Height = 24 },
                PasswordField = new LoginRect { X = panelX, Y = panelY + 68, Width = panelWidth, Height = 24 },
                Button = new LoginRect { X = panelX, Y = panelY + 112, Width = panelWidth, Height = 32 }
            };
        }
    }

    /// <summary>What a click on the pause overlay selected.</summary>
    public enum PauseAction
    {
        None,
        Resume,
        Options,
        Logout,
        Quit
    }

    /// <summary>
    /// Geometry of the pause / game menu overlay, shared by its renderer and hit test.
    /// </summary>
    public struct PauseLayout
    {
        public LoginRect Panel;
        public LoginRect Resume;
        public LoginRect Options;
        public LoginRect Logout;
        public LoginRect Quit;

        public static PauseLayout For(int width, int height)
        {
            const int panelWidth = 260;
            const int buttonHeight = 34;
            const int gap = 10;
            const int buttonCount = 4;
            const int panelHeight = 54 + buttonCount * buttonHeight + (buttonCount - 1) * gap + 20;

            int panelX = (width - panelWidth) / 2;
            int panelY = (height - panelHeight) / 2;

            int buttonX = panelX + 24;
            int buttonWidth = panelWidth - 48;
            int firstY = panelY + 54;

            return new PauseLayout
            {
                Panel = new LoginRect { X = panelX, Y = panelY, Width = panelWidth, Height = panelHeight },
                Resume = new LoginRect { X = buttonX, Y = firstY, Width = buttonWidth, Height = buttonHeight },
                Options = new LoginRect { X = buttonX, Y = firstY + buttonHeight + gap, Width = buttonWidth, Height = buttonHeight },
                Logout = new LoginRect { X = buttonX, Y = firstY + 2 * (buttonHeight + gap), Width = buttonWidth, Height = buttonHeight },
                Quit = new LoginRect { X = buttonX, Y = firstY + 3 * (buttonHeight + gap), Width = buttonWidth, Height = buttonHeight }
            };
        }

        public PauseAction Hit(int x, int y)
        {
            if (Resume.Contains(x, y)) return PauseAction.Resume;
            if (Options.Contains(x, y)) return PauseAction.Options;
            if (Logout.Contains(x, y)) return PauseAction.Logout;
            if (Quit.Contains(x, y)) return PauseAction.Quit;
            return PauseAction.None;
        }
    }

    /// <summary>
    /// Geometry of the clickable rows in the Options tab, shared by the renderer and the
    /// hit test exactly like <see cref="LoginLayout"/>.
    /// </summary>
    public struct OptionsLayout
    {
        public LoginRect RunToggle;
        public LoginRect ZoomMinus;
        public LoginRect ZoomValue;
        public LoginRect ZoomPlus;
        public LoginRect FaceNorth;
        public LoginRect ShowFps;

        public static OptionsLayout For(int sidebarX)
        {
            int x = sidebarX + 10;
            int width = Hud.SidebarWidth - 20;

            // Sits below the nine-line control reference above it (which ends around y=160).
            int y = 174;

            return new OptionsLayout
            {
                RunToggle = new LoginRect { X = x, Y = y, Width = width, Height = 24 },
                ZoomMinus = new LoginRect { X = x, Y = y + 34, Width = 34, Height = 24 },
                ZoomValue = new LoginRect { X = x + 36, Y = y + 34, Width = width - 72, Height = 24 },
                ZoomPlus = new LoginRect { X = x + width - 34, Y = y + 34, Width = 34, Height = 24 },
                FaceNorth = new LoginRect { X = x, Y = y + 68, Width = width, Height = 24 },
                ShowFps = new LoginRect { X = x, Y = y + 102, Width = width, Height = 24 }
            };
        }
    }

    /// <summary>
    /// Placement of an open context menu: the header, then one row per entry in display
    /// order. Working from the same struct for drawing and row picking keeps the two in step.
    /// </summary>
    public struct ContextMenuGeometry
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int HeaderHeight;
        public int RowHeight;
        public int Count;

        public LoginRect RowRect(int index)
        {
            return new LoginRect
            {
                X = X + 1,
                Y = Y + HeaderHeight + index * RowHeight,
                Width = Width - 2,
                Height = RowHeight
            };
        }

        public int RowAt(int px, int py)
        {
            if (px < X || px >= X + Width) return -1;
            if (py < Y + HeaderHeight || py >= Y + HeaderHeight + Count * RowHeight) return -1;

            int row = (py - Y - HeaderHeight) / RowHeight;
            if (row < 0 || row >= Count) return -1;
            return row;
        }
    }
}
