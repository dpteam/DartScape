# Porting from the reference sources

The movement and interaction layer is being rebuilt from the reference sources in
`refs/` rather than invented. This document records what was taken, what the exact
rules are, and what is still missing.

`refs/` is not in the repository (see `.gitignore`), so paths below are local
paths for whoever does the work.

**Read this first:** `refs/` contains **two incompatible dialects** of the same
client.

| Source | Status |
|---|---|
| `refs\cscape-client-master\client.java` + `Class11.java` | Modified fork ("cscape"). Stream helpers flattened to big-endian; `doWalkTo` sends 1-byte coordinates. |
| `refs\Rs317.Library.Client\Client.cs`, `CollisionMap.cs`, `Region.cs` | Faithful 1:1 port of the Jagex 317 client, keeps `putLEShortA`/`putShort`/`putByteC` distinctions. |
| `refs\Reference317\CScape.Core\...` | Server written against the cscape fork, with **no collision validation at all**. |

The port follows `Rs317.Library.Client`, because it is the faithful one.

---

## Done

| Area | State |
|---|---|
| Collision flags | Ported. Bit values, `reset()` semantics, `markWall` direction-bit tables, `markObject` footprint rotation and the full diagonal masks. Impenetrable bits are approximated: DartScape uses a single `0x20000` flag and `WorldMap` passes `impenetrable: false`, so landscape objects never set projectile-impenetrable flags. |
| Pathfinding | Ported BFS with the original's marker encoding, queue size, expansion order, goal test (including the origin) and deterministic fallback. `Find` returns the full per-tile path; `CollapseWaypoints` reproduces the reference's corner backtrack capped at 25 corners. |
| Walk packet | Ported: collapsed corner waypoints from the client, `LEShortA` anchor, signed-byte deltas, run byte. |
| Server validation | Every step re-checked against the server's own map. |
| Local movement | The client moves itself and interpolates; the server validates and reconciles. |
| Landscape data | Ported. Regions, terrain, objects and floor definitions read from the cache. |
| Colour palette | Ported. The original's HSL table with its gamma, which is what makes it look right. |
| Interaction | Ported. Click hits the drawn sprite; out-of-range clicks walk then act. |

---

## 0. Movement, end to end

This is the part that felt broken for a long time, so it is worth writing down as a
pipeline rather than a set of rules.

**On the click.** The client converts the pixel to a tile, pathfinds locally, and
**takes the first step on that same frame**. It does not wait for a tick boundary
and it does not wait for the server. It then sends the whole path, so the server
knows the intent.

**Every frame after that.** `ClientWorld.AdvanceLocal` drains whole ticks off its
own clock and returns a fraction in `0..1` for the current step. That fraction is
used for three things, and they must all come from the *same* value or the motion
tears:

* the local player's drawn position, `LastX + (X - LastX) * fraction`;
* the camera position, via `MySmoothX` / `MySmoothY`;
* the click-to-tile projection, which must reconstruct the identical camera.

**On the server.** It receives a destination, re-paths from its own collision map,
and applies one tile per tick, two when running. It never trusts the client's
tiles, only its intent.

**When they disagree.** The client tracks a *shadow* position from the server's
movement bits but does not render it. A correction is applied only when the client
is standing still **and** the server has stopped moving, which is the one moment a
snap is invisible. Correcting while either side is still walking is what produced
the rubber-banding.

### The six things that caused the stutter

Each of these alone is enough to make movement look like it is lagging.

| Cause | Effect |
|---|---|
| The client waited for the server's step | Stand, then jump one tile, every tile |
| The camera snapped to whole tiles | The whole world lurched once per tick |
| Height sampled per tile | A hop on every slope, once per tile |
| The interpolation phase came from a free-running clock | The render phase drifted against the tick and occasionally rendered backwards |
| The server's step was applied on top of the client's | Two tiles of movement per tile |
| A long path was truncated at the near end | A silent gap between the player and the first waypoint, i.e. a teleport |

The last one is worth spelling out because the tests only caught it by asserting
that **every consecutive pair of waypoints is exactly one tile apart** — the gap was
at the *start* of the path, where a "does it reach the destination" test never
looks.

### Timestamps

