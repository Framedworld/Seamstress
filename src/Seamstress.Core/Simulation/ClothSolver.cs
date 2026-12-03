using System.Numerics;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;

namespace Seamstress.Core.Simulation;

/// <summary>Where one piece's particles live inside the solver arrays.</summary>
public sealed class ClothPiece
{
    public required PatternPiece Piece { get; init; }
    public required PieceMesh Mesh { get; init; }
    public required Garment Source { get; init; }
    public required int Offset { get; init; }

    /// <summary>False for pieces of garments that are only present as obstacles.</summary>
    public required bool Simulated { get; init; }

    /// <summary>Index of the garment the piece belongs to among the garments in the solver.</summary>
    public required int Garment { get; init; }
}

/// <summary>
/// Position-based cloth solver (XPBD with small substeps). Every mesh edge is a stretch constraint, every pair of
/// adjacent triangles a bend constraint, and every stitch pulls two particles together.
/// </summary>
public sealed partial class ClothSolver : IDisposable
{
    private const float FrameTime = 1f / 60f;
    private const float MaxSpeed = 8f;
    private const float SeamClosingSpeed = 0.8f;
    private const float SkinOffset = 0.002f;

    private IClothAccelerator? _accelerator;
    private byte[] _openStitchBytes = Array.Empty<byte>();
    private Func<Vector3[], ContactBroadphaseResult>? _acceleratorBroadphase;

    /// <summary>Human-readable compute backend currently driving this solver (e.g. "CUDA (...)" or "CPU").</summary>
    public string BackendName => _accelerator?.Name ?? "CPU";

    public Vector3[] Positions { get; }
    private readonly Vector3[] _previous;
    private readonly Vector3[] _velocity;
    private readonly float[] _invMass;
    private readonly float[] _thickness;
    private readonly float[] _friction;
    private readonly float[] _drag;
    private readonly float[] _clothThickness;
    private readonly bool[] _openStitch;
    private readonly bool[] _stitched;
    private readonly int[] _pieceOf;

    private int[] _ca = Array.Empty<int>(), _cb = Array.Empty<int>();
    private float[] _rest = Array.Empty<float>(), _compliance = Array.Empty<float>();
    private int[] _sa = Array.Empty<int>(), _sb = Array.Empty<int>();
    private int[] _pleatOf = Array.Empty<int>(); // the pleat each particle's cloth is folded into, or -1; see FoldLines.PleatIds
    private int[] _ha = Array.Empty<int>(), _hb = Array.Empty<int>(); // bending across seams
    private float[] _hrest = Array.Empty<float>(), _hcompliance = Array.Empty<float>();
    private Vector3[] _pieceShift = Array.Empty<Vector3>();
    private int[] _pieceStitches = Array.Empty<int>();
    private int[] _garmentOfPiece = Array.Empty<int>();
    private int[] _pieceLayer = Array.Empty<int>();
    private int _realParticleCount;
    private int _simulatedParticleCount;
    private bool _collides; // cloth-to-cloth contacts: self-collision, or frozen garments to collide with // the simulated garments' particles come first; the frozen ones follow
    private float[] _sewing = Array.Empty<float>();   // per garment: 1 while its seams are far apart, 0 once sewn
    private bool _anySewing;
    private float[] _inflation = Array.Empty<float>();
    private bool _hasInflation;
    private Vector3[] _inflationCentre = Array.Empty<Vector3>();
    private int[] _inflationCount = Array.Empty<int>();
    private float[] _gap = Array.Empty<float>();
    private float[] _bestGap = Array.Empty<float>();
    private int[] _stalled = Array.Empty<int>();
    private bool[] _sewn = Array.Empty<bool>();
    private float[] _pieceGap = Array.Empty<float>();  // per piece: widest of its own stitches, squared
    private int _fineMeshSubsteps = 1;                 // substeps the finest simulated mesh needs to stay as stiff as it should

    /// <summary>
    /// Substeps a mesh of this edge length (cm) needs: with too few, a fine mesh is stretchier than its fabric says,
    /// and a waistband cut at 0.85 cm slips over the hips that the same band at 1 cm holds on to.
    /// </summary>
    /// <summary>Substeps actually used each frame: the setting, or more when the mesh is fine enough to need it.</summary>
    public int EffectiveSubsteps => Math.Clamp(Math.Max(Settings.Substeps, _fineMeshSubsteps), 1, 64);

    public static int SubstepsForMesh(float particleDistanceCm)
        => particleDistanceCm >= 1f ? 1 : (int)Math.Clamp(MathF.Ceiling(16f / MathF.Pow(MathF.Max(particleDistanceCm, 0.3f), 2.5f)), 16, 64);
    private const int StallFrames = 45;

    public IReadOnlyList<ClothPiece> Pieces { get; }
    public SdfGrid? Collider { get; }
    public SimulationSettings Settings { get; }
    public int ParticleCount => Positions.Length;
    public int ConstraintCount => _ca.Length + _sa.Length;

    /// <summary>Largest distance between two stitched particles before the last step, in metres.</summary>
    public float SeamGap { get; private set; }

    /// <summary>Fastest particle after the last step, in metres per second.</summary>
    public float PeakSpeed { get; private set; }

    private ClothSolver(int count, List<ClothPiece> pieces, SdfGrid? collider, SimulationSettings settings)
    {
        Positions = new Vector3[count];
        _previous = new Vector3[count];
        _velocity = new Vector3[count];
        _invMass = new float[count];
        _thickness = new float[count];
        _friction = new float[count];
        _drag = new float[count];
        _clothThickness = new float[count];
        _openStitch = new bool[count];
        _stitched = new bool[count];
        _pieceOf = new int[count];
        Pieces = pieces;
        Collider = collider;
        Settings = settings;
    }

