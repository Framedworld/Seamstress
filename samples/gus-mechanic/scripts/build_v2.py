"""Gus mechanic outfit, version 2: the same staged build as build.py, rebuilt with the agent tools.

What changed from build.py:
- Fabrics are measured, not guessed: fabric_drape_test at each garment's own mesh spacing (stage "fabrics") chose the
  final stiffness of the canvas, fleece and jersey (FINAL_* below).
- check_pattern runs before the first simulation of every garment (twisted seams are reversed automatically, the rest
  is reported); check_layers runs after every layer and tuck_layers fixes what shows through.
- compare_fit_by_region reports the trousers and the jacket against the concept, band by band; the alterations it
  called for are made with alter_pattern (PANTS_ALTER, JACKET_ALTER), which keeps the seams equal.
- The pushed-up sleeves are cut long and bunched above the cuff with gather_cloth (mode bunch) instead of a warp shrink.
- Every stage keeps a snapshot of where it started and writes a before/after picture (snapshot compare), and a render
  with piece names and seams drawn on (render_preview labels).

The original description:

Everything is made with the Seamstress MCP: the garments come from the fitted templates (cut to Gus's own
measurements), details from the block tools. Gus stands in the concept's A-pose.

Layering: each layer is first assembled over the body (its seams close freely), then the layers under it are frozen
and it settles again, so it lies on the real cloth under it (frozen garments are always collided with) instead of only
on the body plus an offset. Freezing before assembly traps the flat pieces against the frozen cloth. A real tee and a
real hoodie (both with sleeves) are worn under the jacket; the jacket's sleeves end mid-forearm in turned-up cuffs (fold
lines); its collar is a stand-and-fall collar folded along its roll line, and the hoodie's hood lies over it. The
concept's creases are read off the picture (match_wrinkles) and laid into the trousers and the jacket's sleeves while
their cloth is still soft. The check stage runs the critic (critique_outfit), tucks inner layers back under where they
show, and unfreezes everything.

  python build_v2.py [stage ...]  stages: fabrics pants tee hoodie jacket trim hood accessories check paint finish

Each stage saves a project under .tools/gus-outfit/work5 and the next one opens it, so a stage can be re-run alone.
"""
import sys, json, math, pathlib, time
sys.path.insert(0, str(pathlib.Path(__file__).parent))
from mcp import Mcp, ROOT
import paint

OUT = ROOT / "samples/gus-mechanic"
TEX = OUT / "textures"
WORK = ROOT / ".tools/gus-outfit/work5"
BODY = ROOT / "samples/gus_v2_poses/gus_15.obj"       # Gus in the concept's A-pose
WORK.mkdir(parents=True, exist_ok=True)

CONCEPT = ROOT / ".dream-loop/concept.png"

# Final fabrics, chosen with fabric_drape_test (stage "fabrics"). At the trousers' and jacket's 0.85 cm spacing the
# solver drapes softer than the bend number suggests: bend 90 canvas measured a drape coefficient of 0.34 (jersey
# range), the stiffest settings only 0.42-0.45, so canvas goes to the top of the scale at a lighter density.
FINAL_CANVAS = dict(bend=100, density=450, stretch=98, shear=90)       # DC 0.445 at 0.85 cm (real canvas 0.7-0.9)
FINAL_SLEEVE = dict(bend=100, density=450, stretch=98, shear=90)
HOODIE_BEND = 70        # DC 0.34 at 1.5 cm: a sweatshirt with body, not a knit that clings
HOOD_BEND = 62          # DC 0.27: soft enough to fold round the neck
TEE_BEND = 45           # DC ~0.25: jersey

# Alterations called for by compare_fit_by_region (filled in from its report; see fit-*.json in the work folder).
# Trousers (fit-pants.json, first run): the hem sat 2.4 cm below the concept's (which shows the boots under it), and
# the legs were narrower than the concept's roomy cargo legs (the rest of the edge difference is Gus's narrower stance).
PANTS_ALTER = [dict(operation="shorten", pieceId="Front L", atY=12, amountCm=2.4),               # twins and the backs follow
               # +5 cm round the lower leg, all at the outseam: letting out the inseam as well slid the knee corner
               # differently on the front and the back (their thigh inseams came out 22% apart)
               *[dict(operation="let_out", pieceId=f"Front {s}", edge="out_lo", amountCm=2.5) for s in "LR"]]
JACKET_ALTER = []

ids = {}          # piece name -> id
garments = {}     # garment name -> id
points = {}       # piece name -> {edge name: (x, y)}  the point each named edge starts at, in the piece's pattern cm


def tex(n):
    return str(TEX / f"{n}.png")


def remember(g):
    garments[g["name"]] = g["garmentId"]
    for p in g["pieces"]:
        ids[p["name"]] = p["id"]
        points[p["name"]] = {q["edge"]: (q["x"], q["y"]) for q in p["points"] if q.get("edge")}


def template(m, name, key, **kw):
    r = m.add_template_garment(template=name, **kw)
    for g in r["garments"]:
        remember(g)
    garments[key] = r["garmentId"]
    return r


def report(name, r):
    opened = r.get("openSeams") or []
    print(f"  sim {name}: {r['frames']}f {r['elapsedMs']:.0f}ms gap={r['seamGapMetres']*1000:.1f}mm speed={r['peakSpeedMetresPerSec']} open={len(opened)}")
    for o in opened[:4]:
        print(f"     OPEN {o['kind']} {o['pieceA']}[{o['edgeA']}] -> {o['pieceB']}: {o['gapMm']}mm  {o['hint'][:70]}")


checked = set()   # garments whose pattern has been checked before their first simulation


def precheck(m, key):
    """check_pattern before a garment's first simulation: reverse twisted seams, report the rest."""
    gid = garments[key]
    if gid in checked:
        return
    checked.add(gid)
    r = m.check_pattern(garmentId=gid, maxIssues=40)
    serious = [i for i in r["issues"] if i["severity"] in ("critical", "major")]
    print(f"  check_pattern {key}: {r['summary']}")
    for i in serious:
        fix = i.get("fix") or {}
        if i["type"] == "seam_twisted" and fix.get("tool") == "reverse_seam":
            m.reverse_seam(**fix["args"])
            print(f"     fixed: {i['description'][:100]}")
        else:
            print(f"     [{i['severity']}] {i['type']}: {i['description'][:120]}")


def sim(m, key, frames=120, self_collision=False):
    precheck(m, key)
    r = m.simulate(garmentId=garments[key], frames=frames, selfCollision=self_collision)
    report(key, r)
    return r