Anything that subtracts two timestamps uses `TimeUtil.MonotonicMs()`, not
`Environment.TickCount`. The latter is 32-bit and wraps every 24.8 days; a wrap
during a subtraction produces a delta of about −2³¹ ms, which freezes or teleports
every interpolated entity at once.

---

## 1. Collision flags

The constants are named by the **movement direction they forbid**, not by the side
of the tile they sit on. That distinction is the one thing that is easy to get
backwards, and it cost a debugging session.

| Bit | Movement blocked |
|---|---|
| `0x01` | south-east |
| `0x02` | south |
| `0x04` | south-west |
| `0x08` | west |
| `0x10` | north-west |
| `0x20` | north |
| `0x40` | north-east |
| `0x80` | east |
| `0x100` | tile is solid (object footprint) |
| `0x20000` | impenetrable (blocks projectiles) — simplified; see below |
| `0x80000` | reserved, present in every mask, never set |
| `0x200000` | whole tile blocked |
| `0x1000000` | **void — no floor** |

Two facts that are easy to miss:

* **`reset()` leaves every interior tile at `0x1000000`.** Nothing is walkable
  until the map loader clears that bit per tile. A collision map that only marks
  obstacles produces a world where nobody can move at all. This is why
  `WorldMap.BuildCollision` / `WorldTerrain.BuildCollision` calls `MarkFloor`
  before it marks anything.
* **A movement test is a mask comparison, not a bit test.** The mask is
  `Void | Blocked | Reserved | Solid | <direction bit>`. Testing only `Solid`
  lets a character walk into unloaded ground.

The **`markWall` direction-bit tables** are ported literally for straight,
diagonal and two-sided walls (`CollisionMap.markWall` in
`refs/Rs317.Library.Client/CollisionMap.cs`), as are `markSolidOccupant`'s
footprint rotation and blocked bit. The **impenetrable** part is only
approximated: the reference marks projectile-blocking edges with a separate
table of `0x1000`-range bits when `impenetrable` is true, whereas DartScape has
a single `Impenetrable = 0x20000` flag ORed onto the same tiles. Also `WorldMap`
passes `impenetrable: false` for every landscape object, so in the real world
no object sets any projectile-blocking bit at all.

### The diagonal rule

A diagonal step needs **three** masks clear: the destination's diagonal mask and
both orthogonal neighbours' masks. The destination mask is the trap: the
reference folds the two adjacent direction bits into it as well as the diagonal
bit, so each direction has a different literal.

```
NE into (x+1, y+1):  dest & (base|N|NE|E) == 0   // 0x12801e0 = base|0x20|0x40|0x80
                     and (x+1, y) & (base|E) == 0
                     and (x, y+1) & (base|N) == 0
NW into (x-1, y+1):  dest & (base|N|NW|W) == 0  // 0x1280138
                     and (x-1, y) & (base|W) == 0
                     and (x, y+1) & (base|N) == 0
SE into (x+1, y-1):  dest & (base|SE|S|E) == 0  // 0x1280183
                     and (x+1, y) & (base|E) == 0
                     and (x, y-1) & (base|S) == 0
SW into (x-1, y-1):  dest & (base|SW|S|W) == 0  // 0x128010e
                     and (x-1, y) & (base|W) == 0
                     and (x, y-1) & (base|S) == 0
```

Here `base` is `0x1280100` (`Void | Blocked | Reserved | Solid`). The extra
adjacent bits on the destination, plus both orthogonal neighbours, are what stop
a character cutting the corner between two walls. Testing only the diagonal bit
on the destination is not cosmetic: it lets diagonal steps through corners the
original refuses.

---

## 2. Pathfinding

**Source:** `client.java` `doWalkTo` (line 6063) / `Client.cs` (line 3499).

Plain **BFS**, not A*:

* `visited[104][104]` stores the direction that reached each tile; `0` = unvisited,
  `99` = the origin.
* `distance[104][104]` is only read by the "walk as close as possible" fallback.
* Queue is a **ring buffer of 4000** ints per axis.
* Bounds are `1..102`; the border ring of the map is never entered.
* Expansion order is **west, east, south, north, then SW, SE, NW, NE**, matching
  `Client.cs doWalkTo`. The order is not arbitrary: it decides which of two
  equally short paths wins.

### The marker encoding

The value stored at a tile is the direction that leads **back to its parent**:

