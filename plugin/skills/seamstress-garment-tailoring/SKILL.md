---
name: seamstress-garment-tailoring
description: >-
  Build layered, sewn and draped outfits on a custom avatar in Seamstress through its MCP server or a Python script:
  reading a concept, loading and measuring the body, fitted templates, drafting, sewing, layering with frozen garments,
  fold lines (cuffs, collars, creases), hoods, pockets and trim, hardware, shaped folds (pull_cloth, drag,
  set_creases), wrinkles matched from a reference picture (match_wrinkles), pattern alterations (alter_pattern),
  gathers, elastic and bunching (gather_cloth), fabric drape tests, snapshots, textures painted from a concept
  (project_texture), and checking the result (check_pattern, check_layers, critique_outfit, compare_fit_by_region,
  compare_to_reference, pick_render). Use when designing, fitting or polishing clothing in Seamstress.
---

<!-- Generated from docs/skills/seamstress-garment-tailoring/SKILL.md by plugin/scripts/sync_skill.py. Do not edit this copy: edit
     the source and run the script again. -->

> Paths in this skill (`docs/`, `samples/`, `src/`, `scripts/`) are relative to the Seamstress checkout.

# Seamstress garment tailoring

Worked example: `samples/gus-mechanic/scripts/build.py` builds Gus's mechanic outfit from his concept art
(`.dream-loop/concept.png`): canvas cargo trousers with knee panels, a black tee, a charcoal zip hoodie whose hood
lies pushed down over the jacket's collar, and an open canvas jacket with sleeves ending mid-forearm in turned-up cuffs,
chest pockets, a name patch, pens and snaps, plus a shop rag. Stages `pants tee hoodie jacket trim hood accessories
check paint finish` each save a project and can be re-run alone; the whole build takes about 3-4 minutes.
`build_v2.py` is the same outfit rebuilt with the agent tools (drape-tested fabrics, `check_pattern` before every first
simulation, `check_layers` after every layer, fit-driven `alter_pattern`, channel-bunched sleeves, a snapshot
before/after picture per stage); it writes `Gus-mechanic-v2.*` and works in `.tools/gus-outfit/work5`. Tool
reference: `docs/MCP.md`.

## How to work

- **Read the concept before building.** Crop it (neck, sleeves, waist, legs) and say in words what each garment does
  and how they relate: "the hood comes up out of the hoodie inside the jacket and lies over its collar", "sleeves
  pushed to just below the elbow with chunky rolls", "three or four folds stacked on the boots". The relationships are
  what people notice; a layer that reads as part of the wrong garment is wrong however good its folds are.
- **Build from the skin out**, one layer per stage, each saved, so a stage can be redone without the rest.
- **Look after every stage**: `render_preview` of the whole figure, then close-ups (`focusPieceId`, `spanCm`) of the
  places that matter, front, side and back. Read `openSeams`, peak speed and the critic's list; do not trust one view.
- **Change one thing at a time** and keep the last good version: `snapshot` `save` before an experiment, `compare`
  (with `render: true`) after it, `restore` if it is worse (or a copy of the script or the project between sessions).
  When a result someone liked gets lost in later changes, go back to it and bring the new things in one by one.
- **Name what you see by asking, not guessing.** `render_preview` with `labels: true` writes each piece's name on it
  and draws the seams in their colours; `pick_render` with pixels of a render returns the garment, the piece, the
  place on its pattern (`patternCm`, what `pull_cloth` and `add_patch` take) and the nearest edge.
- **When the same idea fails twice, find out why before a third try.** Render the intermediate states (after each
  pull, before the settle) and work out what the solver is doing. Many failures here were the method, not the numbers:
  a straight seam that cannot cup a head, layers that force cloth to one side, a pull that moves cloth through what
  is in its way.

## Start