def layers(m, label):
    """check_layers after a layer is draped: wrong-side pieces reported, show-through tucked back under."""
    r = m.check_layers(maxSpots=12)
    print(f"  check_layers ({label}): {r['summary']}")
    for w in r.get("wrongSide") or []:
        print(f"     WRONG SIDE {w.get('type')}: {json.dumps(w)[:160]}")
    if r["counts"]["showThrough"] or r["counts"]["hemOrder"]:
        for sp in r["spots"][:6]:
            print(f"     {sp['type']} {sp['inner']['garment']}/{sp['inner']['piece']} through {sp['outer']['garment']}/{sp['outer']['piece']}: {sp['depthMm']}mm {sp['areaCm2']}cm2")
        t = m.tuck_layers()
        print("     tuck_layers:", [(x["inner"], x["outer"], x["movedVertices"]) for x in t.get("tucked", [])])
        r = m.check_layers(maxSpots=12)
        print(f"     after tucking: {r['summary']}")
    return r


def fit(m, label, band=None):
    """compare_fit_by_region against the concept from the front: the biggest differences and the hems."""
    r = m.compare_fit_by_region(referencePath=str(CONCEPT), view="front", outputPath=str(WORK / f"fit-{label}.png"))
    (WORK / f"fit-{label}.json").write_text(json.dumps(r, indent=1))
    print(f"  fit ({label}): figure {r['figureHeightCm']} cm")
    for h in r["hints"][:8]:
        print("     ", h[:150])
    for h in r.get("hems") or []:
        print(f"      hem {h.get('garment')}: at {h.get('hemAtPercent')}% lengthen {h.get('lengthenCm')} cm")
    return r


def alter(m, changes):
    """Pattern alterations (alter_pattern), each one undo step; seams and twins follow."""
    for c in changes:
        c = dict(c)
        c["pieceId"] = ids[c["pieceId"]]
        r = m.alter_pattern(**c)
        print(f"  alter {c['operation']} {c.get('amountCm')} cm: {[a['name'] for a in r['altered']]}; advice: {r.get('advice')}")
        for a in r["altered"]:       # the named points moved: placements below are measured from them
            for name in [n for n, i in ids.items() if i == a["id"] and n in points]:
                points[name] = {q["edge"]: (q["x"], q["y"]) for q in piece_points(m, a["id"]) if q.get("edge")}


def patch(m, name, host, **kw):
    kw.setdefault("simulate", False)
    r = m.add_patch(hostPieceId=ids[host], name=name, **kw)
    ids[name] = r["pieces"][0]["pieceId"]
    garments[r["garment"]] = r["garmentId"]
    return r


def freeze(m, *keys, on=True):
    """Freeze finished garments: they hold still and what drapes next collides with them."""
    for k in keys:
        if k in garments:              # (trim that is not made yet is skipped)
            m.set_garment(garmentId=garments[k], frozen=on)


def line_across(outline, y):
    """The two ends of a line straight across a piece's outline at height y (where its edges cross y)."""
    xs = []
    for (x0, y0), (x1, y1) in zip(outline, outline[1:] + outline[:1]):
        if (y0 - y) * (y1 - y) <= 0 and y0 != y1:
            xs.append(x0 + (x1 - x0) * (y - y0) / (y1 - y0))
    return [{"x": min(xs) + 0.2, "y": y}, {"x": max(xs) - 0.2, "y": y}]


def across(pts, y):
    """The two ends of a line straight across a tube at height y (its seam edges run from the start to the end)."""
    sb, sf = pts["start_back"], pts["seam_b"]
    e, sa = pts["end"], pts["seam_a"]
    t_b = (y - sf[1]) / (e[1] - sf[1])
    t_a = (y - sb[1]) / (sa[1] - sb[1])
    return [{"x": sb[0] + (sa[0] - sb[0]) * t_a, "y": y}, {"x": sf[0] + (e[0] - sf[0]) * t_b, "y": y}]


def piece_points(m, piece_id):
    return next(p for g in m.get_project_summary()["garments"] for p in g["pieces"] if p["id"] == piece_id)["points"]


def poly(*pts):
    return [{"x": x, "y": y} for x, y in pts]


def stay(m, garment_key, left, right, gap, y0, y1, depth):
    """A strip sewn across an open front while it drapes, so the two edges hang parallel. Removed afterwards."""
    h = gap / 2
    r = m.add_piece(garmentId=garments[garment_key], name=f"TEMP stay {garment_key}", drawnOn="front", depthCm=depth,
                    points=[{"x": -h, "y": y0, "edge": "bottom"}, {"x": h, "y": y0, "edge": "l"}, {"x": h, "y": y1, "edge": "top"}, {"x": -h, "y": y1, "edge": "r"}],
                    fabric=dict(bend=80, stretch=95, thickness=2.4))
    m.sew_edges(pieceAId=r["pieceId"], edgeA="l", pieceBId=ids[left], edgeB="cf")
    m.sew_edges(pieceAId=r["pieceId"], edgeA="r", pieceBId=ids[right], edgeB="cf")
    return r["pieceId"]


# ------------------------------------------------------------------------------------------------------------------
def stage_fabrics(m):
    """The drape tests behind FINAL_*: each fabric draped as a 30 cm circle on an 18 cm pedestal, at its garment's spacing."""
    canvas = dict(density=450, stretch=98, shear=90, damping=40, friction=96, thickness=3.4)
    fleece = dict(density=420, stretch=65, shear=50, damping=45, friction=80, thickness=3.2)
    jersey = dict(density=180, stretch=60, shear=40, damping=30, friction=70, thickness=1.6)
    tests = {"canvas": ([dict(name=f"bend{b}", bend=b, **canvas) for b in (58, 90, 100)], 0.85),
             "fleece": ([dict(name=f"bend{b}", bend=b, **fleece) for b in (HOOD_BEND, HOODIE_BEND)], 1.5),
             "jersey": ([dict(name=f"bend{b}", bend=b, **jersey) for b in (TEE_BEND,)], 1.5)}
    out = {}
    for name, (fabs, pd) in tests.items():
        r = m.fabric_drape_test(fabrics=fabs, particleDistanceCm=pd, imagePath=str(WORK / f"drape-{name}.png"))
        out[name] = [(x["fabric"], x["drapeCoefficient"], x.get("folds"), x.get("reads")) for x in r["results"]]
        for row in out[name]:
            print(f"  {name} {row[0]}: drape coefficient {row[1]:.3f}, {row[2]} folds, {row[3]}")
    (WORK / "drape.json").write_text(json.dumps(out, indent=1))
    m.new_project(name="Gus mechanic")          # the next stage opens this