| Value | Bits | Way back |
|---|---|---|
| 1 | `0x01` | `(0, +1)` |
| 2 | `0x02` | `(+1, 0)` |
| 3 | `0x03` | `(+1, +1)` |
| 4 | `0x04` | `(0, -1)` |
| 6 | `0x06` | `(+1, -1)` |
| 8 | `0x08` | `(-1, 0)` |
| 9 | `0x09` | `(-1, +1)` |
| 12 | `0x0C` | `(-1, -1)` |

A step **east** therefore stores **8**, because the way back is west. Getting this
inverted produces a path that zig-zags into a wall — the symptom looks like a
broken collision map, which is why the test asserts that every consecutive pair of
waypoints is exactly one tile apart.

### Goal test

The goal is not always "this tile". For an interaction it is "adjacent to this
footprint", via `ReachedFacingObject`. That is why a click on an NPC stops you
next to it rather than on it, and why the search does not run to the target and
fail. The reference tests the goal on **every dequeued node, including the
origin**; a player already standing next to the target therefore stops with an
empty path instead of walking around to a different adjacent tile.

`ReachedFacingObject` takes a `surroundings` value that is the object's **face**
encoding, not the collision direction bitfield: the reference tests `& 8` for the
west side, `& 2` for the east side, `& 4` for the south and `& 1` for the north.

### Fallback

When the target is unreachable and the caller allows it, the search scans the 3×3
block around the target in the reference's deterministic order (X then Y) for the
visited tile with the smallest distance, and paths there. That is what makes
clicking the far side of a wall walk you up to the wall. The origin is **included**
in that scan: its distance is 0, so when the player is already at the closest
reachable tile the fallback chooses the origin and returns no steps, instead of
picking another tile and oscillating with the caller's re-path. The reference's
100-step initial bound is kept.

---

## 3. The walk packet

**Source:** `Client.cs` `SendWalkPacket` (line 3736).

```
[opcode][x: LEShortA][(dx, dy) signed-byte pairs][y: LEShort][run: putByteC]
```

* **The anchor is the first collapsed waypoint**, i.e. the first corner nearest
  the player, or the destination itself when the path is straight.
* Every delta is relative to **the anchor**, not to the previous waypoint.
* The trailing short is the **anchor's** y, not the destination's. This is
  genuinely strange and it is what the original does.
* `LEShortA` is `(byte)(v + 128), (byte)(v >> 8)` — little-endian with the *low*
  byte offset. `ShortA` is the same offset with the bytes the other way round.
  Confusing them yields a coordinate a few hundred tiles off, with no error.
* At most **25 corner waypoints**; the rest is dropped. The cap is on corners,
  not tiles: `PathFinder.Find` keeps the full per-tile list for local prediction
  and server stepping, while `CollapseWaypoints` reproduces the reference
  backtrack that records a tile only when the movement direction changes and
  caps that list at 25 from the player's end. A straight 100-tile run is one
  waypoint, so a 30-tile straight click carries the full destination rather than
  stopping at 25 tiles.
* One trailing byte: `putByteC(run)` = `(byte)(-run)`.

### Deviation in this project

The framing is `[opcode][length:2][payload]` with the opcode XORed against ISAAC,
instead of the original's `[opcode][length:1][payload]`. That means the original's
leading size byte is **not** written — the length already lives in the frame. This
is documented in `docs/ARCHITECTURE.md`.

### What the server does with it

The server **re-paths from its own collision map**. The client's path only says
where the player wants to end up; it never decides how they get there. A modified
client that sends a path through a wall gets walked around it.

---

## 4. Landscape data

**Source:** `Region.cs` (`loadTerrainBlock`, `loadTerrainTile`, `loadObjectBlock`),
`Flo.java`, `ObjectDef.java`, and the `map_index` table.

This is now ported. The world the player walks on is the real one from the cache, not
the procedural heightfield that stood in for it. Both the client and the server load
it, each from its own copy of the cache, so they agree about where the walls are
without exchanging any map data.

### 4.1 Where things live

The cache's layout is not obvious and differs from what the reference sources imply,
so it is worth writing down:

| Data | Where |
|---|---|
| Landscape (terrain + objects) | store **4**, one slot per region file |
| `map_index` (region to slots) | store 0, inside a named archive |
| `flo.dat` (floor colours) | store 0, same archive |
| `loc.dat` + `loc.idx` (objects) | store 0, same archive |

