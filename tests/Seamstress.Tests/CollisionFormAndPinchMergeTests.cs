using System.Numerics;
using Seamstress.Core;
using Seamstress.Core.Geometry;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;
using Seamstress.Cuda;
using Xunit;
using Xunit.Abstractions;

namespace Seamstress.Tests;

/// <summary>
/// How upstream's collision forms, inflation and adjustable pinch size work together with this fork's CUDA
/// accelerator and rigid pinch core.
/// </summary>
// These switch the process-wide ClothAcceleration.Enabled, so they run one at a time.
[Collection("Cloth acceleration")]
public class CollisionFormAndPinchMergeTests
{
    private readonly ITestOutputHelper _output;

    public CollisionFormAndPinchMergeTests(ITestOutputHelper output) => _output = output;

    private static Garment Square(float sizeCm = 40)
    {
        var piece = new PatternPiece { Name = "Square" };
        piece.Points.Add(new PatternPoint(0, 0));
        piece.Points.Add(new PatternPoint(sizeCm, 0));
        piece.Points.Add(new PatternPoint(sizeCm, sizeCm));
        piece.Points.Add(new PatternPoint(0, sizeCm));
        var garment = new Garment { Name = "Cloth" };
        garment.Pieces.Add(piece);
        return garment;
    }

    private static ClothSolver Create(Garment garment, IReadOnlyList<CollisionForm>? forms = null)
        => ClothSolver.Create(new[] { Mesher.Build(garment) }, Array.Empty<GarmentMesh>(), null,
            new SimulationSettings { SelfCollision = false, GroundPlane = false }, forms);

    [Fact]
    public void TheCudaAcceleratorStepsAsideForCollisionFormsAndInflation()
    {
        if (!CudaClothBackend.Register())
        {
            _output.WriteLine($"CUDA error: {CudaClothBackend.LastError}");
            return; // Graceful skip on non-NVIDIA machines
        }
        bool before = ClothAcceleration.Enabled;
        ClothAcceleration.Enabled = true;
        try
        {
            var garment = Square();
            using (var plain = Create(garment))
                Assert.StartsWith("CUDA", plain.BackendName);

            var sphere = new CollisionForm { Shape = CollisionShape.Sphere, Position = new Vector3(0, -0.2f, 0), Size = new Vector3(0.2f) };
            using (var withForm = Create(garment, new[] { sphere }))
            {
                Assert.Equal("CPU", withForm.BackendName);
                withForm.Step();
            }

            // A form that does not collide is not solved at all, so the accelerator can keep the cloth.
            var off = new CollisionForm { Shape = CollisionShape.Sphere, Size = new Vector3(0.2f), Collides = false };
            using (var withIdleForm = Create(garment, new[] { off }))
                Assert.StartsWith("CUDA", withIdleForm.BackendName);

            garment.Inflation = 50;
            using (var inflated = Create(garment))
                Assert.Equal("CPU", inflated.BackendName);
        }
        finally
        {
            ClothAcceleration.Enabled = before;
        }
    }

    [Fact]
    public void ResizingAPinchWhileHoldingKeepsTheHeldCoreRigid()
    {
        bool before = ClothAcceleration.Enabled;
        ClothAcceleration.Enabled = false;
        try
        {
            using var solver = Create(Square());
            Assert.Equal("CPU", solver.BackendName);
            var cloth = solver.Pieces[0];
            // Take hold of the particle nearest the middle of the sheet, exactly where it is, so the hand stays put.
            var middle = Enumerable.Range(cloth.Offset, cloth.Mesh.VertexCount)
                .Select(i => solver.Positions[i]).Aggregate(Vector3.Zero, (a, b) => a + b) / cloth.Mesh.VertexCount;
            int grabbed = Enumerable.Range(cloth.Offset, cloth.Mesh.VertexCount)
                .OrderBy(i => Vector3.DistanceSquared(solver.Positions[i], middle)).First();
            var hand = solver.Positions[grabbed];
            solver.BeginPinch(hand, 0.05f);
            for (int f = 0; f < 30; f++)
                solver.Step();
            int small = solver.PinchedParticleCount;

            // The rest of the sheet hangs from the hand. Now hold more cloth without letting go.
            solver.SetPinchRadius(0.10f);
            solver.Step();
            int large = solver.PinchedParticleCount;
            var core = Enumerable.Range(cloth.Offset, cloth.Mesh.VertexCount)
                .Where(i => Vector3.Distance(solver.Positions[i], hand) < 0.02f).ToArray();
            var held = core.Select(i => solver.Positions[i]).ToArray();
            for (int f = 0; f < 60; f++)
                solver.Step();

            float drift = core.Select((i, k) => Vector3.Distance(solver.Positions[i], held[k])).Max();
            float grabbedFromHand = Vector3.Distance(solver.Positions[grabbed], hand);
            _output.WriteLine($"held {small} -> {large} particles; core of {core.Length} drifted {drift * 1000:F3} mm, "
                + $"grabbed particle {grabbedFromHand * 1000:F3} mm from the hand");
            Assert.True(large > small, "a larger radius takes hold of more cloth");
            Assert.True(core.Length > 1, "the middle of the held patch has several particles");
            Assert.True(drift < 1e-4f, $"the held core sagged under the hanging cloth by {drift * 1000:F2} mm");
            Assert.True(grabbedFromHand < 1e-4f, $"the grabbed particle left the hand by {grabbedFromHand * 1000:F2} mm");

            // Let go: the core gets its mass back and falls with the rest, without a fling.
            solver.EndPinch();
            solver.Step();
            var released = solver.Positions[grabbed];
            solver.Step();
            Assert.True(solver.Positions[grabbed].Y < released.Y, "the released cloth falls");
            Assert.True(solver.PeakSpeed < 2f, $"the cloth was flung when let go ({solver.PeakSpeed:F2} m/s)");
        }
        finally
        {
            ClothAcceleration.Enabled = before;
        }
    }

    [Fact]
    public void PinchRadiusIsClampedToHalfACentimetreAndThirtyCentimetres()
    {
        Assert.Equal(0.005f, ClothSolver.MinPinchRadius);
        Assert.Equal(0.3f, ClothSolver.MaxPinchRadius);
        Assert.Equal(0.5, AppSettings.MinPinchRadiusCm);
        Assert.Equal(30, AppSettings.MaxPinchRadiusCm);
    }
}