def stage_pants(m):
    m.new_project(name="Gus mechanic")
    r = m.load_avatar(path=str(BODY))
    tape = r["landmarks"]["tape"]
    (WORK / "tape.json").write_text(json.dumps(tape))
    print("  arms droop", tape["arms"][0]["droopDegrees"], "| crotch", tape["crotchHeightCm"], "| hips", tape["torso"][0]["circumferenceCm"])

    # Fitted heavy workwear trousers: snug through seat/thighs (easePercent=1, NOT loose!), extraLengthCm=8 for broad shin stacks.
    template(m, "Fitted Trousers", "pants", particleDistance=0.85, extraLengthCm=8, easePercent=4,
             outseamBackCm=6)          # side seam on the side of the leg, so the cargo pockets and holster sit there
    # Soft pre-drape (bend=58, modest shrinkWarp=1.05 so crotch stays high & fitted, not drop-crotch!)
    for n in ("Front L", "Front R", "Back L", "Back R"):
        m.set_fabric(pieceId=ids[n], shrinkWarp=1.05, bend=58, stretch=97, shear=86, thickness=3.4, density=580, friction=96)
    m.set_material(garmentId=garments["pants"], name="Charcoal canvas", texture=tex("canvas_charcoal"), tileCm=24, roughness=0.9)
    alter(m, PANTS_ALTER)
    sim(m, "pants", 160)
    fit(m, "pants")
    layers(m, "trousers")
    match_wrinkles(m, "pants", 50, [55, 97])
    shape_pants(m)

    # Named points are where each edge starts on the left piece; the right piece is its mirror image (x negated).
    p = points["Front L"]
    knee_out, knee_in, hip = p["out_hi"], p["in_lo"], p["out_hip"]
    knee_x = (knee_in[0] + knee_out[0]) / 2                                   # middle of the leg at the knee
    out_at = lambda y: knee_out[0] + (hip[0] - knee_out[0]) * (y - knee_out[1]) / (hip[1] - knee_out[1])   # outseam x at height y
    for s, sx, front in (("l", 1, "Front L"), ("r", -1, "Front R")):
        # double-front knee panel: crisp heavy-canvas reinforcement over the kneecap/upper shin
        patch(m, f"knee_{s}", front, kind="patch", x=sx * knee_x - 8, y=knee_out[1] - 13, widthCm=16, heightCm=21, easePercent=6, bend=84)
        # 3D bellows cargo pocket on the outer mid-thigh (easePercent=9 -> clean stable 3D box with selfCollision=True!)
        y0 = knee_out[1] + 6.5
        w, h = 16.5, 20.0
        xo = out_at(y0) - 0.5
        x = xo - w if s == "l" else -xo
        patch(m, f"cargo_{s}", front, kind="patch", x=x, y=y0, widthCm=w, heightCm=h, easePercent=9, bend=88)
        # crisp overhanging cargo flap (level 2, over the bellows bulge)
        patch(m, f"cargo_flap_{s}", front, kind="patch", level=2, x=x - 0.8, y=y0 + h - 5.5, widthCm=w + 1.6, heightCm=7.2, easePercent=6, bend=94)
    garments["pants trim"] = garments[next(k for k in garments if k.endswith("trim"))]
    garments["pants flaps"] = garments[next(k for k in garments if k.endswith("trim 2"))]
    freeze(m, "pants")                                 # the pockets lie on the trousers' own folds, not through them
    sim(m, "pants trim", 150)
    sim(m, "pants flaps", 100)
    layers(m, "trouser trim")


PANTS_FOLDS = 1.5   # how hard the trouser folds are pushed in (the concept's are deep, worn-in canvas folds)


def amp(v):
    return [c * PANTS_FOLDS for c in v]


def match_wrinkles(m, key, max_angle, band, pieces=None):
    """The concept's creases laid into a garment as fold lines while its cloth is still soft, then simulated so it
    buckles along them; the creases set afterwards keep them. Only the band of the concept where that garment shows
    (as a share of the figure's height) is read: over the hips the concept shows a jacket hem, a holster and a rag."""
    kw = {"pieceIds": ",".join(ids[p] for p in pieces)} if pieces else {}
    r = m.call("match_wrinkles", referencePath=str(CONCEPT), garmentIds=garments[key], foldWidthPercent=0.6, sensitivity=0.7,
               maxAngle=max_angle, strengthPercent=55, bandPercent=band, apply=True, outputPath=str(WORK / f"wrinkles-{key}.png"), **kw)
    print(f"  wrinkles from the concept on the {key}: {r['applied']} of {r['wrinklesFound']} found")
    sim(m, key, 120)


def shape_pants(m):
    """Worn-in heavy duck canvas shaped by multi-zone cloth pulling:
    1) Radiating diagonal crotch/upper-thigh whiskers
    2) Crisp knee break right above the knee panel
    3) Broad alternating 3-tier S-fold stacks climbing up the lower shin (not a crumpled ankle ring)
    Locked with set_creases(92%), unpinned, then stiffened to 14 oz canvas (bend=90)."""
    p = points["Front L"]
    knee_x = (p["in_lo"][0] + p["out_hi"][0]) / 2
    knee_in_x = p["in_lo"][0]
    knee_y = p["out_hi"][1]
    crotch_y = p["crotch"][1]
    for sx, front, back in ((1, "Front L", "Back L"), (-1, "Front R", "Back R")):
        # 1. Broad lower-shin alternating S-stacks pushed toward the boot tops
        m.pull_cloth(pieceId=ids[front], x=sx * (knee_x + 1.5), y=knee_y - 14, radiusCm=11, offsetCm=amp([sx * 1.6, -7.8, 2.6]), steps=6, framesPerStep=12, settleFrames=0, hold=True)
        m.pull_cloth(pieceId=ids[front], x=sx * (knee_x - 1.5), y=knee_y - 25, radiusCm=9,  offsetCm=amp([-sx * 1.5, -5.5, 2.6]), steps=5, framesPerStep=12, settleFrames=0, hold=True)
        # 2. Strong heavy-canvas break right across/above the knee
        m.pull_cloth(pieceId=ids[front], x=sx * knee_x, y=knee_y + 3, radiusCm=10, offsetCm=amp([sx * 1.8, -6.0, 2.0]), steps=5, framesPerStep=12, settleFrames=0, hold=True)
        # 3. Diagonal radiating crotch/upper-thigh tension whiskers (inner thigh gently up/in, outer thigh slightly down)
        m.pull_cloth(pieceId=ids[front], x=sx * (knee_in_x + 4.5), y=crotch_y - 6, radiusCm=8, offsetCm=amp([-sx * 2.2, 2.8, 1.0]), steps=4, framesPerStep=10, settleFrames=0, hold=True)
        # 4. Back knee/calf counter-stack (back pieces run the other way: pattern x = -body x)
        m.pull_cloth(pieceId=ids[back], x=-sx * knee_x, y=knee_y - 6,  radiusCm=10, offsetCm=amp([0, -6.0, -1.8]), steps=6, framesPerStep=12, settleFrames=0, hold=True)
        m.pull_cloth(pieceId=ids[back], x=-sx * knee_x, y=knee_y - 20, radiusCm=9,  offsetCm=amp([0, -4.5, -1.5]), steps=5, framesPerStep=12, settleFrames=0, hold=True)
        # 5. The stack on the boot: the cloth just above the hem pushed down onto it, front and back
        hem_y = p["hem"][1]
        m.pull_cloth(pieceId=ids[front], x=sx * knee_x, y=hem_y + 7, radiusCm=9, offsetCm=amp([0, -4.0, 1.8]), steps=5, framesPerStep=12, settleFrames=0, hold=True)
        m.pull_cloth(pieceId=ids[back], x=-sx * knee_x, y=hem_y + 7, radiusCm=9, offsetCm=amp([0, -4.0, -1.5]), steps=5, framesPerStep=12, settleFrames=0, hold=True)
    r = m.set_creases(garmentId=garments["pants"], strengthPercent=92)
    print(f"  creases set in {r['creasedPieces']} pieces")
    for n in ("Front L", "Front R", "Back L", "Back R"):
        m.pin_piece(pieceId=ids[n], pinned=False)
        m.set_fabric(pieceId=ids[n], shrinkWarp=1.05, thickness=3.4, **FINAL_CANVAS)
    sim(m, "pants", 70)


