# Seamstress MCP server

`src/Seamstress.Mcp` is a stdio [Model Context Protocol](https://modelcontextprotocol.io) server that lets an assistant
(or a script) draft, sew, drape and export garments without the desktop window. It uses the same core and the same
CUDA solver as the app, and reads and writes the same `*.garment.json` projects.

```
dotnet build src/Seamstress.Mcp -c Release
```

Register `src/Seamstress.Mcp/bin/Release/net8.0/Seamstress.Mcp.exe` as a stdio server (see `.mcp.json`), or install the
Claude Code plugin in [`plugin/`](../plugin/README.md): the server, the tailoring skill and `/dress`, `/critique`,
`/fit-check` and `/compare` in one step.
`get_project_summary` reports when the server was built and warns when the source next to it is newer: a server that
was never rebuilt silently lacks the newest tools. Rebuild and restart it when you see that warning.

For a complete worked example see `samples/gus-mechanic/scripts/build.py` (a 14-garment outfit built in about ten
seconds) and the tailoring guide in `docs/skills/seamstress-garment-tailoring/SKILL.md`.

## Working in the open window (live link)

When the Seamstress window is open, the server works on the project the user has open there instead of a project of
its own. The user watches every change appear in the 2D and 3D views, and can undo it: each tool call is one undo
step named `Agent: <tool>`.

- **Where it works is settled at the first tool call:** live when a window is open, headless otherwise. It does not
  change on its own after that. `live_link` reports which (`action: "status"`), connects to a window opened later
  (`"connect"`) or switches to a headless project (`"headless"`). `get_project_summary` shows the window under
  `liveLink`.
- **`simulate` runs live:** the window's own simulation runs for the frames asked for, so the user sees the cloth
  drape, and the reply is the usual report. Everything sewn onto the garment simulates with it, as when the user
  simulates. If the user stops it or edits meanwhile, the reply says so.
- **The user's work is safe:** `open_project` and `new_project` are refused while the window has unsaved changes;
  ask the user to save first. A tool that fails leaves nothing behind.
- **Scripts:** `samples/gus-mechanic/scripts/mcp.py` builds headless (it sets `SEAMSTRESS_LIVE=0`); pass `live=True`
  to work in the window. Any client can set `SEAMSTRESS_LIVE=0` for a project of its own.
- **How it connects:** the window listens on a port on this computer only (127.0.0.1) and writes the port and a
  random key to `%LOCALAPPDATA%\Seamstress\live-link.json`, which only the user's own processes can read. Calls
  without the key get no answer. Automated runs of the app (`--smoke`, `--screenshot`) do not listen.
- **Builds:** the tool code lives in `src/Seamstress.Agent`, shared by this server and the window. Building the app
  or the tests does not touch this server's folder, so they build while an agent is connected; this server itself
  still has to be stopped (or built elsewhere with `-o`) to be rebuilt.

## The short version

1. `load_avatar` a body (OBJ, binary FBX, glTF/GLB). The reply has tape measurements: girths per limb, crotch, armpit
   and neck heights, arm axes and the shoulder ridge, and `skeletonJoints`: above 0 when the body is rigged.
2. `create_garment` for each layer. Give a garment worn over others a `bodyOffsetMm` (room for what is underneath)
   rather than a large fabric thickness.
3. `add_piece` with `drawnOn: "front"` or `"back"`: draw in body centimetres (x = cm towards the avatar's left, y = cm
   above the floor) and the piece is placed where it was drawn. Name the edges with `edge` on the points.
4. `sew_named` front to back by edge name; `sew_edges` for the rest. The direction that does not twist is chosen for you.
5. `simulate`. Read `openSeams`: each entry names the seam, how far apart it is and why.
6. `add_tube` for sleeves and cuffs, `add_patch` for pockets, flaps and patches (also across a seam), `add_hardware`
   for snaps, buttons, pens and tools.
7. `set_material` with `tileCm` (texture size in real centimetres), `render_preview` to look, `export_garment`.
   On a rigged body, `export_garment` with `rigged: true` writes `.glb`/`.gltf`/`.fbx` ready to animate (below).

## Tools

| Task | Tools |
|---|---|
| Project | `new_project`, `open_project`, `save_project`, `get_project_summary`, `export_garment` (.glb .gltf .obj .fbx .svg), `live_link` (work in the open window or headless), `snapshot` (save, restore, compare named copies) |
| Body | `load_avatar`, `get_avatar_landmarks`, `list_body_profiles`, `save_body_profile`, `load_body_profile`, `step_pose`, `play_animation`, `refit_garment_to_body`, `inspect_metahuman_dna` |
| Garments | `create_garment`, `set_garment` (name, layer, body offset, mesh density, thickness, visibility, `frozen`, `deactivated`, `inflation`), `add_template_garment` (fitted tee, trousers, jacket and hoodie cut to the body; trousers take `outseamBackCm` and `hemGirthCm`) |
| Pieces | `add_piece`, `add_rectangle_piece`, `mirror_piece`, `cut_piece`, `inset_band`, `delete_piece`, `arrange_piece_3d`, `layout_pattern`, `import_mesh_as_pattern`, `alter_pattern` (lengthen, widen, slash and spread, take in; seams stay equal), `gather_cloth` (gathers, elastic, bunching) |
| Shaping inside a piece | `add_internal_line` (a line the mesh follows; with `foldAngle` a fold line: crease, cuff, lapel roll), `set_fold_line`, `delete_internal_line`, `add_dart` (`atCm`, `widthCm`, `lengthCm` or the point), `add_pleats` (knife pleats along an edge: `count`, `depthCm`, `fromCm`, `toCm`, `stitchDownCm`) |
| Sewing | `sew_edges`, `sew_named`, `auto_sew`, `sew_surface_stitch`, `reverse_seam`, `delete_seam` |
| Blocks | `add_patch` (patch, pocket, flap; on a piece or centred on a seam), `add_tube` (sleeve, cuff, leg), `add_collar` (stand, gathered cowl, or with `rollCm` a padded roll such as a pushed-down hood), `add_hood` (laid down the back, or with `up` worn on the head), `add_hardware` (snap, button, rivet, bar, buckle, pen, handle, wrench, custom) |
| Fabric and look | `set_fabric`, `set_material`, `pin_piece`, `set_creases`, `fabric_drape_test` (virtual drape tester), `project_texture` (paint a concept onto the pieces) |
| Collision forms | `add_collision_form` (sphere, capsule or box; `fitToGarment`, or `around: "head"` for holding a hood up), `set_collision_form` (move, turn, resize, `collides`, `visible`, friction, `garmentId`), `delete_collision_form`; `get_project_summary` lists them |
| Simulation | `simulate`, `set_quality` (draft or final), `pull_cloth` (with `withGarments`, other garments move with it and collide; with `drag`, led like the app's Pinch tool through `viaCm` waypoints), `match_wrinkles` (the wrinkles of a reference picture laid in as fold lines), `reset_drape`, `inspect_fit`, `fit_map` (stretch, pressure and distance to the body, with the worst places), `ease_pattern` (let the pattern out where it is stretched across, row by row; reports first, `apply` changes it), `locate_on_piece` |
| Looking | `render_preview` (shaded and textured PNG from any angle, framed on the figure, a point or one piece; 2D pattern SVG; with `labels`, piece names and seams drawn on), `pick_render` (what piece and pattern place is under a pixel) |
| Checking | `critique_outfit` (ranked list of concrete problems, each with a place and a suggested fix), `compare_to_reference` (render with a reference picture's camera, side by side, with silhouette and colour scores), `tuck_layers` (put inner layers showing through, or hems over the layer worn over them, back under it without simulating), `check_pattern` (before simulating), `check_layers` (every show-through), `compare_fit_by_region` (cm too wide or narrow per height band, hems) |

Edges can be given by number or by name everywhere. A back piece is turned round, so its own pattern x runs the other
way (pattern x = -body x) when you refer to points on it, for example in `add_patch`.

## Collision forms

A collision form is a rigid sphere, capsule or box that pushes the cloth out while it simulates, like a dress form or
a mould. Forms are saved with the project and shown as ghosts in the app; they are never exported. Sizes are in cm,
positions in metres in the avatar's space; `garmentId` limits a form to one garment (by default every garment
collides with it), and `collides: false` turns it off without deleting it.

- **A hood worn up:** `add_collision_form` with `around: "head"` (a sphere on the measured head, a little larger
  than it) and `garmentId` the hoodie, so only the hoodie touches it. Drape the hood over it, freeze the hoodie (or
  the hood's garment), then `set_collision_form` with `collides: false`: the hood keeps its rounded shape and no
  longer needs the form.
- **Collars and shoulders:** a capsule (`diameterCm`, `heightCm`, turned with `rotationDeg`) under a roll collar or
  along a shoulder, or a box (`sizeCm`) under a stiff stand, holds the cloth out while it settles.
- `fitToGarment` centres and sizes a form round a garment as it is now, as the app's **+ Collision Form** does.
- Forms are static: they stay where they were put, and `play_animation` leaves them out (the body would move away
  from them). While a simulation has a colliding form, or a garment with inflation, it runs on the CPU.
- **Inflation** (`set_garment` `inflation`, 0-100%) is a different thing: pressure that puffs a garment out from its
  own centre once its seams have closed, like a soft balloon. It only makes sense for closed pieces (a pillow, a puff
  ball); an open garment just balloons out of shape.

## Rigged export

`export_garment` with `"rigged": true` binds the garments to the avatar's skeleton and writes them as skinned meshes,
ready to animate in a game engine. It needs a body loaded from a rigged FBX or glTF (`load_avatar` reports
`skeletonJoints` > 0) and a `.glb`, `.gltf` or `.fbx` path; OBJ has no place for a skeleton. `"includeAvatar": true`
adds the body as a skinned mesh too. The reply's `joints` is the number of joints written.

```json
{ "path": "out/gus-outfit.glb", "rigged": true, "includeAvatar": true }
```

Each garment vertex takes the blended weights of the nearest body point; the weights are then smoothed over the cloth
so seams and loose cloth do not tear, and each vertex keeps its four strongest joints, normalised. The skeleton is the
body file's own (same joint names, bind pose as draped), so its animations play on the garments.

## Playing an animation

`play_animation` moves the avatar while every visible, unfrozen garment simulates on it, then reports how the cloth
held up. `animation` is `builtin:t-pose-to-a-pose` (arms lift level, then lower to 45°), `builtin:arm-raise`, or the
path of a rigged FBX or glTF/GLB with animation clips (`clip` picks one by name or number). A file's skinned body has
to be the avatar the garments are on (the file loaded with `load_avatar`, or a motion file with the same skeleton).
Pinned cloth and hardware ride on the body, keeping their place on it; frozen garments stay where they are.

- `frames` (default: the whole animation), `speed` (0.5 is slow motion), `blendInSeconds` (from the draped pose to
  the clip's first frame; 1 s for files), `substeps`, `selfCollision`, `cellCm` (the moving body's collision grid;
  1 cm, coarser is faster).
- The report: `peakSpeedMetresPerSec` (the fastest particle of the fastest frame), `peakSpeedMedianMetresPerSec`
  and `peakSpeedLastFrameMetresPerSec` (what `simulate` calls `peakSpeedMetresPerSec`: compare with that one; the
  highest of many frames is always larger, a body standing still included), `widestSeamGapMetres` and `openSeams` at
  the end, `penetration` (deepest cloth
  inside the moving body and how many particles went more than 2 mm in), and `timing` (ms per frame for the solver and
  for skinning and updating the body's collision field).
- `recordPath` writes the recording as a .glb point cache: one mesh per garment plus the avatar, one morph target per
  recorded frame (30 a second) and an animation of the weights. Blender imports it as animated shape keys; engines
  read it as morph-target animation.
- The drape and the avatar go back to how they were unless `keepResult` is true; then the avatar stays in the last
  frame's pose.

## Checking your own work

Before showing a result, check it yourself:

- **`critique_outfit`** (optional `garmentId`, `checkMotion`, `lookWorn`, `maxProblems`) returns the problems worst
  first. Each one has a `type`, a `severity` (critical, major, minor, hint), the garment and piece, `at` (3D point, m),
  `patternCm` (the same place on the piece's own pattern: what `pull_cloth` and `locate_on_piece` take), a
  description, a `fix` (a tool and its arguments where one fits, and a note) and `look` (`render_preview` arguments
  for a close look). It changes nothing. The checks:

  | type | finds |
  |---|---|
  | `open_seam` | seams and surface stitches still apart (as `openSeams`) |
  | `not_draped` | pieces never simulated, still flat where they were arranged |
  | `cloth_in_body` | cloth inside the avatar |
  | `layer_show_through` | an inner layer outside the outer garment where that garment covers it |
  | `hem_order` | the hem or opening of an inner layer lying over the garment worn over it |
  | `trim_floating`, `trim_sunk` | a patch standing off its host, or its host's folds poking through it |
  | `hardware_floating`, `hardware_sunk` | hard parts in the air over their cloth, or sunk into it |
  | `stretch_hotspot` | cloth stretched more than 8% over its cut size |
  | `still_moving` | cloth that moves on when simulated: each garment, with its trim, is simulated 24 frames and put back |
  | `looks_too_clean` | a soft hint: a garment meant to look worn (guessed from names, textures and set creases, or `lookWorn`) that is mostly smooth |

  Fix critical and major problems before showing the outfit; `checkMotion: false` skips the probe when time matters
  (it takes most of the few seconds a large outfit needs).
- **`tuck_layers`** (optional `garmentId`, `clearanceMm`, `passes`) fixes `layer_show_through` and `hem_order`
  without simulating: the inner cloth that shows is moved back under the garment over it, along the body's normal,
  with its neighbours and the panel sewn to it following, never closer to the skin than it was; where there is no room,
  the outer cloth is lifted instead. Only the drapes of the garments involved change. Use it when simulating the inner
  layer again does not settle under the outer ones (a crowded outfit: on Gus the hoodie keeps moving and opens its
  side seams). It returns what moved and the layering problems left.
- **`compare_to_reference`** (`referencePath`; `yaw`/`pitch` or `view`, `focus`/`spanCm` or `focusPieceId` like
  `render_preview`) renders the outfit with the reference's aspect and writes `*_compare.png`: reference, render,
  and the two silhouettes overlaid with the figures scaled to the same height. It returns `iou` (above 0.85 is
  close, below 0.7 the outline differs a lot), width ratios at nine heights, and per region (head, shoulders and
  chest, waist and hips, legs, feet) the two palettes and their CIELAB distance (`deltaE`: under 10 close, over 25
  clearly different). Look at the picture yourself: the numbers say where. A reference with a transparent or plain
  background segments well; a dark figure on a dark backdrop is reported as low contrast, and its silhouette numbers
  are not reliable.

## Things that go wrong, and what the server tells you

- **A seam will not close.** `simulate` and `inspect_fit` list it under `openSeams` with a hint: sewn the wrong way
  round (use `reverse_seam`), blocked by the body or cut too short (add ease or move the seam line), or simply not
  finished (`advice` says to simulate again).
- **Is it too tight, too loose?** `fit_map` gives the numbers behind the 3D view's fit maps for each garment: the range
  and mean of its stretch (strain against the pattern, 0.1 = 10%), pressure (0 free, 0.25 touching, 1 tight) and
  distance to the body (cm of air), the share of the cloth over and under each map's thresholds, and the worst places
  at least 8 cm apart with the piece, a body region ("front, left, chest"), the 3D position and the local pattern
  point that `locate_on_piece` takes. Simulate first: it measures the cloth as it lies.
- **Stretched because the pattern is too narrow.** `ease_pattern` (without `apply`) says which pieces it would widen, by
  how much and where, and which seams would then join edges of different lengths; with `apply: true` it changes the
  pattern, keeps the drape, and clears set creases on the eased pieces (they hold the stretch). Simulate, check
  `fit_map`, repeat while still over. Clear creases first if the garment has them: they can be the whole cause.
- **A cuff or sleeve is too narrow.** `add_tube` with `limb` compares the tube with the measured arm plus the room the
  garment keeps for the layers under it and returns `fitWarning` with the smallest circumference that can close.
- **A patch floats or sinks.** It belongs in a trim garment one layer out from its host with a little more body offset;
  `add_patch` sets that up. Do not raise its fabric thickness to push it out.
- **Stiff cloth springs back flat.** The solver bends cloth back towards its flat pattern. Shape the folds
  (`pull_cloth`, a softer first pass, a pose), then `set_creases`: the bending rests at the folded shape from then on,
  so canvas keeps its folds the way worn canvas does. `pull_cloth` with `creasePercent` does both. Saved with the
  project; `set_creases` with `clear` forgets them. In the app: the Pinch tool (G) drags cloth during a live
  simulation, its Grab slider sets how much it takes hold of, and Set Creases (K) keeps the result.
- **One garment should drag another.** `pull_cloth` normally simulates only the garment it grabs. With `withGarments`
  (garment IDs, or `all` for everything not frozen) those garments simulate too and the cloths collide
  (`selfCollision` defaults to on then), so pulling a hood down over a jacket drags the jacket's collar. Freeze what
  should not move (the layers underneath) first.
- **Pulling one garment over another.** `pull_cloth` moves the grabbed cloth straight to each step's target, through
  whatever is in the way. With `drag: true` it is taken hold of by the solver's own hand instead (the app's Pinch tool)
  and led through `viaCm` waypoints in one continuous simulation, at most 1.5 m/s, everything colliding on the way: a
  hood pulled up and back over the head, then down behind it, comes down over the jacket rather than through it. The
  core of the grab follows the hand exactly, so lead the hand round what should stay on the other side. Layers matter:
  between garments on different layers the solver always puts the outer one outside; on the same layer each bit of
  cloth stays on the side it is on (a dropped hood is both inside the jacket's neckline and outside its back). With
  `withGarments` and `looseCm`, those garments move only within that many cm of the pulled one and are held still
  elsewhere for the pull: the hood tugs the jacket's neckline without pushing the whole jacket about.
- **Wrinkles like the reference's.** `match_wrinkles` finds the creases in a reference picture (the shadowed valleys of
  the folds; `include: "both"` adds the lit ridges), follows them onto the outfit seen from the same angle and writes an
  overlay to check (the reference with the wrinkles found | the outfit with them laid on). With `apply` each becomes a
  fold line on its piece (named `wrinkle N`, replaced on a later run), keeping the drape. Apply them while the cloth is
  still soft, simulate so it buckles along them, then `set_creases`: on cloth whose creases are already set they barely
  show. `foldWidthPercent` sets the width of fold looked for (0.6 suits a full-length figure), `sensitivity` how many,
  `garmentIds` and `pieceIds` where (leave out garments the reference shows differently: lines along a jacket's edge land
  on what is under it when the jacket hangs more open), `bandPercent` which heights of the reference to read ([55, 97]
  for trousers, so a jacket hem or a belt over the hips is not taken for trouser creases).
- **How close is the feel?** `match_wrinkles` also renders the outfit as it is now from the same view, reads its
  wrinkles the same way and reports `feel` per region (shoulders and chest, waist and hips, legs): for the reference
  and for the outfit, how many creases, how much (`density`, comparable between the two) and which way they run
  (`across`, `diagonal`, `down`), with a hint ("far fewer creases than the reference: add folds here; the reference's
  run mostly across"). Use it without `apply` to decide where to pull, crease or lay in folds; the outfit's render is
  lit differently from the reference, so trust the balance and the directions more than the exact numbers.
- **A hood worn up.** `add_hood` with `up: true` places its two panels round the head, from the avatar's measured head
  (`BodyMeasurements.Head`); simulated, the middle seam closes over the crown. A roomy hood does not stay up by itself:
  hold the top of its middle seam on the crown with `pull_cloth` (`hold: true`) while it drapes or while the layers
  over it go on, then let go and pull it down. The middle seam is cut with a bow, as hoods are, so it cups the head up
  and keeps its volume down.
- **A big outfit simulates slowly.** Two things make it cheaper, as in Marvelous Designer. `set_garment` with
  `deactivated: true` leaves a garment out of the simulation entirely: not simulated, not collided with, so other cloth
  passes through it (it stays visible, drawn faded; `frozen: true` instead holds it still but keeps it there to collide
  with). `set_quality` with `quality: "draft"` meshes every garment no finer than about 2 cm (`draftParticleDistance`
  changes it; hard parts keep their detail); `"final"` refines back to each garment's own particle distance. Switching
  carries drapes and pins across through the 2D pattern, and the reply counts what was carried. Creases come back
  softer from Draft (`note` says so): `set_creases` again where fine folds matter. Refine to final before
  `export_garment`. `get_project_summary` reports `quality` and each garment's `frozen` and `deactivated`.
- **A pleated garment falls off.** `add_pleats` takes the edge in by `takenInCm`; the pleated waist must still be a
  little smaller than the body (cut it wider by that much, then a few cm snug). The pleats are stitched down
  `stitchDownCm` (default 8) from the edge, and that band carries the garment: with `stitchDownCm: 0` they are only
  tacked along the edge, open right below it, and the garment needs a waistband. Pleats drape with or without
  `selfCollision`. `add_dart` and `add_pleats` split the edge they work on, so later edges are renumbered and a seam
  already on that edge is taken off (the result says so): add darts and pleats before sewing, or sew by name.
- **A texture looks huge or tiny.** Use `tileCm`. `repeat` counts repeats across the garment's whole 2D layout, so the
  same number looks different on every garment. The colour multiplies the texture: leave it out to see the texture as
  it is.
- **A layer shows through the one over it.** The inner garment is larger than the outer one where they overlap, or
  the outer garment's `bodyOffsetMm` is too small for the folds underneath.

## Pointing at a render

- **`pick_render`** says what is under pixels of a `render_preview` image. Give it the same camera arguments
  (`views` or `yaw`/`pitch`, `width`, `height`, `focus`, `spanCm`, `focusPieceId`, `showAvatar`) and `points`
  (`[[x, y], ...]` in pixels, 0,0 top left, up to 2000). For each point it returns `hit` (`garment`, `body`, `nothing`,
  `outside`), the `view` of the panel it falls in, and for cloth the garment, the piece, `patternCm` (the place on the
  piece's own pattern: what `pull_cloth`, `add_patch` and `locate_on_piece` take), `nearestEdge` (`index`, `name`,
  `distanceCm` on the pattern) and `position` (3D, metres). The pixels are the render's own: both use one camera
  (`PreviewCamera`), and a pixel is looked up at its centre. A pixel on the outline that the render blends with the
  backdrop, or the darker line render_preview draws along a cut edge seen edge-on, may come back as `nothing`. With
  `pngPath` it also writes the render with the points marked. Changes nothing.
- **`render_preview` with `labels: true`** writes each visible piece's name on the piece (where most of it shows, in
  each view) and draws the seams along their edges in the colours the 2D view gives them (`PatternEditor.SeamColor`):
  solid for closed seams, and an open seam also gets dashed threads across its gap. Lines hidden behind the body or
  other cloth are left out. The result gains `labels`: `pieces` (name, view, the pixel the name is centred on) and
  `seams` (colour, the two pieces and edges, `open`, `gapCm`). Without `labels` the image and the result are as before.

## Fit against a concept, region by region

- **`compare_fit_by_region`** (`referencePath`; `view` or `yaw`/`pitch` as the reference shows; `showAvatar`, default
  true; `bands`, default 20; `toleranceCm`, default 2; `height`, default 800; `outputPath`, default `*_fit.png`)
  cuts the figure out of the reference (its alpha if it has one, otherwise the background grown in from the border, as
  `compare_to_reference`; `segmentation` says which and how sure) and compares its silhouette with the outfit's from
  the same view, in height bands from the top of the figure (0%) to the feet (100%). Both figures are scaled to the
  same height, the render's as measured with its camera (`figureHeightCm`; `avatarHeightCm` for comparison), so the
  centimetres are the avatar's. Per band: `reference` and `render` give `leftCm`/`rightCm` (how far the figure reaches
  from its centre line on each side of the image) and `widthCm`; `renderMinusReferenceCm` is positive where the render
  reaches further out (too wide); `renderEdgePieces` names the piece making the render's edge. `sides` says which of
  the avatar's sides is on each side of the image (front and back views). `hints` merge neighbouring bands into
  sentences, largest first ("Image left (avatar's right) at 35-45% height (waist_hips): render 3.1 cm too wide (reaches
  further out than the reference), piece Sleeve."). `hems` give each garment's lowest edge (`hemAtPercent`,
  `hemAboveFeetCm`) against the nearest edge running across the reference's figure (`referenceEdgesAcrossPercent`:
  hems, belts, cuffs, boot tops): `lengthenCm` above 0 means the reference's edge is lower. The overlay shows the
  reference dimmed, its outline in red and the render's in cyan (scaled and centred the same), the bands that differ
  marked in yellow with their centimetres, render hems dashed cyan and the reference's edges as orange ticks. A
  reference in another pose, cropped, or on a busy background throws the numbers off: look at the overlay first.
  Changes nothing.

## Painting from a picture

- **`project_texture`** (`referencePath`; `view` or `yaw`/`pitch`; `garmentIds`, `pieceIds`; `pxPerCm`, default 4;
  `maxSize`, default 2048; `blend`, default 1; `unseen`: `mean` or `keep`; `align`: `figure` or `camera`; `height`,
  default 1000; `outputDir`, default `<picture>_textures` next to it) projects a picture onto the draped garments from
  the view it shows and bakes one texture per piece. Every texel of a piece is followed to its point on the drape, seen
  from that camera, and checked against what render_preview would show there (the same piece, at the same place of its
  pattern: not behind the body, another piece or a fold of itself); in sight it takes the picture's colour (mixed with
  what the piece shows now by `blend`), out of sight the piece's mean seen colour (`unseen: mean`) or what the piece
  shows now (`unseen: keep`, which keeps its old colour or texture). `align: figure` lines the picture's figure up with
  the render's row by row (as `match_wrinkles`), for concept art in any framing; `align: camera` takes the picture as
  framed exactly like render_preview frames that view at the picture's aspect (a render painted over). Each textured
  piece gets a material of its own, white with the texture fitted to the piece (`repeat: 0`), so the paint follows the
  pattern when the cloth moves; projecting again onto the same `outputDir` updates those materials in place. The
  result lists each piece's `texturePath`, `size`, `seenShare` (the part of the piece the picture showed) and
  `materialId`, and `notSeen` the pieces out of sight. The picture's own light and shade are baked in and the renderer
  lights the cloth on top, so flat-lit art works best. For the back, project a back view onto the same pieces with
  `unseen: keep`. Drape first: the texture follows the drape at the time.