The reference server reads landscape from store 3. That is wrong for this cache: store
3 holds MIDI, and every landscape slot there is empty. Probing by slot rather than
trusting the store number is what found it.

### 4.2 The numbers

* A region file is **64x64** tiles, four planes.
* The client's scene is **104x104**, so it spans up to 3x3 region files.
* `baseX = (regionX - 6) * 8` — equivalently `playerWorldX - 48`, because the player
  always stands at scene tile 48,48.
* World tile `x` is in region `x >> 6`; the region's corner is `regionX * 64`.

### 4.3 Terrain block

Per tile, a loop of setting bytes terminated by zero:

| Byte | Meaning |
|---|---|
| `0` | end; height comes from the noise function (plane 0) or is 30 above the plane below |
| `1` | end; next byte is the explicit height (`1` means 0) |
| `2..49` | overlay floor: id follows, the low bits carry path and rotation |
| `50..81` | render rule flags, `value - 49` |
| `82..255` | underlay floor, `value - 81` |

Heights are stored negated and multiplied by eight in the original (`-elevation * 8`)
because its projection wants an offset. The conversion happens once, at load, so
nothing downstream has to remember to flip it.

### 4.4 Object block

Two nested delta streams: one for the object id, one for the position. A zero in either
ends the current level. Both use `getSmart` (one byte below 128, otherwise a big-endian
short minus `0x8000`) — **not** the model-delta variant, which is offset by 64 and
`0xC000` and walks the ids into negative numbers if used here.

Collision is applied by the object's config type, because that is what decides the rule:

| Type | Rule |
|---|---|
| 0, 1, 2, 3 | wall: blocks one edge (or two, for type 2) |
| 4..8 | wall decoration: no collision |
| 22 | ground decoration: blocks only if it has actions (a trapdoor does, flowers do not) |
| anything else | solid object: blocks its whole footprint; rotations 1 and 3 swap it |

### 4.5 The three mistakes that cost the most time

1. **Strings end at `10`, not `0`.** The zero that follows belongs to the enclosing
   record. Stopping at zero swallows that terminator, walks into the next definition,
   and produces one enormous entry built from the tail of the file. `flo.dat` parsed
   "successfully" as two definitions instead of 128.
2. **Floor ids are one-based.** The client looks them up as `Flo.cache[id - 1]`, and
   `0` means "no floor". Reading them zero-based shifts every surface by one entry,
   which is invisible until the grey road turns into the black dungeon stone — the two
   happen to be adjacent in the table.
3. **Colours are not RGB.** A floor's `0xRRGGBB` is converted to HSL, its lightness is
   scaled to three-quarters, and the result indexes a 65536-entry palette with a gamma
   of 0.8 applied. Drawing the raw RGB gives a flat, muddy world; skipping the gamma
   makes everything about a third too dark.

### 4.6 Still not ported

* **Object models.** Objects are placeholders: walls as short stone slabs, trees and
  rocks as simple shapes classified by name. The cache has the real models.
* **Textures.** Floors with a texture id and no colour get an approximation. The
  original paints them from the texture archive.
* **Other planes.** Only plane 0 is rendered and only plane 0 has collision, which is
  right for a surface world and wrong the moment a staircase exists.
* **Region packets.** The client loads regions straight from disk instead of being
  sent them, which works because both sides have the cache. A client without one
  cannot play, where the original could stream the map.