def stage_tee(m):
    template(m, "Fitted Tee", "tee", sleeves="short")
    m.set_fabric(garmentId=garments["tee"], bend=TEE_BEND)
    m.set_material(garmentId=garments["tee"], name="Black jersey", texture=tex("jersey_black"), tileCm=16, roughness=0.93)
    sim(m, "tee", 130)
    freeze(m, "pants", "pants trim", "pants flaps")
    sim(m, "tee", 60)
    layers(m, "tee")


def stage_hoodie(m):
    r = template(m, "Fitted Hoodie", "hoodie", sleeves="short", hood=False, openFront=True, frontGapCm=HOODIE_GAP_CM, easePercent=-4, extraLengthCm=-4)
    m.set_fabric(garmentId=r["garmentId"], bend=HOODIE_BEND)   # measured: a sweatshirt with some body
    g = r["garments"][0]
    front_l = next(p["name"] for p in g["pieces"] if p["name"].startswith("Front L"))
    front_r = next(p["name"] for p in g["pieces"] if p["name"].startswith("Front R"))
    ids["hoodie_fl"], ids["hoodie_fr"] = ids[front_l], ids[front_r]
    points["hoodie_fl"], points["hoodie_fr"] = points[front_l], points[front_r]
    p = points["hoodie_fl"]
    tmp = stay(m, "hoodie", "hoodie_fl", "hoodie_fr", HOODIE_GAP_CM, p["hem"][1], p["cf"][1], 30)
    m.set_material(garmentId=garments["hoodie"], name="Hoodie fleece", texture=tex("fleece_charcoal"), tileCm=20, roughness=0.96)
    m.set_material(pieceId=ids["hoodie_fl"], name="Hoodie front L", texture=tex("hoodie_front"), repeat=0, roughness=0.95)
    m.set_material(pieceId=ids["hoodie_fr"], name="Hoodie front R", texture=tex("hoodie_front_mirror"), repeat=0, roughness=0.95)
    sim(m, "hoodie", 140)
    freeze(m, "tee")
    sim(m, "hoodie", 70)
    m.delete_piece(pieceId=tmp)
    layers(m, "hoodie")


HOODIE_GAP_CM = 8
JACKET_GAP_CM = 12
POCKET_IN = 4.5     # chest pockets start this far in from the jacket's front edge
SLEEVE_CM = 38   # shoulder to the cuff's end, cut 7 cm long: the bunched band takes that much up again in chunky rolls
BUNCH = (12, 28, 45)   # the band ruched above the cuff: from, to (cm from the shoulder end), how much its channels draw it in
CHANNEL_CM = 2.5       # elastic channels along the underarm seam: the band keeps its length and buckles into rolls
CUFF_CM = 6
SLEEVE_PARTS = tuple(f"sl_{s}{p}" for s in "lr" for p in ("", "_top", "_end", "_ch0", "_ch1"))