    /// <summary>
    /// Creates a solver for the <paramref name="simulated"/> garments. <paramref name="obstacles"/> are garments that
    /// stay frozen but that the simulated cloth may collide with.
    /// </summary>
    public static ClothSolver Create(IReadOnlyList<GarmentMesh> simulated, IReadOnlyList<GarmentMesh> obstacles,
        SdfGrid? collider, SimulationSettings settings, IReadOnlyList<CollisionForm>? colliders = null)
    {
        // Deactivated garments are left out entirely: not simulated, not collided with, not even registered.
        simulated = simulated.Where(g => !g.Garment.Deactivated).ToList();
        obstacles = obstacles.Where(g => !g.Garment.Deactivated).ToList();
        var pieces = new List<ClothPiece>();
        int count = 0;
        var offsets = new Dictionary<PieceMesh, int>();
        var garmentIds = new Dictionary<string, int>();
        int garmentCount = 0;
        void Register(GarmentMesh garmentMesh, bool isSimulated)
        {
            garmentIds[garmentMesh.Garment.Id] = garmentCount;
            foreach (var mesh in garmentMesh.Pieces)
            {
                var piece = garmentMesh.Garment.FindPiece(mesh.PieceId)!;
                offsets[mesh] = count;
                pieces.Add(new ClothPiece
                {
                    Piece = piece,
                    Mesh = mesh,
                    Source = garmentMesh.Garment,
                    Offset = count,
                    Simulated = isSimulated,
                    Garment = garmentCount,
                });
                count += mesh.VertexCount;
            }
            garmentCount++;
        }
        foreach (var g in simulated)
            Register(g, true);
        int simulatedCount = count;
        // Frozen garments are always there to collide with; the others only with self-collision on (or as the
        // surface that trim is stitched to).
        var registered = settings.SelfCollision || simulated.Any(g => g.Garment.SurfaceStitches.Count > 0)
            ? obstacles.ToList()
            : obstacles.Where(g => g.Garment.Frozen).ToList();
        foreach (var g in registered)
            Register(g, false);
        bool collides = settings.SelfCollision || registered.Any(g => g.Garment.Frozen);

        int realCount = count;
        var pieceLookup = pieces.Select((cp, idx) => (cp, idx)).ToDictionary(x => x.cp.Piece.Id, x => x);

        // Pre-count virtual surface-stitch anchors targeting frozen obstacle pieces so patch seams follow exact smooth
        // 3D host triangles (with outward fabric-thickness clearance) instead of snapping to jagged Delaunay vertices.
        int virtualAnchorCount = 0;
        foreach (var g in simulated)
        {
            foreach (var ss in g.Garment.SurfaceStitches)
            {
                if (!pieceLookup.TryGetValue(ss.SourcePieceId, out var src) || !pieceLookup.TryGetValue(ss.TargetPieceId, out var dst))
                    continue;
                if (dst.cp.Simulated)
                    continue;
                if (ss.SourceEdge >= 0 && ss.SourceEdge < src.cp.Mesh.EdgeChains.Length)
                    virtualAnchorCount += src.cp.Mesh.EdgeChains[ss.SourceEdge].Length;
            }
        }
        int totalCount = realCount + virtualAnchorCount;

        var solver = new ClothSolver(totalCount, pieces, collider, settings);
        solver._realParticleCount = realCount;
        solver._simulatedParticleCount = simulatedCount;
        foreach (var cp in pieces)
        {
            // Hard parts (pinned in every vertex) never bend or stretch, so however fine their mesh, they need no extra
            // substeps; the cloth around them decides.
            if (cp.Simulated && !Editing.Attachments.IsHardPart(cp.Piece, cp.Mesh))
                solver._fineMeshSubsteps = Math.Max(solver._fineMeshSubsteps,
                    SubstepsForMesh(cp.Source.EffectiveParticleDistance(cp.Piece, settings.CoarsestParticleDistance)));
        }
        // For every piece: boundary edge -> the vertex opposite it, used to resist folding across seams.
        var rims = new Dictionary<PieceMesh, Dictionary<long, int>>();
        var triangles = new List<int>();
        var ca = new List<int>();
        var cb = new List<int>();
        var rest = new List<float>();
        var compliance = new List<float>();

        for (int pi = 0; pi < pieces.Count; pi++)
        {
            var cloth = pieces[pi];
            var mesh = cloth.Mesh;
            var physics = cloth.Piece.Physics;
            int off = cloth.Offset;

            var positions = Mesher.CurrentPositions(cloth.Piece, mesh);
            if (cloth.Simulated)
                FoldLines.PreShape(cloth.Source, cloth.Piece, mesh, positions);
            var area = new float[mesh.VertexCount];
            for (int t = 0; t < mesh.Triangles.Length; t += 3)
            {
                int a = mesh.Triangles[t], b = mesh.Triangles[t + 1], c = mesh.Triangles[t + 2];
                var ab = mesh.Points[b] - mesh.Points[a];
                var ac = mesh.Points[c] - mesh.Points[a];
                float triArea = MathF.Abs(ab.X * ac.Y - ab.Y * ac.X) * 0.5f * 1e-4f; // cm² to m²
                area[a] += triArea / 3;
                area[b] += triArea / 3;
                area[c] += triArea / 3;
            }
            float density = MathF.Max(physics.Density, 5f) / 1000f; // g/m² to kg/m²
            float thickness = cloth.Source.EffectiveThicknessMm(cloth.Piece);
            for (int i = 0; i < mesh.VertexCount; i++)
            {
                int p = off + i;
                solver.Positions[p] = positions[i];
                solver._previous[p] = positions[i];
                float mass = MathF.Max(area[i] * density, 1e-7f);
                solver._invMass[p] = cloth.Simulated ? 1f / mass : 0f;
                solver._thickness[p] = (MathF.Max(thickness, 0.1f) + MathF.Max(cloth.Source.BodyOffset, 0f)) * 0.001f + SkinOffset;
                solver._friction[p] = Math.Clamp(physics.Friction / 100f, 0, 1) * 1.5f;
                solver._drag[p] = 0.2f + Math.Clamp(physics.Damping, 0, 100) * 0.06f;
                solver._clothThickness[p] = MathF.Max(thickness, 0.5f) * 0.001f;
                solver._pieceOf[p] = pi;
            }
            if (cloth.Simulated && cloth.Piece.PinKey == mesh.Key)
            {
                foreach (int index in cloth.Piece.Pins)
                {
                    if (index >= 0 && index < mesh.VertexCount)
                        solver._invMass[off + index] = 0f;
                }
            }
            foreach (int index in mesh.Triangles)
                triangles.Add(off + index);
            if (!cloth.Simulated)
                continue;

            // Unique edges with the vertices opposite them (one per adjacent triangle).
            var edges = new Dictionary<long, (int C, int D)>(Geometry.EdgeKey.Comparer);
            for (int t = 0; t < mesh.Triangles.Length; t += 3)
            {
                for (int k = 0; k < 3; k++)
                {
                    int a = mesh.Triangles[t + k], b = mesh.Triangles[t + (k + 1) % 3], c = mesh.Triangles[t + (k + 2) % 3];
                    long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                    edges[key] = edges.TryGetValue(key, out var existing) ? (existing.C, c) : (c, -1);
                }
            }

            float bendStiffness = BendStiffness(physics);
            // Set creases: the bending springs rest at the folded shape instead of flat, so the folds come back.
            float[]? crease = cloth.Piece.HasCreasesFor(mesh.Key, mesh.VertexCount) ? cloth.Piece.Crease : null;
            float creaseMix = Math.Clamp(cloth.Piece.CreaseStrength, 0f, 1f);
            var rim = rims[mesh] = new Dictionary<long, int>(Geometry.EdgeKey.Comparer);
            var folds = FoldLines.Edges(cloth.Piece, mesh);
            foreach (var (key, opposite) in edges)
            {
                if (opposite.D < 0)
                    rim[key] = opposite.C;
                int a = (int)(key >> 32), b = (int)(key & 0xFFFFFFFF);
                var d2 = mesh.Points[b] - mesh.Points[a];
                float shrinkX = Math.Clamp(physics.ShrinkWeft, 0.5f, 1.5f);
                float shrinkY = Math.Clamp(physics.ShrinkWarp, 0.5f, 1.5f);
                var d2Shrunk = new Vector2(d2.X * shrinkX, d2.Y * shrinkY);
                float length = d2Shrunk.Length() * 0.01f;
                if (length < 1e-6f)
                    continue;
                // Edges along the weave resist with the stretch stiffness, diagonal ones with the shear stiffness.
                float sin2 = 2 * d2.X * d2.Y / MathF.Max(1e-12f, d2.LengthSquared());
                float blend = sin2 * sin2;
                float grade = Math.Clamp(physics.Stretch + (physics.Shear - physics.Stretch) * blend, 0, 100);
                float stiffness = MathF.Pow(10f, 1f + 3f * grade / 100f);
                ca.Add(off + a);
                cb.Add(off + b);
                rest.Add(length);
                compliance.Add(1f / stiffness);

                if (opposite.D >= 0)
                {
                    var dAcross = mesh.Points[opposite.D] - mesh.Points[opposite.C];
                    float across = new Vector2(dAcross.X * shrinkX, dAcross.Y * shrinkY).Length() * 0.01f;
                    if (crease != null)
                    {
                        int c3 = opposite.C * 3, d3 = opposite.D * 3;
                        float folded = new Vector3(crease[d3] - crease[c3], crease[d3 + 1] - crease[c3 + 1], crease[d3 + 2] - crease[c3 + 2]).Length();
                        across += (folded - across) * creaseMix;
                    }
                    float bendCompliance = 1f / bendStiffness;
                    if (folds.Count > 0 && folds.TryGetValue(key, out var fold))
                    {
                        // Along a fold line the spring rests at the folded distance (see FoldLines).
                        Vector2 Shrunk(int v) => new(mesh.Points[v].X * shrinkX, mesh.Points[v].Y * shrinkY);
                        across = FoldLines.FoldedDistance(Shrunk(a), Shrunk(b), Shrunk(opposite.C), Shrunk(opposite.D), fold.Angle) * 0.01f;
                        bendCompliance = 1f / FoldLines.Stiffness(bendStiffness, fold.Strength);
                    }
                    ca.Add(off + opposite.C);
                    cb.Add(off + opposite.D);
                    rest.Add(across);
                    compliance.Add(bendCompliance);
                }
            }
        }

        var sa = new List<int>();
        var sb = new List<int>();
        var welds = new List<(int, int)>();
        var ha = new List<int>();
        var hb = new List<int>();
        var hrest = new List<float>();
        var hcompliance = new List<float>();
        static long EdgeKey(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
        foreach (var g in simulated)
        {
            for (int k = 0; k < g.Stitches.Count; k++)
            {
                var stitch = g.Stitches[k];
                var meshA = g.Pieces[stitch.PieceA];
                var meshB = g.Pieces[stitch.PieceB];
                int a = offsets[meshA] + stitch.VertexA;
                int b = offsets[meshB] + stitch.VertexB;
                sa.Add(a);
                sb.Add(b);
                welds.Add((a, b));
                solver._stitched[a] = true;
                solver._stitched[b] = true;

                // A seam is a hinge unless something resists folding across it. Tie the vertices facing each other
                // over the seam together at the distance they would have if both pieces lay flat, just like the
                // bend constraints inside a piece.
                if (k + 1 >= g.Stitches.Count || stitch.Folded)
                    continue;
                var next = g.Stitches[k + 1];
                if (next.PieceA != stitch.PieceA || next.PieceB != stitch.PieceB
                    || !rims[meshA].TryGetValue(EdgeKey(stitch.VertexA, next.VertexA), out int c)
                    || !rims[meshB].TryGetValue(EdgeKey(stitch.VertexB, next.VertexB), out int d))
                    continue;
                static (float Along, float Height) Local(PieceMesh m, int from, int to, int v)
                {
                    var e = m.Points[to] - m.Points[from];
                    float length = MathF.Max(e.Length(), 1e-6f);
                    var r = m.Points[v] - m.Points[from];
                    return (Vector2.Dot(r, e) / length / length, MathF.Abs(e.X * r.Y - e.Y * r.X) / length);
                }
                var lc = Local(meshA, stitch.VertexA, next.VertexA, c);
                var ld = Local(meshB, stitch.VertexB, next.VertexB, d);
                float edge = 0.5f * (Vector2.Distance(meshA.Points[stitch.VertexA], meshA.Points[next.VertexA])
                                   + Vector2.Distance(meshB.Points[stitch.VertexB], meshB.Points[next.VertexB]));
                float along = (lc.Along - ld.Along) * edge;
                float flat = MathF.Sqrt(along * along + (lc.Height + ld.Height) * (lc.Height + ld.Height)) * 0.01f;
                var pieceA = g.Garment.FindPiece(meshA.PieceId)!;
                var pieceB = g.Garment.FindPiece(meshB.PieceId)!;
                ha.Add(offsets[meshA] + c);
                hb.Add(offsets[meshB] + d);
                hrest.Add(flat);
                hcompliance.Add(2f / (BendStiffness(pieceA.Physics) + BendStiffness(pieceB.Physics)));
            }

            // Surface stitches: sew a patch/pocket/loop/placket edge smoothly onto a 2D line segment on a host piece.
            if (g.Garment.SurfaceStitches.Count > 0)
            {
                var hostNormalsCache = new Dictionary<string, (Vector3[] Pos, Vector3[] Norm)>();
                int nextAnchor = realCount;
                // Advance past any anchors already populated by an earlier simulated garment in the same solver.
                while (nextAnchor < totalCount && solver._stitched[nextAnchor])
                    nextAnchor++;

                foreach (var ss in g.Garment.SurfaceStitches)
                {
                    if (!pieceLookup.TryGetValue(ss.SourcePieceId, out var srcEntry) || !pieceLookup.TryGetValue(ss.TargetPieceId, out var dstEntry))
                        continue;
                    var srcCp = srcEntry.cp;
                    var dstCp = dstEntry.cp;
                    if (ss.SourceEdge < 0 || ss.SourceEdge >= srcCp.Mesh.EdgeChains.Length)
                        continue;
                    var chain = srcCp.Mesh.EdgeChains[ss.SourceEdge];
                    if (chain.Length == 0)
                        continue;

                    if (!dstCp.Simulated && nextAnchor + chain.Length <= totalCount)
                    {
                        if (!hostNormalsCache.TryGetValue(dstCp.Piece.Id, out var hostData))
                        {
                            var dpos = new Vector3[dstCp.Mesh.VertexCount];
                            Array.Copy(solver.Positions, dstCp.Offset, dpos, 0, dpos.Length);
                            var dnorm = Mesher.ComputeNormals(dpos, dstCp.Mesh.Triangles);
                            hostData = (dpos, dnorm);
                            hostNormalsCache[dstCp.Piece.Id] = hostData;
                        }
                        float srcThick = srcCp.Source.EffectiveThicknessMm(srcCp.Piece);
                        float dstThick = dstCp.Source.EffectiveThicknessMm(dstCp.Piece);
                        float layerSign = srcCp.Source.Layer >= dstCp.Source.Layer ? 1f : -1f;
                        // A patch in a garment that keeps more room from the body than its host stands that much
                        // further out; anchoring it closer would set the stitch against the body collision.
                        float clearance = (srcCp.Source.BodyOffset + srcThick) - (dstCp.Source.BodyOffset + dstThick);
                        float offset = layerSign * MathF.Max(0.5f * (srcThick + dstThick) + 1.8f, clearance) * 0.001f;

                        var dstPts = dstCp.Mesh.Points;
                        var dstTris = dstCp.Mesh.Triangles;
                        for (int ci = 0; ci < chain.Length; ci++)
                        {
                            float t = chain.Length > 1 ? ci / (float)(chain.Length - 1) : 0.5f;
                            var target2D = Vector2.Lerp(ss.TargetStart, ss.TargetEnd, t);
                            var q2 = new Vector3(target2D.X, target2D.Y, 0f);
                            int bestTri = 0;
                            float bestD2 = float.MaxValue;
                            float bestWa = 1f, bestWb = 0f, bestWc = 0f;
                            for (int ti = 0; ti < dstTris.Length; ti += 3)
                            {
                                var p0 = dstPts[dstTris[ti]];
                                var p1 = dstPts[dstTris[ti + 1]];
                                var p2 = dstPts[dstTris[ti + 2]];
                                var cp2 = SdfGrid.ClosestPointOnTriangle(
                                    q2, new Vector3(p0.X, p0.Y, 0f), new Vector3(p1.X, p1.Y, 0f), new Vector3(p2.X, p2.Y, 0f),
                                    out float wa, out float wb, out float wc);
                                float d2 = Vector3.DistanceSquared(q2, cp2);
                                if (d2 < bestD2)
                                {
                                    bestD2 = d2;
                                    bestTri = ti;
                                    bestWa = wa; bestWb = wb; bestWc = wc;
                                    if (d2 < 1e-10f) break;
                                }
                            }
                            int ia = dstTris[bestTri], ib = dstTris[bestTri + 1], ic = dstTris[bestTri + 2];
                            var pHost = hostData.Pos[ia] * bestWa + hostData.Pos[ib] * bestWb + hostData.Pos[ic] * bestWc;
                            var nHost = hostData.Norm[ia] * bestWa + hostData.Norm[ib] * bestWb + hostData.Norm[ic] * bestWc;
                            float nLen = nHost.Length();
                            nHost = nLen > 1e-6f ? nHost / nLen : Vector3.UnitZ;

                            int anchor = nextAnchor++;
                            var anchorPos = pHost + nHost * offset;
                            solver.Positions[anchor] = anchorPos;
                            solver._previous[anchor] = anchorPos;
                            solver._invMass[anchor] = 0f;
                            solver._pieceOf[anchor] = dstEntry.idx;
                            solver._stitched[anchor] = true;

                            int a = srcCp.Offset + chain[ci];
                            sa.Add(a);
                            sb.Add(anchor);
                            int nearestHost = bestWa >= bestWb && bestWa >= bestWc ? ia : (bestWb >= bestWc ? ib : ic);
                            welds.Add((a, dstCp.Offset + nearestHost));
                            solver._stitched[a] = true;
                        }
                    }
                    else
                    {
                        var dstPts = dstCp.Mesh.Points;
                        for (int ci = 0; ci < chain.Length; ci++)
                        {
                            float t = chain.Length > 1 ? ci / (float)(chain.Length - 1) : 0.5f;
                            var target2D = Vector2.Lerp(ss.TargetStart, ss.TargetEnd, t);
                            int bestV = 0;
                            float bestD2 = float.MaxValue;
                            for (int vi = 0; vi < dstPts.Length; vi++)
                            {
                                float d2 = Vector2.DistanceSquared(dstPts[vi], target2D);
                                if (d2 < bestD2) { bestD2 = d2; bestV = vi; }
                            }
                            int a = srcCp.Offset + chain[ci];
                            int b = dstCp.Offset + bestV;
                            if (a == b)
                                continue;
                            sa.Add(a);
                            sb.Add(b);
                            welds.Add((a, b));
                            solver._stitched[a] = true;
                            solver._stitched[b] = true;
                        }
                    }
                }
            }
        }
        solver._pieceLayer = pieces.Select(p => p.Source.Layer).ToArray();
        solver._collides = collides;
        if (collides)
        {
            foreach (var g in registered)
            {
                foreach (var stitch in g.Stitches)
                    welds.Add((offsets[g.Pieces[stitch.PieceA]] + stitch.VertexA, offsets[g.Pieces[stitch.PieceB]] + stitch.VertexB));
            }
            solver.BuildContactTopology(triangles.ToArray(), welds);
        }

        solver._garmentOfPiece = pieces.Select(p => p.Garment).ToArray();
        solver.SetCollisionForms(colliders, garmentIds);
        var inflation = new float[garmentCount];
        int inflationIndex = 0;
        foreach (var g in simulated)
            inflation[inflationIndex++] = Math.Clamp(g.Garment.Inflation, 0, 100);
        foreach (var g in registered)
            if (inflationIndex < inflation.Length)
                inflation[inflationIndex++] = 0;
        solver._inflation = inflation;
        solver._hasInflation = inflation.Any(v => v > 0);
        solver._inflationCentre = new Vector3[garmentCount];
        solver._inflationCount = new int[garmentCount];
        solver._sewing = new float[garmentCount];
        solver._gap = new float[garmentCount];
        solver._bestGap = Enumerable.Repeat(float.MaxValue, garmentCount).ToArray();
        solver._stalled = new int[garmentCount];
        solver._sewn = new bool[garmentCount];
        solver._pieceShift = new Vector3[pieces.Count];
        solver._pieceGap = new float[pieces.Count];
        solver._pieceStitches = new int[pieces.Count];
        solver._ca = ca.ToArray();
        solver._cb = cb.ToArray();
        solver._rest = rest.ToArray();
        solver._compliance = compliance.ToArray();
        solver._ha = ha.ToArray();
        solver._hb = hb.ToArray();
        solver._hrest = hrest.ToArray();
        solver._hcompliance = hcompliance.ToArray();
        solver._sa = sa.ToArray();
        solver._sb = sb.ToArray();
        solver._pleatOf = FoldLines.PleatIds(pieces, totalCount);
        solver._openStitchBytes = new byte[totalCount];
        // After the virtual anchors and every constraint exist, and before the accelerator copies the arrays.
        solver.PrepareConstraints();
        solver.TryAttachAccelerator(garmentCount, pieces.Count);
        return solver;
    }

    private void TryAttachAccelerator(int garmentCount, int pieceCount)
    {
        if (!ClothAcceleration.Enabled || ClothAcceleration.Factory == null || Positions.Length == 0)
            return;
        // Collision forms and inflation are only solved on the CPU; the accelerator steps aside rather than ignore them.
        if (_collisionForms.Count > 0 || _hasInflation)
        {
            AppLog.Write("Collision forms or inflation in use: simulating on the CPU.");
            return;
        }
        try
        {
            _accelerator = ClothAcceleration.Factory(new ClothSolverData
            {
                Positions = Positions,
                InvMass = _invMass,
                Thickness = _thickness,
                Friction = _friction,
                Drag = _drag,
                ClothThickness = _clothThickness,
                Stitched = _stitched,
                PieceOf = _pieceOf,
                GarmentOfPiece = _garmentOfPiece,
                PieceCount = pieceCount,
                GarmentCount = garmentCount,
                Ca = _ca,
                Cb = _cb,
                Rest = _rest,
                Compliance = _compliance,
                Ha = _ha,
                Hb = _hb,
                HRest = _hrest,
                HCompliance = _hcompliance,
                Sa = _sa,
                Sb = _sb,
                Collider = Collider,
            });
        }
        catch (Exception ex)
        {
            AppLog.Write($"GPU cloth accelerator unavailable, falling back to CPU: {ex.Message}");
            _accelerator = null;
        }
    }

    /// <summary>
    /// Drops constraint pairs where neither side can ever move (both pinned, frozen or anchors), which removes work
    /// from every substep without changing the result. The inverse-mass sums are not cached: the pinch core sets
    /// particles' inverse mass to 0 while it is held, so the solve loops read it live.
    /// </summary>
    private void PrepareConstraints()
    {
        var ca = new List<int>(_ca.Length);
        var cb = new List<int>(_ca.Length);
        var rest = new List<float>(_ca.Length);
        var compliance = new List<float>(_ca.Length);
        for (int c = 0; c < _ca.Length; c++)
        {
            if (_invMass[_ca[c]] + _invMass[_cb[c]] == 0)
                continue;
            ca.Add(_ca[c]);
            cb.Add(_cb[c]);
            rest.Add(_rest[c]);
            compliance.Add(_compliance[c]);
        }
        _ca = ca.ToArray();
        _cb = cb.ToArray();
        _rest = rest.ToArray();
        _compliance = compliance.ToArray();

        var sa = new List<int>(_sa.Length);
        var sb = new List<int>(_sa.Length);
        for (int c = 0; c < _sa.Length; c++)
        {
            if (_invMass[_sa[c]] + _invMass[_sb[c]] == 0)
                continue;
            sa.Add(_sa[c]);
            sb.Add(_sb[c]);
        }
        _sa = sa.ToArray();
        _sb = sb.ToArray();

        var ha = new List<int>(_ha.Length);
        var hb = new List<int>(_ha.Length);
        var hrest = new List<float>(_ha.Length);
        var hcompliance = new List<float>(_ha.Length);
        for (int c = 0; c < _ha.Length; c++)
        {
            if (_invMass[_ha[c]] + _invMass[_hb[c]] == 0)
                continue;
            ha.Add(_ha[c]);
            hb.Add(_hb[c]);
            hrest.Add(_hrest[c]);
            hcompliance.Add(_hcompliance[c]);
        }
        _ha = ha.ToArray();
        _hb = hb.ToArray();
        _hrest = hrest.ToArray();
        _hcompliance = hcompliance.ToArray();
    }

    public void Dispose()
    {
        _accelerator?.Dispose();
        _accelerator = null;
    }

    private static float BendStiffness(FabricPhysics physics)
        => MathF.Pow(10f, -2f + 3.5f * Math.Clamp(physics.Bend, 0, 100) / 100f);

    /// <summary>Advances the cloth by one display frame (1/60 s of simulated time at time scale 1).</summary>
    public void Step()
    {
        int substeps = Math.Clamp(Math.Max(Settings.Substeps, _fineMeshSubsteps), 1, 64);
        float h = FrameTime * Math.Clamp(Settings.TimeScale, 0.05f, 4f) / substeps;
        var x = Positions;
        int n = x.Length;

        // While a garment's seams are still far apart its pieces are being sewn together; gravity is held back for
        // that garment so the pieces do not fall off the avatar before they are attached. If the seams stop getting
        // closer (a seam that cannot close, such as a garment too tight for the body) the phase ends anyway.
        Array.Clear(_gap);
        Array.Clear(_pieceGap);
        Array.Clear(_openStitch);
        for (int c = 0; c < _sa.Length; c++)
        {
            int g = _garmentOfPiece[_pieceOf[_sa[c]]];
            float apart = Vector3.DistanceSquared(x[_sa[c]], x[_sb[c]]);
            _gap[g] = MathF.Max(_gap[g], apart);
            int pieceA = _pieceOf[_sa[c]], pieceB = _pieceOf[_sb[c]];
            _pieceGap[pieceA] = MathF.Max(_pieceGap[pieceA], apart);
            _pieceGap[pieceB] = MathF.Max(_pieceGap[pieceB], apart);
            if (apart > 0.002f * 0.002f)
                _openStitch[_sa[c]] = _openStitch[_sb[c]] = true;
        }
        float widest = 0;
        bool anySewing = false;
        for (int g = 0; g < _gap.Length; g++)
        {
            _gap[g] = MathF.Sqrt(_gap[g]);
            widest = MathF.Max(widest, _gap[g]);
            if (_gap[g] < _bestGap[g] - 0.001f)
            {
                _bestGap[g] = _gap[g];
                _stalled[g] = 0;
            }
            else if (++_stalled[g] > StallFrames)
            {
                _sewn[g] = true;
            }
            _sewing[g] = _sewn[g] ? 0f : Math.Clamp((_gap[g] - 0.01f) / 0.04f, 0f, 1f);
            if (_sewing[g] == 0)
                _sewn[g] = true;
            else
                anySewing = true;
        }
        _anySewing = anySewing;
        SeamGap = widest;
        // While a piece still has a seam more than a centimetre open, all of its cloth slides freely over the body,
        // not only its stitched points: gravity is held back in this phase, so nothing needs grip to stay up, and
        // with grip a panel that has to travel over a shoulder or round an arm sticks where it first touches and its
        // seam never closes. A piece whose own seams are closed keeps its grip (a cuff that must stay on the
        // forearm while the rest of the sleeve is still being sewn).
        for (int i = 0; i < _realParticleCount; i++)
        {
            int piece = _pieceOf[i];
            if (_pieceGap[piece] > 0.01f * 0.01f && _sewing[_garmentOfPiece[piece]] > 0f)
                _openStitch[i] = true;
        }
        var fullGravity = new Vector3(0, Settings.Gravity, 0);

        // Cloth pairs have to be found before they touch, so fast-moving cloth is searched several times a frame:
        // often enough that nothing travels further than the search distance in between. The speed that counts is
        // that of nearly all the cloth, not of the fastest particle: one swinging hem or a pinch set the pace for a
        // whole layered outfit and searching four to eight times a frame made it crawl. The few faster particles
        // that slip past in between are worked back out gently by the contacts. A small simulation searches for its
        // fastest cloth as before: it costs little, and a free hem swinging past another could otherwise slip through.
        const int LargeSimulation = 5000;
        float pace = _collides && _simulatedParticleCount > LargeSimulation ? SearchSpeed() : PeakSpeed;
        float travel = 2f * pace * h * substeps;
        int searchEvery = Math.Max(1,
            substeps / Math.Clamp((int)MathF.Ceiling(travel / (0.75f * ContactMargin)), 1, substeps));

        UpdatePinch();

        if (_accelerator != null)
        {
            // A pinch runs on the accelerator too: stepping a large garment on the CPU while it is held made the
            // view crawl the moment the cloth was grabbed.
            var pinchHands = PinchForAccelerator(substeps, h);
            for (int i = 0; i < n; i++)
                _openStitchBytes[i] = _openStitch[i] ? (byte)1 : (byte)0;
            var stepParams = new ClothStepParams
            {
                Substeps = substeps,
                SubstepDt = h,
                GravityY = Settings.Gravity,
                GroundPlane = Settings.GroundPlane,
                SelfCollision = _collides,
                SearchEvery = searchEvery,
                Sewing = _sewing,
                OpenStitch = _openStitchBytes,
                PinchHands = pinchHands,
            };
            PeakSpeed = _accelerator.StepFrame(stepParams,
                _collides ? _acceleratorBroadphase ??= FindContactsForAccelerator : null);
            _accelerator.DownloadPositions(x);
            return;
        }

        for (int step = 0; step < substeps; step++)
        {
            RidePinned(step, substeps);
            if (_collides && step % searchEvery == 0)
                FindContacts();
            ApplyInflation(h);
            foreach (var piece in Pieces)
            {
                float sewing = _sewing[piece.Garment];
                float gravityStep = (1f - sewing) * h;
                float dragOffset = 6f * sewing;
                int end = piece.Offset + piece.Mesh.VertexCount;
                for (int i = piece.Offset; i < end; i++)
                {
                    if (_invMass[i] == 0)
                        continue;
                    var v = (_velocity[i] + fullGravity * gravityStep) * MathF.Max(0, 1 - (_drag[i] + dragOffset) * h);
                    float speedSquared = v.LengthSquared();
                    if (speedSquared > MaxSpeed * MaxSpeed)
                        v *= MaxSpeed / MathF.Sqrt(speedSquared);
                    _previous[i] = x[i];
                    x[i] += v * h;
                }
            }

            ApplyPinch(h);
            SolveSeams(h, _anySewing);
            SolveDistances(h);
            SolveSeamHinges(h);
            SolveSeams(h, false);
            if (_collides)
                SolveContacts();
            (_bodyBlend, _bodyH) = ((step + 1f) / substeps, h);
            SolveBody();
            if (SolveCollisionForms())
                SolveBody();

            float invH = 1f / h;
            for (int i = 0; i < n; i++)
            {
                if (_invMass[i] != 0)
                    _velocity[i] = (x[i] - _previous[i]) * invH;
            }
        }

        float peak = 0;
        for (int i = 0; i < n; i++)
            peak = MathF.Max(peak, _velocity[i].LengthSquared());
        PeakSpeed = MathF.Sqrt(peak);
    }

    /// <summary>
    /// Runs CPU broadphase contact discovery for an accelerator on broadphase refresh substeps and packs the active
    /// point-triangle and hem edge-edge contacts for GPU-side resolution.
    /// </summary>
    private Vector3[]? _lastFrame;
    private readonly float[] _speedSample = new float[512];

    /// <summary>
    /// How fast nearly all the moving cloth travelled over the last frame (m/s): the 98th percentile of a sample, or
    /// the peak speed on the first frame.
    /// </summary>
    private float SearchSpeed()
    {
        int moving = _simulatedParticleCount > 0 ? _simulatedParticleCount : _realParticleCount;
        var x = Positions;
        float speed = PeakSpeed;
        if (_lastFrame != null && moving > 0)
        {
            int count = Math.Min(_speedSample.Length, moving);
            for (int k = 0; k < count; k++)
            {
                int i = (int)((long)k * moving / count);
                _speedSample[k] = Vector3.Distance(x[i], _lastFrame[i]) / FrameTime;
            }
            Array.Sort(_speedSample, 0, count);
            speed = MathF.Min(PeakSpeed, _speedSample[Math.Min(count - 1, (int)(count * 0.98f))]);
        }
        _lastFrame ??= new Vector3[x.Length];
        Array.Copy(x, _lastFrame, x.Length);
        return speed;
    }

    private ContactBroadphaseResult FindContactsForAccelerator(Vector3[] positions)
    {
        Array.Copy(positions, Positions, Positions.Length);
        FindContacts();
        return PackGpuContacts();
    }

    private void SolveDistances(float h)
    {
        var x = Positions;
        float invH2 = 1f / (h * h);
        for (int c = 0; c < _ca.Length; c++)
        {
            int a = _ca[c], b = _cb[c];
            float wa = _invMass[a], wb = _invMass[b];
            float w = wa + wb;
            if (w == 0)
                continue;
            var d = x[b] - x[a];
            float length = d.Length();
            if (length < 1e-9f)
                continue;
            float lambda = (length - _rest[c]) / (w + _compliance[c] * invH2);
            var correction = d * (lambda / length);
            x[a] += correction * wa;
            x[b] -= correction * wb;
        }
    }

    /// <summary>Bending resistance across seams; only once the seam has been pulled shut.</summary>
    private void SolveSeamHinges(float h)
    {
        var x = Positions;
        float invH2 = 1f / (h * h);
        for (int c = 0; c < _ha.Length; c++)
        {
            int a = _ha[c], b = _hb[c];
            float wa = _invMass[a], wb = _invMass[b];
            float w = wa + wb;
            var d = x[b] - x[a];
            float length = d.Length();
            if (w == 0 || length < 1e-9f || length > _hrest[c] * 1.5f)
                continue;
            float lambda = (length - _hrest[c]) / (w + _hcompliance[c] * invH2);
            var correction = d * (lambda / length);
            x[a] += correction * wa;
            x[b] -= correction * wb;
        }
    }

    private void SolveSeams(float h, bool assist)
    {
        var x = Positions;
        float closing = SeamClosingSpeed * h;
        if (assist)
        {
            Array.Clear(_pieceShift);
            Array.Clear(_pieceStitches);
        }
        for (int c = 0; c < _sa.Length; c++)
        {
            int a = _sa[c], b = _sb[c];
            float wa = _invMass[a], wb = _invMass[b];
            float w = wa + wb;
            if (w == 0)
                continue;
            var d = x[b] - x[a];
            float length = d.Length();
            if (length < 1e-9f)
                continue;
            // Stitched particles approach each other at a limited speed, so sewing far-apart edges draws the
            // pieces together gently instead of whipping the cloth around.
            float target = MathF.Max(0, Vector3.Distance(_previous[a], _previous[b]) - closing);
            if (length <= target)
                continue;
            var correction = d * ((length - target) / (length * w));
            x[a] += correction * wa;
            x[b] -= correction * wb;
            if (assist)
            {
                _pieceShift[_pieceOf[a]] += correction * wa;
                _pieceStitches[_pieceOf[a]]++;
                _pieceShift[_pieceOf[b]] -= correction * wb;
                _pieceStitches[_pieceOf[b]]++;
            }
        }
        if (!assist)
            return;
        // While pieces are still being sewn, the rest of each piece follows the average pull on its seams. Without
        // this only the seam edges would race ahead and curl over, because tension spreads slowly through the mesh.
        for (int i = 0; i < x.Length; i++)
        {
            int piece = _pieceOf[i];
            float sewing = _sewing[_garmentOfPiece[piece]];
            if (sewing == 0 || _invMass[i] == 0 || _stitched[i] || _pieceStitches[piece] == 0)
                continue;
            x[i] += _pieceShift[piece] * (sewing / _pieceStitches[piece]);
        }
    }

    private void SolveBody()
    {
        if (_movingBody != null)
        {
            SolveMovingBody();
            return;
        }
        var x = Positions;
        var sdf = Collider;
        bool ground = Settings.GroundPlane;
        for (int i = 0; i < x.Length; i++)
        {
            if (_invMass[i] == 0)
                continue;
            if (sdf != null && sdf.SamplePenetration(x[i], _thickness[i], out var normal, out float sdfDepth))
            {
                x[i] += normal * sdfDepth;
                ApplyFriction(i, normal, sdfDepth);
            }
            if (ground && x[i].Y < _thickness[i])
            {
                float depth = _thickness[i] - x[i].Y;
                x[i].Y = _thickness[i];
                ApplyFriction(i, Vector3.UnitY, depth);
            }
        }
    }

    private void ApplyFriction(int i, Vector3 normal, float depth, float friction = -1f)
    {
        // A stitch that is still open slides freely: thread tension beats friction, and otherwise two stitched
        // points resting on opposite sides of a ridge (a shoulder) would never meet.
        if (_openStitch[i])
            return;
        var move = Positions[i] - _previous[i];
        var tangent = move - normal * Vector3.Dot(move, normal);
        float slide = tangent.Length();
        if (slide < 1e-9f)
            return;
        float grip = (friction >= 0 ? friction : _friction[i]) * depth;
        Positions[i] -= slide <= grip ? tangent : tangent * (grip / slide);
    }

    /// <summary>Copies the current particle positions of a piece into a new drape array.</summary>
    public float[] ExtractDrape(ClothPiece piece)
    {
        var drape = new float[piece.Mesh.VertexCount * 3];
        for (int i = 0; i < piece.Mesh.VertexCount; i++)
        {
            var p = Positions[piece.Offset + i];
            drape[3 * i] = p.X;
            drape[3 * i + 1] = p.Y;
            drape[3 * i + 2] = p.Z;
        }
        return drape;
    }
}