* **NPC drops and aggression.** `NpcDefinition.Drops` and
  `NpcDefinition.Aggressive` are declared but never populated: the 317
  `npc.dat` format has no drop table or aggression flag (those lived in each
  server's spawn tables), so the death-drop and aggression branches in the world
  tick are currently inert. Do not assume a loaded NPC will drop loot or attack
  on sight.
* **Projectile impenetrability.** As noted in section 1, the reference's
  separate impenetrable bit tables are reduced to one `0x20000` flag and
  `WorldMap` never sets it (`impenetrable: false`). Walking collision is ported;
  projectile clipping is not.

## 5. Interaction sequencing

Ported. Clicking something out of reach now walks you there and then does what you
asked, which is the behaviour the original gets from `crossX`/`crossY`/`crossType`/
`crossIndex`. The state lives on the server (`Player.Pending`) rather than the client,
so a modified client cannot skip the walk.

### 5.1 The click, end to end

1. The renderer records the screen rectangle of every entity it draws.
2. A click is tested against those rectangles in **reverse draw order**, so the
   topmost thing under the cursor wins.
3. If it hit an NPC, the client looks up that NPC's options and sends its **first**
   available one.
4. The server maps the opcode back to an option index, checks reach, and either runs
   it or queues it and walks.
5. On arrival, the tick runs the queued action.

### 5.2 Why the click is not tile-based

Unprojecting a pixel to a tile puts the cursor on the tile *behind* an entity drawn on
a slope. An entity is a sprite standing up from its tile, so its head is many pixels
above the tile it belongs to. Testing the click against the drawn rectangle is the
only thing that makes clicking a guard on a hill attack him instead of walking past
him.

### 5.3 Why the option index is not "attack"

Clicking an NPC runs its **first** option, and what that is depends on the definition:

| NPC | Options |
|---|---|
| Man | Talk-to, Attack, Pickpocket |
| Guard | *(empty)*, Attack, Pickpocket |
| Cow | *(empty)*, Attack |

Index 0 is "Talk-to" for a man and empty for a guard. Assuming index 0 means attack is
what made clicking a farmer answer *"You can't attack that."* Dispatch is therefore by
the option's **name**, looked up in the cache, not by its position.

### 5.4 Opcodes

The four NPC options are not in index order on the wire, and they are not one-based:

| Option | Opcode |
|---|---|
| 0 | 155 |
| 1 | 17 |
| 2 | 21 |
| 3 | 18 |

Players use 128, 153, 14, 39 for the same four positions.

---

## 6. Menu priority

The context menu itself is implemented (`src/DartScape.Client/Interaction.cs`):
entries are stored top to bottom, index zero is the default left-click action and
the list ends with "Walk here" and "Cancel", which is the original's ordering
(`build3dScreenMenu` plus `drawMenu`'s reversed rows). NPC options come from the
cache's action array in index order; another player offers Attack; a ground item
offers Pick up; bare ground offers Walk here.

Still missing as a general system is overlap priority: the topmost drawn sprite
wins (hit rectangles are checked in reverse draw order), while the original also
orders overlapping entities by distance from the cursor and by combat level. That
matters when three things are stacked on one tile.

---

## 7. Run

`RunEnabled` is read from the walk packet's trailing byte and the server applies two
tiles per tick while energy lasts, draining 100 per step. The client can now toggle
it with **R** or the Options tab, and the next walk packet carries the new flag.
What is still missing is the original's guard: it only takes the second step when
the remaining path is long enough, and the client's own prediction does not run at
two tiles per tick yet - so running currently makes the client one step behind per
tick rather than visibly faster.

---

## 8. Path continuation

The server remembers the requested destination (`Player.WalkDestination`) and
re-paths when its waypoint queue empties. The client no longer caps a path at 25
tiles: it keeps the full per-tile path for prediction and sends the collapsed
corner list, capped at 25 corners (the original's rule). A 30-tile straight click
therefore sends the full destination as its single waypoint. Only a path with
more than 25 direction changes is truncated on the wire, at the 25th corner from
the player.

The old walk-packet guard rejected any destination more than 25 tiles from the
player, contradicting the client and forcing a resync on a straight 30-tile
click. It now uses `MaxWalkDistance = CollisionMap.Size - 4` (100 tiles), the
local map's usable reach: a single request that fits in one window centred
between the player and the destination is accepted, while a modified client
still cannot ask to walk across the world. The bound is on the requested
destination, not on the number of tile steps or the 25-corner wire cap.

Each player's pathing and step validation use their own 104x104 collision
window (`World.PathFinderFor`), built lazily around the player or the midpoint
of a long request. A second player moving elsewhere can no longer replace the
window that an in-flight walk is using. `Player.WalkTo` with a pathfinder no
longer falls back to `WalkDirect` when `Find` returns nothing; it clears the
destination and stands still, which removes the through-wall straight-line
fallback and the two-tile oscillation with `ContinueWalk`.


## 9. Camera, controls and interaction

The original's 3D camera has pitch and yaw. This renderer is an orthographic
isometric heightfield without a pitch axis, so the ported interaction model keeps
the parts that still mean something and replaces the rest:

* **Continuous camera angle.** `IsoProjection` takes an angle in radians plus a
  zoom factor. World coordinates are rotated before the 2:1 isometric squash; the
  matrix stays linear, so the inverse for clicks and minimap mapping is still
  closed-form at every angle and zoom. At a non-axis-aligned angle the view-space
  tile grid no longer matches world tiles, so `WorldRenderer.Draw` projects a
  square of world tiles around the camera, culls against the viewport and sorts
  them back-to-front by view depth. `Framebuffer.ScanEdge` normalises its endpoint
  order so the two triangles sharing a tile diagonal produce the same boundary
  pixel; without that, rotated tiles showed one-pixel cracks of sky along every
  diagonal.
* **Click unprojection.** `ScreenToTile` iterates the unprojection against the
  smoothly interpolated terrain height instead of sampling a tile corner. On a
  slope the old corner sample could land a tile away, which put a ground item's
  click on the neighbouring tile.
* **Input follows the original.** Hovering shows the default action in the top
  bar. Left click runs it; right click opens the full menu with Cancel at the
  bottom and the default action at the top. Inventory items get their first
  action and Drop. Clicking the minimap walks there through the same rotation as
  the minimap tiles, and the compass letter uses the same `Rotate` as the entity
  dots (the old compass turn had the opposite sign to the dots after rotation).
* **Keyboard walking.** WASD and the arrow keys queue a one-tile step relative to
  the screen. Each of the eight world steps is projected through the current
  camera angle and the one closest to the requested screen direction wins; the
  next step is requested once the current step is past halfway, so holding a key
  walks continuously without sending a walk packet per frame. Releasing the key
  lets the step already in flight finish.
* **Camera controls.** Q/E and middle-button drag turn the camera continuously;
  the wheel and the Options tab zoom. The camera itself stays locked to the
  smoothed player position - the old offset pan was removed because it fought the
  follow and made clicks land where the world no longer was.
* **Pause menu and Options.** Esc opens a game menu (Resume, Options, Log out,
  Exit to desktop). The Options tab lists the controls and toggles run, zoom
  steps, Face north and the FPS readout. Layout structs (`PauseLayout`,
  `OptionsLayout`, `ContextMenuGeometry`) are shared by the renderer and hit
  tests, the same rule `LoginLayout` already followed.

---

## What was wrong before this port

Kept here because the same mistakes are easy to repeat.

| Symptom | Cause |
|---|---|
| Walked through walls | Straight-line `WalkTo` with no collision at all |
| Path with gaps | Marker bits applied with the wrong sign in the backtrack |
| East/west walls blocked one way | Constants named by entry side instead of movement direction |
| Everything un-walkable | Collision map reset to void and never given floors |
| `129` skill levels | `WriteByteA` wrote the plain value while the reader subtracted 128 |
| Client died on login | `NetworkStream.ReadTimeout = 0` throws; needs `Timeout.Infinite` |
| Mouse dead on login screen | `OnMouseDown` returned early in login mode |
| Floor table parsed as 2 entries instead of 128 | Strings end at `10`, not `0`; stopping at zero ate the record terminator |
| Grey road rendered as black stone | Floor ids are one-based into `flo.dat` |
| Objects with negative ids at the region corner | Object blocks use `getSmart`, not the model-delta `getSmartB` |
| Everything white in a saved PNG | Palette returned `0x00RRGGBB`; a zero alpha byte renders as white |
| World flat and muddy | Cache colours are HSL indices, not RGB; the gamma of 0.8 is what lifts them |
| "You can't attack that" on a farmer | Click sent option 0 as "attack"; a man's option 0 is "Talk-to" |
| Clicking an NPC on a slope walked past him | Click was unprojected to a tile; a sprite stands up from its tile |
| NPCs standing in the river | Spawn picked random offsets without checking the terrain |
| Grey slabs in the water | Walls were drawn without asking whether their tile is water |

## Test suite

At the time of this pass the suite reports **213 passed, 0 failed** with
`--cache assets\cache317` (205 tests run standalone, 8 cache integration tests;
the 5 live-server tests run only with `--live`, giving 218 passed against a
running server).