def stage_jacket(m):
    freeze(m, "tee", on=False)   # assembled freely over everything under it, then settled on the frozen layers
    r = template(m, "Fitted Jacket", "jacket", sleeves="none", openFront=True, frontGapCm=JACKET_GAP_CM, particleDistance=0.85, extraLengthCm=5.5)
    g = r["garments"][0]
    names = {key: next(p["name"] for p in g["pieces"] if p["name"].startswith(prefix)) for key, prefix in
             (("jb", "Back"), ("jf_l", "Front L"), ("jf_r", "Front R"), ("jhem_b", "Back hem"), ("jhem_l", "Front hem L"), ("jhem_r", "Front hem R"))}
    names["jb"] = next(p["name"] for p in g["pieces"] if p["name"].startswith("Back") and "hem" not in p["name"])
    for key, n in names.items():
        ids[key], points[key] = ids[n], points[n]
    # Soft pre-drape for torso folds before gentle pulling & setting creases, then stiffen to heavy 14 oz duck canvas (bend=89)!
    for key in ("jb", "jf_l", "jf_r"):
        m.set_fabric(pieceId=ids[key], bend=68, stretch=97, shear=88, thickness=3.4, density=560, shrinkWarp=1.03)
    for key in ("jhem_b", "jhem_l", "jhem_r"):
        m.set_fabric(pieceId=ids[key], bend=95, shrinkWeft=0.97, friction=92, thickness=3.6)   # stiff band at the beltline, lightly drawn in over the layers
    p = points["jf_l"]
    tmp = stay(m, "jacket", "jf_l", "jf_r", JACKET_GAP_CM, p["hem"][1], p["cf"][1], 33)
    m.set_material(garmentId=garments["jacket"], name="Navy canvas", texture=tex("canvas_navy"), tileCm=24, roughness=0.88)
    m.set_garment(garmentId=garments["jacket"], bodyOffsetMm=g["bodyOffsetMm"] + 2.5)     # clear of the hoodie's folds at the armholes
    sim(m, "jacket", 140)

    # Sleeves pushed up as in the concept: each ends mid-forearm in a deep turned-up cuff (a fold line 6 cm from its end;
    # a valley fold turns the end out over the sleeve). Cut a little long in the warp, so the sleeve bunches above the
    # cuff into a few broad rolls. (Shoving a wrist-length sleeve up by hand left a scalloped, spiky cuff: the pull grabs
    # patches, not a whole ring; and fold-line rings cannot concertina a tube, which would have to shrink round.)
    arms = {a_["side"]: a_ for a_ in json.loads((WORK / "tape.json").read_text())["arms"]}
    for s in "lr":
        arm = arms["left" if s == "l" else "right"]
        r = m.add_tube(name=f"sl_{s}", limb=f"{arm['side']}_arm", endCircCm=44, lengthCm=SLEEVE_CM, capCm=3,
                       sewStartTo=[{"pieceId": ids[f"jf_{s}"], "edge": "arm"}, {"pieceId": ids["jb"], "edge": f"arm_{s}"}])
        if r.get("fitWarning"):
            print("  !", r["fitWarning"])
        ids[f"sl_{s}"] = r["pieceId"]
        pts = {q["edge"]: (q["x"], q["y"]) for q in piece_points(m, r["pieceId"]) if q.get("edge")}
        points[f"sl_{s}"] = pts
        m.add_internal_line(pieceId=ids[f"sl_{s}"], points=across(pts, pts["end"][1] - CUFF_CM), foldAngle=176, valley=True,
                            strengthPercent=88, name="cuff turn-up")
        m.set_fabric(pieceId=ids[f"sl_{s}"], bend=80, stretch=97, shear=86, thickness=3.8, friction=96)
    sim(m, "jacket", 150)
    # Pushed up: a band between the elbow and the cuff is cut out and made shorter at rest, so the sleeve ruches there.
    # Bunched once the sleeve is draped: the parts keep their drape (cut before draping, the shoulder part was placed
    # 15 cm from the armhole and its seams never closed).
    for s in "lr":
        pts = points[f"sl_{s}"]
        y0 = pts["start_back"][1]
        sign = 1 if pts["end"][1] > y0 else -1
        b = m.gather_cloth(mode="bunch", pieceId=ids[f"sl_{s}"], fromCm=y0 + sign * BUNCH[0], toCm=y0 + sign * BUNCH[1], percent=BUNCH[2], channelCm=CHANNEL_CM, simulate=False)
        parts = {p["id"]: p["name"] for p in b["pieces"]}
        print(f"  sleeve {s} bunched: {list(parts.values())}, band {b['band']['name']}")
        others = [pid for pid, n in parts.items() if pid != b["band"]["id"] and "channel" not in n]
        for k, pid in enumerate(pid for pid, n in parts.items() if "channel" in n):
            ids[f"sl_{s}_ch{k}"] = pid
        ext = lambda pid: [q["y"] for q in piece_points(m, pid)]
        ids[f"sl_{s}_end"] = max(others, key=lambda pid: sign * sum(ext(pid)) / len(ext(pid)))
        ids[f"sl_{s}_top"] = min(others, key=lambda pid: sign * sum(ext(pid)) / len(ext(pid)))
        ids[f"sl_{s}_band"] = b["band"]["id"]
    sim(m, "jacket", 150)
    freeze(m, "tee", "hoodie")   # sleeves sewn on: now let the jacket settle on the hoodie rather than through it (the raised hood,
    # held, is left out of its way: frozen, it kept the jacket's shoulder seams from closing)
    sim(m, "jacket", 200)
    alter(m, JACKET_ALTER)
    if JACKET_ALTER:
        sim(m, "jacket", 120)
    fit(m, "jacket")
    match_wrinkles(m, "jacket", 40, [14, 52], pieces=[k for k in ("sl_l", "sl_r", "sl_l_top", "sl_r_top") if k in ids])   # the sleeves: on the fronts they fight the pockets

    # Gentle broad diagonal tension pull on jacket fronts (clean sweeping heavy-canvas creases, ZERO rolled lip over waistband!)
    p = points["jf_l"]
    cf, hem_y, under_y = abs(p["hem"][0]), p["hem"][1], p["arm"][1]
    for key, sx in (("jf_l", 1), ("jf_r", -1)):
        m.pull_cloth(pieceId=ids[key], x=sx * (cf + 9), y=hem_y + 11, radiusCm=13, offsetCm=[-sx * 1.8, -2.2, 0.8], steps=4, framesPerStep=12, settleFrames=0, hold=True)
    # Subtle back fullness above back waistband
    m.pull_cloth(pieceId=ids["jb"], x=0, y=hem_y + 11, radiusCm=16, offsetCm=[0, -1.8, -0.6], steps=4, framesPerStep=12, settleFrames=0, hold=True)

    r_cr = m.set_creases(garmentId=garments["jacket"], strengthPercent=88)
    print(f"  jacket creases set in {r_cr['creasedPieces']} pieces")
    for k in ("jb", "jf_l", "jf_r", *SLEEVE_PARTS):
        if k in ids:
            m.pin_piece(pieceId=ids[k], pinned=False)
    for key in ("jb", "jf_l", "jf_r"):
        m.set_fabric(pieceId=ids[key], thickness=3.4, **FINAL_CANVAS)
    for k in SLEEVE_PARTS:
        if k in ids:
            m.set_fabric(pieceId=ids[k], thickness=3.8, **FINAL_SLEEVE)    # (keeps the band's shorter rest length)
    sim(m, "jacket", 60)
    m.delete_piece(pieceId=tmp)
    layers(m, "jacket")


def stage_trim(m):
    freeze(m, "jacket")
    p = points["jf_l"]          # the right front is the mirror image of the left
    cf, hem_y, under_y = abs(p["hem"][0]), p["hem"][1], p["arm"][1]
    neck, cf_top = p["neck"], p["cf"]
    for s, sx in (("l", 1), ("r", -1)):
        host = f"jf_{s}"
        top = under_y + 9.5
        px = cf + POCKET_IN
        x = px if s == "l" else -(px + 13.0)
        patch(m, f"chest_pocket_{s}", host, kind="patch", level=2, x=x, y=top - 14.5, widthCm=12.8, heightCm=14.5, easePercent=4, bend=92)
        # diagonal welt of the hand pocket
        w = [(cf + 5.0, hem_y + 7.5), (cf + 7.2, hem_y + 6.3), (cf + 14.2, hem_y + 18.3), (cf + 12.0, hem_y + 19.5)]
        if s == "r":
            w = [(-x_, y_) for x_, y_ in reversed(w)]
        patch(m, f"welt_{s}", host, kind="patch", points=poly(*w), easePercent=0, bend=92)
    p = points["jf_l"]
    cf, under_y = abs(p["hem"][0]), p["arm"][1]
    top = under_y + 9.5
    # turned against the slope of the chest so it reads level from the front
    c, sn = math.cos(math.radians(11)), math.sin(math.radians(11))
    mx, my = cf + POCKET_IN + 7.0, top + 5.75
    corners = [(mx + dx * c - dy * sn, my + dx * sn + dy * c) for dx, dy in ((-4.5, -1.75), (4.5, -1.75), (4.5, 1.75), (-4.5, 1.75))]
    # Welts lie on the jacket (level 1); pockets, collar points and the name patch one layer out (level 2), clear of
    # the jacket's own folds, which would otherwise poke through them; the flap over its pocket (level 3).
    garments["jacket trim"] = garments[next(k for k in garments if "Jacket" in k and k.endswith("trim"))]
    garments["jacket pockets"] = garments[next(k for k in garments if "Jacket" in k and k.endswith("trim 2"))]
    sim(m, "jacket trim", 60)
    sim(m, "jacket pockets", 150)
    patch(m, "name_patch", "jf_l", points=poly(*corners), level=3, easePercent=0, bend=96)
    patch(m, "chest_flap_r", "jf_r", kind="patch", level=3, x=-(cf + POCKET_IN + 0.5 + 13.0 + 0.6), y=top - 5.0, widthCm=14.2, heightCm=5.6, easePercent=2, bend=94)
    garments["jacket flaps"] = garments[next(k for k in garments if "Jacket" in k and k.endswith("trim 3"))]
    sim(m, "jacket flaps", 160)

    freeze(m, "jacket trim", "jacket pockets", "jacket flaps")
    layers(m, "jacket trim")