## check_layers

`check_layers` (optional `garmentId`, `toleranceMm`, `minVertices`, `maxSpots`) looks only at the layering of the
draped outfit, in full and quickly (no simulation, changes nothing). For each pair of visible draped garments where one
is worn over the other (by `layer`, then `bodyOffsetMm`) it finds every place where the inner one lies outside the outer
surface by more than `toleranceMm` (default 1) plus half the outer garment's thickness, and groups them into spots:

- `spots`: each with `type` (`show_through`, or `hem_order` where the spot is at a free edge of the inner piece),
  `severity`, `inner` and `outer` (garment, piece, `patternCm` on each piece's own pattern, `at` in metres), `depthMm`
  (deepest) and `meanDepthMm`, `vertices` and `areaCm2`, `look` (render_preview arguments looking straight at it) and
  `fixes` (`tuck_layers` first, then `set_garment` with more `bodyOffsetMm`, or `pull_cloth` pushing a hem in).
- `wrongSide`: whole pieces on the wrong side, judged over the part of the piece the other garment covers:
  `piece_outside` (most of an inner piece lies over the garment worn over it, such as a hood that ended up over the
  cloak) and `piece_under` (most of an outer piece lies under what it is worn over), with the share on the wrong side,
  the mean distance, and the mean distance from the body of the piece and of the other garment there. `tuck_layers`
  cannot move a whole piece across: the fixes are `reset_drape` and simulate the outer garment again, or
  `set_garment` `layer` when the piece is meant to be on top. Spots on a piece already reported here are not listed again.
- `pairs`: every pair checked, with the vertices checked, covered, poking through and the deepest.

`critique_outfit` lists at most the two worst layering spots per pair among everything else; `check_layers` lists them
all with both pattern places and areas. Fix wrong-side pieces first, then `tuck_layers`, then check again.

## check_pattern

`check_pattern` (optional `garmentId`, `mismatchPercent`, `farCm`, `includeInfo`, `maxIssues`) checks the pattern, its
seams and its 3D arrangement before simulating, in a moment, and changes nothing. Issues are ranked by severity
(`critical`, `major`, `minor`, `info`), each with `fix` (a tool and its arguments where one fits) and `details`:

| Type | What it means |
|---|---|
| `broken_seam` | A seam or surface stitch refers to a piece or edge that is gone (`delete_seam`). |
| `edge_sewn_to_itself`, `duplicate_seam` | An edge sewn to itself; the same two edges sewn twice. |
| `edge_sewn_twice` | One edge in two seams: pulled two ways at once. Cut the edge in two and sew each part once. |
| `seam_twisted` | As the pieces are arranged, the seam's ends meet the other way round (the same test `sew_edges` uses to choose the direction): `reverse_seam`. |
| `length_mismatch` | Sewn edges differ by more than `mismatchPercent` (default 3) of the longer; the description says whether that reads as ease (up to 8%), gathers (25% and more) or neither. |
| `piece_not_sewn` | A piece sewn to nothing (no seam, no surface stitch) in a garment of several pieces. |
| `open_edges` | Per piece, the edges left open: named hem, neck, cuff, opening, waist, armhole and the like (and hole edges) as `info`; the rest as `minor` (`info` in a one-piece garment). |
| `piece_facing_inward` | An undraped piece arranged with its outer side towards the body: `arrange_piece_3d` turned round. |
| `piece_in_body` | An undraped piece arranged partly inside the body: `arrange_piece_3d` moved out along the body's normal. |
| `body_between_seam` | The straight line between two pieces' sewn edges, as arranged, runs more than 4 cm through the body (a piece closed on itself, like a sleeve, is not counted). |
| `seam_far_apart` | Two sewn edges more than `farCm` (default 45) apart as arranged. |
| `open_seam` | A seam already draped that is still more than 5 mm open, with the reason. |
| `stitch_off_host`, `stitch_length_mismatch` | A surface stitch whose line leaves its host piece by more than 5 mm; one whose line and edge differ in length. |

The arrangement checks use where each piece is now (its drape where it has one, otherwise its arrangement) and skip
pieces already draped. Edge numbers are 0-based (edge n starts at point n).

## snapshot

`snapshot` keeps named copies of the whole project (patterns, seams, arrangement, drapes, fabrics, collision forms) to
try something and come back, in memory for the session. `action` is one of:

- `save` (`name`, optional `note`, `path`, `overwrite`): keep the project as it is now. With `path` the copy is also
  written as a project file; the open project's own file and name are left alone. At most 30 are kept.
- `restore` (`name`, optional `keepCurrentAs`): put a copy back. It is one undo step (in the window, one "Agent:
  snapshot" step); `keepCurrentAs` first keeps the project as it is. The snapshot itself is unchanged, so it can be
  restored again. The loaded avatar is not part of a snapshot.
- `list`, `delete` (`name`).
- `compare` (`name`, optional `other`: another snapshot, or `current` for the project as it is now, the default): per
  garment the mean and largest movement of the cloth in mm (vertex by vertex where a piece is meshed alike in both),
  the piece that moved most, pieces meshed differently in between, garments or pieces only in one, and the open seams
  in each. With `render: true` (optional `outputPath`, `view` or `yaw`, `height`, `showAvatar`) it also writes the two
  side by side (a on the left) and returns the path as `picture`.

Only `restore` changes the project: the other actions leave no undo step.

## Altering a pattern

`alter_pattern` makes the changes a tailor makes to a paper pattern, each as one undo step. Lines and points are in the
piece's local cm (as `get_project_summary` lists its points; Y up, 0 is usually the hem).

- **Lengthen or shorten** (`operation: "lengthen"` / `"shorten"`, `atY`, `amountCm`): the piece is spread or closed at
  a line across it, and everything beyond the line moves `amountCm` (`moves`: `"below"`, the hem end, by default, or
  `"above"`). Shortening closes up a strip of that width.
- **Widen or narrow** (`"widen"` / `"narrow"`, `atX`): the same at a line down the piece (`moves`: `"right"` by default,
  or `"left"`). Any slanted line works too: `line: [[x1, y1], [x2, y2]]`, with the side to the right of it (walking from
  the first point to the second) moving unless `moves: "left"`.
- **Slash and spread:** add `hinge: [x, y]` (a point on the line, usually where it meets an edge) and the moving side
  turns about it instead of sliding, opening `amountCm` at the far end of the line and nothing at the hinge: flare a
  skirt's hem without touching its waist, or add room at the bust.
- **Seams stay equal.** With `propagate` (on by default) a piece sewn to an edge the line crosses is altered too, at the
  matching point of its own edge, so a lengthened trouser front takes the back with it along the side and inside leg
  seams. With `twins` (on by default for lines) pieces cut the same as this one (the same outline after a move, turn or
  mirror, and the same curves) get the same change: lengthen one sleeve and the other follows. `alsoPieceIds` alters
  more pieces at the same line, in their own local cm. `notes` says what was altered besides the piece asked for.
- **Take in or let out** (`"take_in"` / `"let_out"`, `edge` by number or name, `amountCm`): the edge and the edge it is
  sewn to both move `amountCm` into (or out of) their pieces, so the garment gets `2 x amountCm` smaller (or bigger)
  round there (`circumferenceChangeCm`). The corners slide along the edges beside them, so a hem stays level.
  `taperFromCm` and `taperToCm` (cm along the edge from its start) fade the change from nothing at the first to the
  full amount at the second: take in the waist and taper out to nothing at the hip. A taper that starts part way along
  a straight edge bends it into a curve (the edge stays one edge). `twins: true` takes in the matching edge of pieces
  cut the same (off by default for seams).
- **Drapes.** Draped pieces stay draped: every changed piece takes its drape, creases and pins over through the
  alteration itself (the cloth beyond the line moves with it, the new strip starts closed up at the line), so simulate
  and the new length or width settles in from where the garment was. `keepDrape: false` lays the altered pieces flat
  instead. `drapeCarried` and `drapeReset` name the pieces each way.
- **The reply** lists every seam on the altered pieces with its two lengths now and before (`wasACm`, `wasBCm`),
  `mismatchCm` and whether it `changed`; `advice` names seams that now differ by more than 3 mm (the longer side eases
  or gathers in), which happens when a line crosses an edge whose partner could not follow.
- Alterations move existing points (and curve control points), never add them, so edge numbers and seams stay as they
  were. A line crossing a slanted or curved edge stretches that edge between its two ends rather than inserting a
  straight-sided strip, so lengthening at a line across a flared side seam also changes its flare slightly. Shortening
  that would close up an edge, or a change that would fold an outline over itself, is refused.

## Gathers, elastic and bunching

`gather_cloth` puts fullness into cloth on purpose, simulates the garment (`frames`, default 90; `useGpu`, CPU or CUDA)
and measures the result on the draped cloth. `simulate: false` only makes the change.

- **Gathers** (`mode: "gather"`, `pieceAId`/`edgeA` the longer edge, `pieceBId`/`edgeB` the shorter, optional
  `reversed`): the edges are sewn (unless they already are) and the mesher puts the same number of points on both, so
  the extra length becomes even gathers. `gatherRatio` is the longer edge over the shorter: about 1.2 to 2.5 reads as
  gathers, under 1.05 is only ease, above 4 is refused. The reply gives both edges' pattern and draped lengths and
  `drapedShare`, the gathered edge's draped length over its cut length (near 1 / ratio once it has drawn in).
- **Elastic** (`mode: "elastic"`, `pieceId`, `edge`, `widthCm` default 3, `shrink` default 0.8): a band is cut along
  the edge (as `inset_band` does, still sewn to everything) and made `shrink` times its length at rest. Shrinking acts
  along the pattern's grain, so a band whose edge runs at a slant is turned in the pattern until it runs along one,
  keeping its place in 3D (`turnedDegrees`, `grain`). The reply gives the band's outer edge cut, at rest and draped
  (`lengthChangeCm`, `lengthChangePercent`); `advice` says when it has hardly drawn in (stiff cloth or the body holding
  it out, or not enough frames). A band along a strongly curved edge only shrinks along its overall direction.
- **Bunching** (`mode: "bunch"`, `pieceId`, `fromCm`/`toCm`, `axis` `"y"` default or `"x"`, `percent` default 25):
  the part of the piece between two lines across it is cut into a band of its own, sewn to the parts either side and
  to everything the piece was sewn to (a seam on a divided edge is split to match, dividing the edge it was sewn to at
  the same place), and made `percent` shorter at rest along the axis, so it ruches: a pushed-up sleeve, a ruched side.
  Lines past the piece's ends need no cut (the whole piece shrinks). Shortened as a whole, the band only gets shorter
  (it pulls a sleeve up, without folds). With `channelCm` (2-3 cm) it ruches instead: the band keeps its length and a
  strip that wide along each of its two sides (on a sleeve, either side of the underarm seam) is made `percent`
  shorter, like elastic in a channel, so the cloth between buckles into folds. `creases: true` sets creases on the
  band once draped, so its folds stay. The reply gives the band's span on the pattern, at rest and draped. Bunch a
  sleeve after it has draped: its parts keep their drape and fold lines (a cuff fold line goes with the part it is on).
- Elastic and bunching add pieces (`band`, `pieces`) and are one undo step each with their simulation.

## Testing a fabric's drape

`fabric_drape_test` is a virtual Cusick drape tester. A circle of the fabric (`fabricRadiusCm`, default 15: the
standard 30 cm specimen) is clamped flat on a round pedestal (`pedestalRadiusCm`, default 9: the standard 18 cm disc),
with no avatar, in a throwaway project: the open project is not touched and no undo step is made. The clamp is the
pinned centre disc, meshed with a round rim, so its top is flat and round; a capsule collision form below it stands
for the pedestal's column (a colliding form keeps the run on the CPU, so `backend` says CPU even with `useGpu`). The
cloth hangs until it is still (`maxFrames`, default 360).

- **Which fabric:** `preset`, the `set_fabric` fields (`density`, `stretch`, `shear`, `bend`, `damping`, `friction`,
  `thickness`), or `copyFromPieceId` to test a piece of the open project. `fabrics: [{...}, {...}]` compares several
  (up to 8) in one call, each with those fields and an optional `name`.
- **The numbers:** `drapeCoefficient` = (shadow area from above - pedestal disc) / (fabric circle - pedestal disc):
  1 stays flat, 0 hangs straight down. Real cloth measures about 0.2-0.4 soft jersey and silk, 0.5-0.7 cotton
  shirting, 0.7-0.9 denim and canvas; `reads` puts the result in those words. `folds` counts the lobes round the hem
  (peaks of its radius standing out from the valleys either side), `hemDropCm` how far the hem hangs below the
  pedestal top (mean and max, against `overhangCm`), `foldDepthCm` how deep the folds are.
- **Mesh spacing matters.** The simulation drapes softer on finer meshes, as garments do, so the test drapes at the
  spacing the garment uses: the copied piece's own, otherwise 2 cm (the garment default), or `particleDistanceCm`. At
  2 cm the presets land near real cloth (silk about 0.17, denim about 0.59, leather about 0.63); at 1 cm everything
  reads softer. Compare fabrics at the same spacing. At 0.85 cm even `bend` 100 measures only about 0.45 (canvas at
  bend 90 measures 0.34, the jersey range): a fine-meshed garment cannot drape as stiff as real canvas, so its shape
  has to come from creases and fold lines.
- `imagePath` writes a PNG of each draped circle from above and from the side (with several fabrics, each fabric's
  name is added before the extension).