1. Call `get_project_summary` and read `server.staleWarning`. If it is set, rebuild before doing anything. The running
   server's exe is locked, so build a private copy (`~/.dotnet/dotnet.exe build src/Seamstress.Mcp -c Release -o
   <scratch>/mcp`) and point the script's `SEAMSTRESS_MCP` at it. A connected MCP session only picks up a new build
   after a restart.
2. Check `live_link` (or `liveLink` in the summary): with the Seamstress window open, the tools work on the user's
   open project, live. They watch, each call is one undo step, and `simulate` drapes in their window. Ask before
   `open_project` or `new_project` there (refused over unsaved changes). Build a whole outfit headless with
   `scripts/mcp.py` (a stdio client, headless unless `live=True`), then load the result into the window with a live
   client's `open_project`.
3. `load_avatar` takes OBJ, binary FBX or glTF/GLB directly and reports which meshes it used and skipped. Drape on the
   pose the garment will be skinned to (the file's rest pose); use `step_pose` only for a different final pose.
4. Read the `tape` block it returns: girths per leg and arm, crotch, armpit and neck heights, arm axis, droop and
   length, and `shoulderRidge`. The arm's `axis` and `lengthCm` place sleeves and turn-ups.

## Templates first

`add_template_garment` cuts a Fitted Tee, Trousers, Jacket or Hoodie to the measured body. It returns every piece with
named edges and points, ready for patches and pulls. Each template goes one layer above what is already worn, with a
body offset just clear of it. Draft by hand only what no template covers.

- Options: `easePercent` (negative for a close under-layer), `extraLengthCm`, `particleDistance`, `sleeves` (`none`,
  `short`, `long`; `none` to add your own with `add_tube`), `hood`, `openFront` + `frontGapCm`. Trousers also take
  `outseamBackCm` (moves the side seam back so pockets on the front's outer edge sit on the side of the leg) and
  `hemGirthCm` (a narrow opening; started inside a high shoe it tangles, so keep it wider than the shoe).
- Real layers under a jacket: a tee and a hoodie with sleeves (`sleeves: "short"` when the jacket's sleeves are pushed
  up, so nothing shows below them). A hoodie under a jacket: `easePercent: -4`, `extraLengthCm: -4`, `bend` about 62,
  `hood: false` (the hood goes on later, over the jacket's collar).
- Trousers: `easePercent` 3-4. Roomier reads as a costume. `extraLengthCm` about 8 for hems that stack on the shoes.
- Template canvas starts at `bend` 78 and 3 mm. Raise it for stiff workwear (see Stiffness).

## Drafting by hand

- `add_piece` with `drawnOn: "front"` or `"back"`: draw in body centimetres (x towards the avatar's left, y above the
  floor) and the piece lands where it was drawn. Draw the left piece once and add the right with `mirrorX`.
- Name every edge you will sew (`edge` on the point it leaves). Use the same names on front and back
  (`side_l`, `side_r`, `sh_l`, `sh_r`) and sew them with one `sew_named` call.
- Leave `reversed` out: the direction that does not twist is worked out from where the pieces are.
- An edge sews to one other edge. To sew one long edge to several pieces, add points along it so each stretch is its
  own edge.
- A back piece's own pattern x runs the other way (pattern x = -body x). This applies to everything that takes a point
  on a piece, such as `add_patch` and `pull_cloth`.
- `arrange_piece_3d` places a piece in 3D before it drapes: position, rotation (degrees about X, then Y, then Z, world
  axes) and `curvature` (a cylindrical wrap; its sign decides which way it curls). To tilt a piece within its own
  plane, rotate about its local Z first and convert (`Workspace.ToEuler`); rotating the result in place moves the
  pivot, so place it by a known point (the back of a neckline) rather than its centre.

## Changing a pattern that is already sewn

- `alter_pattern` makes tailor's alterations and keeps the seams equal: `lengthen`/`shorten` at a line across a piece,
  `widen`/`narrow` at a line down it (or any `line`), slash and spread with a `hinge` (flare a hem without touching the
  waist), `take_in`/`let_out` an edge and its partner with an optional taper. The sewn neighbours (`propagate`) and
  the piece's twins (the other sleeve) follow; draped pieces keep their drape, so simulate and the change settles in
  from where the garment was. Read `advice` for seams that now differ by more than 3 mm.
- Let out or take in edges whose ends meet other sewn edges at a corner one at a time and read `advice`: on
  trousers, letting out the outseam came out clean, but letting out the inseam as well slid the knee corner differently
  on the front and back and left their thigh inseams 22% apart. Placements measured from named points (pockets, knee
  patches) must be re-read after an alteration (`build_v2.py` refreshes them).
- Use it instead of moving points by hand when a hem is too high in `compare_fit_by_region` (`hems.lengthenCm`) or a
  band is too wide or tight: it is one undo step and leaves edge numbers and seams as they were.
- `gather_cloth` puts fullness in on purpose: `gather` (a longer edge sewn to a shorter, ratio 1.2-2.5), `elastic`
  (a band along an edge shrunk at rest, `shrink` 0.8) and `bunch` (a band across a piece shortened at rest so it
  ruches, with `creases: true` to keep the folds: a cheaper pushed-up sleeve than pulling).

## Layering: freeze what is finished

- **Assemble each layer over the body first, then freeze what is under it and let it settle again.** A garment frozen
  (`set_garment` `frozen: true`) holds still and is always collided with, so the next layer lies on the real cloth
  under it instead of just keeping a body offset. Freeze *before* the next layer is sewn together and its flat pieces,
  placed round the body, get trapped against the frozen cloth: seams 15-18 cm open. Order per layer: drape it, freeze
  the layers under it, simulate it again. Add sleeves before freezing what they pass over.
- **Unfreeze what must move past the garment you are draping.** Trim sewn onto trousers drapes on the frozen trousers;
  but a belt loop under a frozen hoodie hem, or a hood sewn under a frozen jacket's neckline, is pushed off its stitch
  line. Freeze only the layers the new one should rest on.
- Keep fabric `thickness` real and give each hand-made garment worn over another a `bodyOffsetMm`: the offset of the
  layer below, plus its thickness, plus a little air. Templates and `add_patch` set this themselves.

| Garment | thickness | bodyOffsetMm |
|---|---|---|
| Canvas trousers | 3.2 | 0 |
| Tee (over the waistband) | 1.6 | 3.5 |
| Canvas jacket | 3.2 | 8.5-13 |
| Jacket collar | 3.4 | about 21 |
| Hood roll, hood | 3.2-4.6 | 22+ |
| Hanging accessories | 1.6-3 | 9.5+ |

- **Layer order decides which side cloth ends up on.** Between garments on different layers the solver always puts the
  higher layer outside the lower one. On the same layer it keeps each bit of cloth on the side it is already on. A
  garment that is both inside and outside another (a pushed-down hood: its base inside the jacket's neckline, its body
  over the jacket's back) must be on the same layer while it moves, and moved to the outer layer once settled:
  `tuck_layers` and the critic treat the lower layer as the inner one and would tuck it under.
- `check_layers` lists every place an inner garment pokes through an outer one (both pattern places, depth, area, a
  `look` camera) and whole pieces on the wrong side (`piece_outside`: a hood that ended up over the cloak). Fix the
  wrong-side pieces first (`reset_drape` and simulate, or change `layer`), then `tuck_layers`, then check again.
- `selfCollision` on `simulate` turns on cloth-to-cloth contact between everything simulated. Use it for trim on a
  loose host and hems stacking on boots. Do not run a whole jacket with it after it has doubled-over parts (turned-up
  cuffs, folded collars): it puffs up and opens its seams. Prefer frozen layers.
- The project's own `simulation.selfCollision` is what the app uses when someone presses Simulate; the MCP flag does
  not change it.

## Sewing and simulating

- **Before the first simulate of a garment, `check_pattern`**: twisted seams, an edge sewn twice, edges whose lengths
  differ (ease, gathers or a mistake), pieces sewn to nothing, pieces arranged inside the body or facing inward, seams
  whose straight line runs through the body. Each issue has a `fix`. It takes a moment; a bad seam costs a whole drape.
- One `simulate` at the fabric's real friction is enough: a piece slides freely until its own seams have closed.
- Read `openSeams` after every simulate: wrong way round (`reverse_seam`), blocked or too short (add ease, move the
  seam clear of the body), or still moving (simulate again). A gap equal to a body part's width means the piece cannot
  get round it.
- A tube must be wider than the limb plus the room the garment keeps for the layers under it. `add_tube` with `limb`
  returns `fitWarning` with the minimum; a cuff cut tighter than the forearm to make it grip does not close (seams
  14 cm open).
- Open fronts: sew a temporary stay strip between the two front edges, simulate and shape everything on that garment,
  then `delete_piece` the stay. The front gap (`frontGapCm` on the hoodie and the jacket) sets how much of the layer
  under shows; the hoodie's front edges showing beside the zip is part of what makes its hood read as the hoodie's.
- The simulation does not give the same result twice. Give loose cloth enough frames to settle every time rather than
  tuning numbers to one lucky run.

## Fold lines

`add_internal_line` with `foldAngle` folds the cloth along a line and keeps it folded. The mesh follows the line.
Adding one clears the piece's drape, so add them before draping, or through `match_wrinkles` (which keeps the drape).

- **Valley and mountain.** A valley fold turns the cloth towards the side the piece faces: the end of a sleeve turned
  back out over the sleeve is a valley; a mountain tucks it inside. Check a new fold with a close-up from front and back.
- **Turned-up cuff:** a line straight across the sleeve tube 6 cm from its end, `foldAngle` 176, valley, strength 85-88,
  `thickness` 3.8 mm. Cut the sleeve to end mid-forearm (on Gus, 33 cm from the shoulder before the turn-up) and
  lengthen it a little afterwards (`shrinkWarp` 1.1) so it bunches above the cuff.
- **Collar:** `add_collar` (`heightCm` 8-10, `flarePercent` 30) with a roll line across it about 3.2-3.8 cm up,
  `foldAngle` 172, valley: a stand and a fall.
- **What does not work:** rings of fold lines round a tube to concertina a pushed-up sleeve (a ring fold would have to
  shrink the tube's circumference; stretch-resistant cloth will not, and stays straight). A hem fold whose end meets
  a stitched edge tears those stitches open; stop it short or leave it out.
- `add_dart` and `add_pleats` take in shape; pleats stitched down carry a skirt without a waistband.

## Pushed-up sleeves

What worked: the turned-up cuff above, the sleeve cut to end where the concept's does, a little extra length for
bunching, then the sleeve's rolls matched from the concept (`match_wrinkles` with `pieceIds` the sleeves) and creases
set. In `build_v2.py`: the sleeve cut 7 cm long, draped, then `gather_cloth` `bunch` between 12 and 28 cm from the
shoulder, `percent` 45, `channelCm` 2.5 (the band keeps its length and the strips along the underarm seam draw it in,
so it buckles; without channels the band only gets shorter). Stiff canvas buckles into soft folds rather than the
concept's chunky rolls; the channel strips read as stretched in `critique_outfit` (they are meant to be). What did not:
- Shoving a wrist-length sleeve up with `pull_cloth`: it grabs patches, not a whole ring, so the cuff comes out
  scalloped and spiky, and pinned rolls leave spikes. Let go, it slides back to the wrist.
- A cuff tighter than the forearm so it grips: the tube cannot close.
- Hand-sculpted rings (pulls outward round the sleeve): subtle at best, and pulls straddling the underarm seam tear it.

## Stiffness and shaping folds

- **Choose the fabric by testing it**, not by guessing numbers. On Gus it showed that the old "stiff canvas" (bend
  89-93 at 0.85 cm spacing) drapes like jersey (0.34) and that bend 100 reaches only 0.45 at that spacing: the
  stiffness has to come from set creases. `fabric_drape_test` drapes a 30 cm circle over an
  18 cm pedestal (a virtual Cusick tester; the open project is untouched) and returns the drape coefficient, folds and
  hem drop for up to 8 fabrics at once, with a picture. Real cloth: soft jersey and silk 0.2-0.4, shirting 0.5-0.7,
  denim and canvas 0.7-0.9. Test at the garment's particle spacing (`copyFromPieceId` does this).
- Canvas, denim and workwear read stiff: `bend` 84-93 (stiffness rises tenfold every ~29 points), `thickness` about
  3.2 mm, `stretch` 95+. Below about 65 they fold like a knit.
- Stiff cloth will not hold folds you push into it: shape it while soft, then `set_creases` (80-92%), then stiffen.
  The worn-canvas recipe for trousers: drape at `bend` about 58 with extra length; lay in the concept's creases
  (`match_wrinkles`, below) and simulate; `pull_cloth` with `hold` (knees down towards the shoes so the shins stack, a
  break above the knee, diagonal pulls from the crotch, a push down just above the hem); `set_creases`; unpin; raise
  `bend` to canvas and simulate briefly.
- Set creases hold stretch: deep folds leave the critic reporting 17-25% stretch hotspots on the trousers. That is the
  price of the folds; `ease_pattern` would clear the creases.
- Creases belong to the mesh they were set on: changing a piece's outline or particle distance drops them.

## Pulling cloth

- `pull_cloth` (default) grabs a patch round a pattern point and moves it straight to each step's target, a new short
  simulation per step, without cloth-to-cloth contact: good for shaping one garment, but the grabbed cloth goes through
  whatever is in its way.
- `withGarments` (IDs, or `all` not frozen) simulates other garments with it, colliding (`selfCollision` on). Add
  `looseCm` (10-15) so they move only near the pulled cloth and are held still elsewhere: a hood dragged down tugs a
  jacket's neckline without pushing the whole jacket about. Without it the jacket is pushed around and opens seams.
- `drag: true` takes hold with the solver's own hand (the app's Pinch tool) and leads it through `viaCm` waypoints in
  one continuous simulation, at most 1.5 m/s, everything colliding on the way. The core of the grab follows the hand
  exactly, through anything, so lead the hand round what should stay on the other side (up and back over a head, then
  down behind it).
- **Targets must be reachable.** Cloth sewn elsewhere limits where its other parts can go: a hood's face opening is
  sewn at the front of the neck, so its crown cannot go 30 cm behind the neck without tearing it off the neckline.
  Ask where that point is on a real garment (a dropped hood's crown lies on the upper back) and pull it there.
- `hold: true` keeps the grabbed cloth pinned; `creasePercent` sets creases before letting go.

## Hoods

What makes a hood read as a hood rather than a draped cloth: its sides standing up round the neck, its edges coming
down the front to the zip, its back seam running down the middle, some body, and a colour a shade apart from the
jacket. What makes it read as the hoodie's rather than the jacket's: the hoodie's own fronts visible running up into it.

- **Pushed down over a jacket (the build's recipe):** after the jacket and its trim, `add_collar` on the jacket (the
  collar, frozen jacket); then, with the jacket and collar unfrozen, `add_collar` on the hoodie with `rollCm` 4.5,
  `heightCm` 22, `frontPercent` 88 (a thick neck roll) and `add_hood` (`lengthCm` 28, `widthCm` 24, `easePercent` 28,
  `frontPercent` 100, soft fleece) laid down the back; drape them, then freeze the jacket and settle them again.
  Frozen while they drape, the jacket traps them under its neckline, where they are sewn.
- Hoods are cut with a bowed back seam (as real hoods are), so they hold volume and cup a head.
- **Holding a hood up with a collision form:** `add_collision_form` with `around: "head"` and `garmentId` the hoodie
  puts a sphere a little larger than the measured head where the hood goes; only the hoodie touches it. Drape the hood
  over it, freeze the hoodie, then `set_collision_form` `collides: false` so the hood keeps its shape on its own.
  Forms are static and are left out while an animation plays (see docs/MCP.md, Collision forms).
- **Worn up, then pulled down (layered, experimental):** `add_hood` with `up: true` places the panels round the head
  from the measured head; a roomy hood slides off unless the top of its middle seam is held on the crown (`pull_cloth`
  `hold`). Put it on with the hoodie, freeze it while the jacket goes on (the jacket closes over its base), then put
  the hood on the jacket's layer and `drag` it by the crown up and back over the head to the upper back, with
  `withGarments` the jacket and `looseCm` about 12, let go, settle, and move it to the outer layer. It gives natural
  folds but varies from run to run, and a jacket collar between the two pushes the hood's base off the neckline; the
  build keeps the laid-down recipe, and the layered version is the scratch alternative.

## Wrinkles from the concept

`match_wrinkles` reads the creases in a reference picture (dark valleys of the folds; `include: "both"` adds the lit
ridges), follows them onto the outfit seen from the same view, and writes an overlay to check: the reference with the
wrinkles found | the outfit with them laid on.

- **Report first** (no `apply`): look at the overlay. Lines on structural edges (pocket outlines, a jacket's hem or
  front edge, a belt, glasses) are not wrinkles. Narrow it with `bandPercent` (the heights of the figure to read:
  `[55, 97]` for trousers, so a jacket hem or a holster over the hips is not taken for trouser creases), `garmentIds`
  and `pieceIds` (sleeves, not fronts where pockets go: folds under a pocket stop it sitting).
- **Apply while the cloth is soft**, simulate so it buckles along the new fold lines, then pull and `set_creases`. On
  cloth whose creases are already set they barely show. Running it again replaces its earlier lines (named
  `wrinkle N`). Gus: `foldWidthPercent` 0.6, `sensitivity` 0.7, `maxAngle` 50 trousers / 40 sleeves, strength 55.
- **The feel report** (`feel`, on by default) reads the outfit's own render the same way and compares, per region,
  how many creases, how much, and which way they run, with a hint ("far fewer creases than the reference: add folds
  here"). Use it to decide where to pull and crease. The render is lit differently from the reference, and long
  vertical lines in the render (gaps between legs, shadows) can count as creases: trust the balance and directions
  more than the numbers, and look at the pictures.

## Blocks and trim

- `add_patch` on a draped host: `kind` pocket (top open), flap (top sewn), patch (all round); footprint in the host's
  pattern centimetres. `easePercent` 4 lies nearly flat, 12-15 puffs, 30 makes a bellows. `acrossEdge` centres it on
  a seam; `stitchEdges` sews chosen edges only.
- Give each layer of trim its own `level`: chest pockets at 2, flaps or a name patch over them at 3. Drape trim on its
  frozen host.
- **Trim goes on after anything that moves its host.** Pockets sewn on before the jacket was pulled about were left
  sunk into it or 30-40 mm off.
- Keep trim clear of seams and armholes: a chest flap 1 cm from the armhole seam would not lie flat. When a garment's
  front edge moves (a wider front gap), placements measured from it move too.
- `add_hardware` for snaps, buttons, pens, tool handles: pinned and attached to the piece it is put on, carried along
  rigidly when that piece moves. Put it on the piece it sits on.
- Set a garment's material before adding trim to it: patches take their host's fabric.

## Materials

- `set_material` with `tileCm`: the real width one copy of the texture covers. Leave `color` out with a texture.
- `repeat: 0` fits one image to one piece; `scripts/paint.py` paints such images per piece: weave, tone-on-tone
  topstitching, wear on the edges.
- `project_texture` paints the concept itself onto the draped pieces from the view it shows (one texture per piece,
  only where that piece is in sight there; the rest takes its mean colour). Project a back view onto the same pieces
  with `unseen: keep`. The art's own shading is baked in, so flat-lit art works best; drape first.
- Layers need value contrast to read apart: the hoodie's fleece a shade lighter than the jacket's canvas, the tee
  darker. Check the palette's neutrals against the reference: a slight red or blue cast in dark canvas reads as
  plum or purple.

## Verify

1. After every simulate: `openSeams` empty, peak speed under 0.3, `penetratedVertices` 0.
2. `check_layers` after each layer is draped (quick, complete for layering). Before showing anything, `critique_outfit`: fix every critical and major problem (each has a place, a `fix` and a
   `look` camera), then call it again. For `layer_show_through` and `hem_order`, `tuck_layers` moves just the cloth
   that shows back under, without simulating (check the layer order first: see Layering).
3. `render_preview` after every stage: the whole figure, then close-ups with `focusPieceId` or `focus` + `spanCm`.
   No window needed; about a second.
4. With concept art, `compare_to_reference` (silhouette overlap, widths by height, colour per region, a side-by-side
   picture), `compare_fit_by_region` (per height band, how many cm too wide or narrow on each side, which piece makes
   the edge, and each hem against the reference's edges: fix with `alter_pattern`) and `match_wrinkles` without
   `apply` (the wrinkle feel per region). Judge from the pictures; the numbers
   say where to look. A pose or accessories that differ from the concept (a tool belt left out) lower the scores
   without the clothing being worse.
5. For lighting and shell thickness, the live window:
   `Seamstress.exe <project> --gpu --view garmentclean --camera yaw,pitch,distance,tx,ty,tz --screenshot out.png --timeout 60`,
   or render the exported `.glb` in Blender with `scripts/render.py`. Judge light on the cloth, never on the avatar's
   skin (an imported body's normals can face inwards).