JACKET_PARTS = ("jacket", "jacket trim", "jacket pockets", "jacket flaps")


def stage_hood(m):
    """The jacket's collar, then the hoodie's hood pushed down over it: a thick fleece neck roll standing round the
    neck and the hood laid down the back, draped with the jacket out of their way (frozen, the jacket would trap them
    under its neckline, where they are sewn), then settled again on the frozen jacket."""
    freeze(m, *JACKET_PARTS)
    # The jacket's stand-and-fall collar: a band round the neckline whose top folds down over the stand along the roll
    # line. The hood goes over it.
    r = m.add_collar(garmentId=garments["jacket"], heightCm=8, easePercent=0, frontPercent=78, flarePercent=30, simulate=False)
    garments["collar"] = r["garmentId"]
    ids["collar"] = r["pieces"][0]["pieceId"]
    m.set_garment(garmentId=r["garmentId"], name="Jacket collar", bodyOffsetMm=21)   # clear of the jacket's own neckline and folds
    cp = piece_points(m, ids["collar"])
    top_y = max(q["y"] for q in cp)
    w0 = max(abs(q["x"]) for q in cp if abs(q["y"]) < 1e-3)
    w1 = max(abs(q["x"]) for q in cp if abs(q["y"] - top_y) < 1e-3)
    roll_y = 3.2
    half = w0 + (w1 - w0) * roll_y / top_y
    m.add_internal_line(pieceId=ids["collar"], points=[{"x": -half, "y": roll_y}, {"x": half, "y": roll_y}],
                        foldAngle=172, valley=True, strengthPercent=88, name="roll line")
    m.set_fabric(pieceId=ids["collar"], bend=90, stretch=97, shear=90, thickness=3.4, density=560)
    m.set_material(garmentId=garments["collar"], name="Navy canvas", texture=tex("canvas_navy"), tileCm=24, roughness=0.88)
    sim(m, "collar", 160)

    freeze(m, *JACKET_PARTS, "collar", on=False)
    fleece = dict(density=420, stretch=65, shear=50, damping=45, friction=80, thickness=3.2)
    # The hood pushed down, as a hood worn under a trucker jacket sits: it comes up out of the hoodie's neckline inside
    # the jacket and flops over the jacket's collar, a thick fleece ring standing round the neck...
    r = m.add_collar(garmentId=garments["hoodie"], heightCm=22, easePercent=16, frontPercent=88, flarePercent=0, rollCm=4.5, simulate=False)
    garments["cowl"] = r["garmentId"]
    ids["cowl"] = r["pieces"][0]["pieceId"]
    m.set_fabric(pieceId=ids["cowl"], bend=88, **{**fleece, "thickness": 4.0})
    m.set_material(garmentId=garments["cowl"], name="Hoodie fleece", texture=tex("fleece_charcoal"), tileCm=20, roughness=0.96)
    sim(m, "cowl", 220)
    # ...and the hood itself, sewn round the whole neckline so its edges come round to a V at the front, full enough to
    # bunch up round the neck rather than lie flat down the back.
    r = m.add_hood(garmentId=garments["hoodie"], lengthCm=28, widthCm=24, easePercent=28, frontPercent=100, simulate=False)
    garments["hood"] = r["garmentId"]
    for p in r["pieces"]:
        m.set_fabric(pieceId=p["pieceId"], bend=HOOD_BEND, **fleece)
    m.set_material(garmentId=garments["hood"], name="Hoodie fleece", texture=tex("fleece_charcoal"), tileCm=20, roughness=0.96)
    sim(m, "hood", 260)
    # Then the jacket is frozen and the hood settles again, so it comes to rest on it, not through it. (Frozen as well,
    # the collar's doubled-over fold kept the hood jittering.)
    freeze(m, *JACKET_PARTS)
    sim(m, "cowl", 120)
    sim(m, "hood", 220)
    layers(m, "hood")


def stage_accessories(m):
    freeze(m, "tee", "hoodie", *JACKET_PARTS, on=False)   # only the trousers stay frozen: the loops and rag hang on them
    pl = points["Front L"]
    waist_y = pl["waist"][1]
    wx = pl["waist"][0]
    brass = dict(color="#7a5c2e", metallic=0.88, roughness=0.42)
    bronze = dict(color="#3a2e21", metallic=0.7, roughness=0.55)

    # The shop rag tucked under a webbing strap at the left hip (no tool belt).
    web = dict(density=600, stretch=98, shear=92, bend=90, damping=40, friction=90, thickness=2.0)
    xc = wx - 16.5
    patch(m, "strap_rag", "Front L", kind="patch", level=5, x=xc - 1.6, y=waist_y - 14.0, widthCm=3.2, heightCm=13.6, easePercent=0, bend=92,
          garmentName="Straps")
    m.set_fabric(pieceId=ids["strap_rag"], **web)
    garments["straps"] = garments["Straps"]
    g = m.create_garment(name="Shop rag", particleDistance=0.8, layer=20, bodyOffsetMm=10.5, thicknessMm=1.6)
    garments["rag"] = g["garmentId"]
    at = m.locate_on_piece(pieceId=ids["Front L"], xCm=xc, yCm=waist_y - 14)["positionMetres"]
    rag = [{"x": 0, "y": 0, "edge": "hem1"}, {"x": 11, "y": -3, "edge": "hem2"}, {"x": 21, "y": 1, "edge": "side_b"},
           {"x": 23, "y": 21, "edge": "tuck"}, {"x": 1, "y": 21, "edge": "side_f"}]
    r = m.add_piece(garmentId=g["garmentId"], name="rag", points=rag, curvature=40, pos3d=[at[0] + 0.03, at[1] - 0.03, at[2] + 0.03], rot3d=[0, 40, 0],
                    fabric=dict(density=160, stretch=55, shear=30, bend=8, damping=30, friction=70, thickness=1.6))
    ids["rag"] = r["pieceId"]
    # 22 cm of hem gathered into 9 cm across the strap
    m.sew_surface_stitch(sourcePieceId=ids["rag"], sourceEdge="tuck", targetPieceId=ids["Front L"], x1=wx - 12.0, y1=waist_y - 8, x2=wx - 21.0, y2=waist_y - 8)
    m.set_material(garmentId=g["garmentId"], name="Shop rag", texture=tex("rag_red"), tileCm=14, roughness=0.94)
    sim(m, "rag", 320)
    sim(m, "straps", 60)
    m.add_hardware(hostPieceId=ids["strap_rag"], x=1.6, y=3.5, shape="buckle", widthCm=3.8, heightCm=2.6, name="buckle_strap_rag",
                   garmentName="Hardware", thicknessMm=3, liftMm=5, **brass)

    # Belt loops round the waistband and a button at the front.
    for band in ("Waistband front L", "Waistband front R", "Waistband back L", "Waistband back R"):
        bp = points[band]                      # bottom and in start at the centre, out and top at the side (x signed as cut)
        for i, f in enumerate((0.42, 0.88) if "front" in band else (0.3, 0.75)):
            lo_y = bp["bottom"][1] + f * (bp["out"][1] - bp["bottom"][1])
            hi_y = bp["in"][1] + f * (bp["top"][1] - bp["in"][1])
            key = f"loop_{band[10:].replace(' ', '_')}_{i}"
            patch(m, key, band, kind="patch", level=2, x=f * bp["out"][0] - 0.65, y=lo_y + 0.35, widthCm=1.3, heightCm=hi_y - lo_y - 0.7,
                  easePercent=0, bend=92, garmentName="Belt loops")
    garments["loops"] = garments["Belt loops"]
    sim(m, "loops", 90)
    bp = points["Waistband front L"]
    m.add_hardware(hostPieceId=ids["Waistband front L"], x=1.6, y=bp["out"][1] + 2.2, shape="button", widthCm=1.5, name="fly_button",
                   garmentName="Hardware", thicknessMm=3, liftMm=2, **bronze)

    # Pens in the left chest pocket, snaps down the front and on the flaps.
    p = points["jf_l"]
    cf, under_y = abs(p["hem"][0]), p["arm"][1]
    for i, (dx, col, metal) in enumerate(((8.0, "#a07c36", 0.9), (10.4, "#3a3a3d", 0.1), (12.6, "#a07c36", 0.9))):
        m.add_hardware(hostPieceId=ids["jf_l"], x=cf + POCKET_IN - 4.5 + dx, y=under_y + 6.0, shape="pen", widthCm=0.75, heightCm=6.5, name=f"pen_{i+1}",
                       garmentName="Pens", liftMm=7, color=col, metallic=metal, roughness=0.3)
    hem_y, cf_top = p["hem"][1], p["cf"][1]
    snaps = [("jf_r", -(cf + 2.6), hem_y + 4 + i * (cf_top - hem_y - 7) / 4) for i in range(5)]
    ko, hp = pl["out_hi"], pl["out_hip"]
    cy = ko[1] + 7.0
    cxm = ko[0] + (hp[0] - ko[0]) * (cy - ko[1]) / (hp[1] - ko[1]) - 0.5 - 17.0 / 2       # middle of the cargo flap, as in stage_pants
    snaps += [("chest_flap_r", -(cf + POCKET_IN + 0.5 + 6.5), under_y + 7.8),
              ("cargo_flap_l", cxm, cy + 21.0 - 5.5 + 2.4), ("cargo_flap_r", -cxm, cy + 21.0 - 5.5 + 2.4),
              ("jhem_r", -(cf + 2.6), hem_y - 2.5)]
    for i, (host, x, y) in enumerate(snaps):
        m.add_hardware(hostPieceId=ids[host], x=x, y=y, shape="snap", widthCm=1.2, name=f"snap_{i+1}", thicknessMm=3, **bronze)


def stage_check(m):
    """check_layers and check_pattern over everything, the critic's list, tucking; then everything is unfrozen."""
    layers(m, "whole outfit")
    r = m.check_pattern(maxIssues=60)
    print("  check_pattern (whole outfit):", r["summary"])
    c = m.critique_outfit(maxProblems=40)
    (WORK / "critique.json").write_text(json.dumps(c, indent=1))
    print("  critique:", c["summary"])
    for p in c["problems"][:14]:
        print(f"    [{p['severity']}] {p['type']} {p.get('garment')} / {p.get('piece')}: {p['description'][:110]}")
    if c["counts"].get("layer_show_through") or c["counts"].get("hem_order"):
        t = m.tuck_layers()
        print("  tuck_layers:", [(x["inner"], x["outer"], x["movedVertices"]) for x in t.get("tucked", [])])
        c = m.critique_outfit(maxProblems=40, checkMotion=False)
        (WORK / "critique-after-tuck.json").write_text(json.dumps(c, indent=1))
        print("  after tucking:", c["summary"])
    for g in m.get_project_summary()["garments"]:
        if g.get("frozen"):
            m.set_garment(garmentId=g["id"], frozen=False)


def stage_paint(m):
    """One painted texture per piece: weave, topstitching and worn edges along its own outline, dust where it collects."""
    tmp = WORK / "prepaint.garment.json"
    m.save_project(path=str(tmp))
    project = json.loads(tmp.read_text(encoding="utf-8"))
    by_id = {p["id"]: p for g in project["garments"] for p in g["pieces"]}
    out = TEX / "painted"
    pl = points["Front L"]
    knee_y, hem_y = pl["out_hi"][1], pl["hem"][1]
    waist_y, crotch_y = pl["cf"][1], pl["crotch"][1]
    jhem = points["jf_l"]["hem"][1]
    legs = [(knee_y - 2, 10, 0.5), (knee_y + 20, 10, 0.4), (hem_y + 6, 7, 0.6)]
    under_jacket = [(waist_y + 2, 5, 0.35)]                  # the jacket hem's shadow on the trouser tops
    spec = {}
    # No topstitching up the centre front: a 15 cm fly, J-stitched on the left front.
    fly = [(3.6, waist_y - 0.5), (3.6, crotch_y + 3.5), (3.0, crotch_y + 1.4), (1.6, crotch_y + 0.4), (0.4, crotch_y)]
    spec["Front L"] = dict(weave="charcoal", dust=0.2, dust_bands=legs, shade_bands=under_jacket,
                           no_stitch=[(-0.5, crotch_y - 4, 2.2, waist_y + 2)], lines=[fly])
    spec["Front R"] = dict(weave="charcoal", dust=0.2, dust_bands=legs, shade_bands=under_jacket,
                           no_stitch=[(-2.2, crotch_y - 4, 0.5, waist_y + 2)])
    for n in ("Back L", "Back R"):
        spec[n] = dict(weave="charcoal", dust=0.2, dust_bands=[(hem_y + 6, 7, 0.5)])
    for n in ("Waistband front L", "Waistband front R", "Waistband back L", "Waistband back R"):
        spec[n] = dict(weave="charcoal", dust=0.25, stitch=(0.45,))
    for n in ("knee_l", "knee_r"):
        spec[n] = dict(weave="knee", dust=0.7, wash=0.25, dust_bands=[(knee_y - 3, 9, 0.8)], edge_dark=0.5, stitch=(0.45, 0.9), edge_dust=0.2)
    for n in ("cargo_l", "cargo_r"):
        spec[n] = dict(weave="charcoal", dust=0.55, edge_dark=0.6, shade_top=0.6, lift=0.13, stitch=(0.45, 0.9), edge_dust=0.5)
    for n in ("cargo_flap_l", "cargo_flap_r"):
        spec[n] = dict(weave="charcoal", dust=0.55, edge_dark=0.6, lift=0.18, stitch=(0.45, 0.9), edge_dust=0.5)
    for n in ("jb", "jf_l", "jf_r"):
        spec[n] = dict(weave="navy", dust=0.3, dust_bands=[(jhem + 9, 11, 0.55)], stitch=(0.55, 1.0))
    for n in ("jhem_b", "jhem_l", "jhem_r"):
        spec[n] = dict(weave="navy", dust=0.6, stitch=(0.45, 0.9), edge_dust=0.6)
    for n in SLEEVE_PARTS:
        spec[n] = dict(weave="navy", dust=0.45)
    for n in ("chest_pocket_l", "chest_pocket_r"):
        spec[n] = dict(weave="navy", dust=0.5, edge_dark=0.7, shade_top=0.45, lift=0.14, edge_dust=0.4)
    for n in ("chest_flap_r", "collar"):
        spec[n] = dict(weave="navy", dust=0.45, edge_dark=0.65, lift=0.15, edge_dust=0.4)
    for n in ("welt_l", "welt_r"):
        spec[n] = dict(weave="navy", dust=0.3, edge_dark=0.6, stitch=(0.4,))
    for n in ("strap_rag",):
        spec[n] = dict(weave="webbing", dust=0.5, edge_dark=0.35, stitch=(0.3,))
    spec["name_patch"] = dict(weave="patch", dust=0.03, wash=0.0, edge_dark=0.25, stitch=(0.3,), thread=(0.3, 0.3, 0.3))
    spec["rag"] = dict(weave="rag", dust=1.0, wash=0.6, edge_dark=0.2, stitch=())
    for n in [k for k in ids if k.startswith("loop_")]:
        spec[n] = dict(weave="charcoal", dust=0.4, edge_dark=0.4, stitch=())
    # Whole garments: the tee, the hoodie and its hood.
    zips = {ids["hoodie_fl"]: points["hoodie_fl"]["cf"][0], ids["hoodie_fr"]: points["hoodie_fr"]["cf"][0]}
    for key, weave in (("tee", "jersey"), ("hoodie", "fleece"), ("cowl", "fleece"), ("hood", "fleece")):
        g = next(g for g in project["garments"] if g["id"] == garments[key])
        for i, piece in enumerate(g["pieces"]):
            name = f"{key}_{i}"
            ids[name] = piece["id"]
            spec[name] = dict(weave=weave, dust=0.2, edge_dark=0.35, stitch=(0.5,), zip_x=zips.get(piece["id"]),
                              shade_bands=[(jhem + 6, 6, 0.25)] if key == "tee" else ())
    for i, (name, kw) in enumerate(spec.items()):
        if name not in ids or ids[name] not in by_id:
            print("  (no piece", name + ")")
            continue
        path = paint.paint(by_id[ids[name]], out, name.replace(" ", "_"), seed=100 + 7 * i, **kw)
        m.set_material(pieceId=ids[name], name=name, texture=path, repeat=0, roughness=0.6 if kw["weave"] == "leather" else 0.92)
    print("  painted", len(spec), "pieces")


def stage_finish(m):
    m.save_project(path=str(OUT / "Gus-mechanic-v2.garment.json"))
    for ext in ("glb", "fbx"):
        m.export_garment(path=str(OUT / f"Gus-mechanic-v2.{ext}"), weldSeams=True)
    m.render_preview(svgPath=str(OUT / "Gus-mechanic-v2-pattern.svg"))
    r = m.compare_to_reference(referencePath=str(ROOT / ".dream-loop/concept.png"), outputPath=str(WORK / "compare.png"))
    print("  compare to concept: iou", r["silhouette"]["iou"], "| deltaE", {p["region"]: p["deltaE"] for p in r["palette"]})
    fit(m, "finish")
    fit_ = m.inspect_fit()
    print("  fit:", {k: fit_[k] for k in ("garmentCount", "vertexCount", "triangleCount", "penetratedVertices", "maxPenetrationMm")})
    print("  open seams:", [(o["pieceA"], o["pieceB"], o["gapMm"]) for o in fit_["openSeams"]])


STAGES = {"fabrics": stage_fabrics, "pants": stage_pants, "tee": stage_tee, "hoodie": stage_hoodie, "jacket": stage_jacket, "trim": stage_trim,
          "hood": stage_hood, "accessories": stage_accessories, "check": stage_check, "paint": stage_paint, "finish": stage_finish}


def main(names):
    order = list(STAGES)
    names = names or order
    m = Mcp(log=str(WORK / "mcp.log"))
    try:
        for name in names:
            i = order.index(name)
            if i > 0 and not ids:
                m.open_project(path=str(WORK / f"{order[i-1]}.garment.json"))
                st = json.loads((WORK / f"{order[i-1]}.ids.json").read_text())
                ids.update(st["ids"]); garments.update(st["garments"]); points.update(st["points"])
            t = time.time()
            print(f"== {name}")
            m.snapshot(action="save", name=f"start {name}", overwrite=True)
            STAGES[name](m)
            m.save_project(path=str(WORK / f"{name}.garment.json"))
            (WORK / f"{name}.ids.json").write_text(json.dumps({"ids": ids, "garments": garments, "points": points}))
            m.render_preview(pngPath=str(WORK / f"{name}.png"), width=1500, height=820, views="front,quarter,back")
            if name != "fabrics":
                m.render_preview(pngPath=str(WORK / f"{name}-labels.png"), width=1500, height=820, views="front,quarter,back", labels=True)
                c = m.snapshot(action="compare", name=f"start {name}", render=True, outputPath=str(WORK / f"{name}-before-after.png"), view="front")
                print("  stage change:", c["summary"][:200])
            print(f"   {time.time()-t:.1f}s")
    finally:
        m.close()


if __name__ == "__main__":
    main(sys.argv[1:])
