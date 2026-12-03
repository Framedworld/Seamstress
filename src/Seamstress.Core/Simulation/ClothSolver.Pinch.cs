using System.Numerics;

namespace Seamstress.Core.Simulation;

// Pinching: the user takes hold of the cloth at a point and drags it. The particles around that point follow the
// hand, most strongly at its centre, while the rest of the simulation (seams, stretch, collisions) keeps running,
// so the cloth can be tugged into place but not pulled through the body.
public sealed partial class ClothSolver
{
    private const float PinchMaxSpeed = 1.5f;
    private const float PinchPickDistance = 0.10f;
    /// <summary>Smallest and largest pinch radius, in metres (0.5 cm to 30 cm).</summary>
    public const float MinPinchRadius = 0.005f, MaxPinchRadius = 0.3f;

    private readonly object _pinchGate = new();
    private Vector3? _pinchRequest;
    private string? _pinchPieceId;
    private float _pinchRadius;
    private Vector3 _pinchTarget;
    private bool _pinchRelease;
    private bool _pinchRecapture;
    private int _pinchGarment = -1;

    private int[] _pinched = Array.Empty<int>();
    private float[] _pinchStrength = Array.Empty<float>();
    private Vector3[] _pinchOffset = Array.Empty<Vector3>();
    private Vector3 _pinchHand;
    // The middle of the held patch is held rigidly (its mass set aside) so it stays under the cursor however much
    // cloth hangs from it; only the rim gives. Their own masses come back when the cloth is let go.
    internal const float PinchCoreStrength = 0.5f;
    private int[] _pinchCore = Array.Empty<int>();
    private float[] _pinchCoreMass = Array.Empty<float>();
    private bool _pinchChanged;
    private Vector3[] _pinchHands = Array.Empty<Vector3>();

    /// <summary>True while a patch of cloth is being held. Safe to call from any thread.</summary>
    public bool IsPinching
    {
        get
        {
            lock (_pinchGate)
                return _pinched.Length > 0 || _pinchRequest != null;
        }
    }

    public int PinchedParticleCount => _pinched.Length;

    /// <summary>Takes hold of the simulated cloth nearest to <paramref name="point"/>. Safe to call from any thread.</summary>
    /// <param name="pieceId">Take hold of this piece's cloth (nearest to the point), not whatever is nearest.</param>
    public void BeginPinch(Vector3 point, float radius = 0.05f, string? pieceId = null)
    {
        lock (_pinchGate)
        {
            _pinchRequest = point;
            _pinchPieceId = pieceId;
            _pinchRadius = Math.Clamp(radius, MinPinchRadius, MaxPinchRadius);
            _pinchTarget = point;
            _pinchRelease = false;
        }
    }

    /// <summary>
    /// Changes how much cloth the pinch holds. While cloth is held it is taken hold of again around the hand at the
    /// new size (same garment, same piece filter). Safe to call from any thread.
    /// </summary>
    public void SetPinchRadius(float radius)
    {
        lock (_pinchGate)
        {
            _pinchRadius = Math.Clamp(radius, MinPinchRadius, MaxPinchRadius);
            _pinchRecapture = true;
        }
    }

    /// <summary>Moves the hand; the held cloth follows at a limited speed.</summary>
    public void MovePinch(Vector3 target)
    {
        lock (_pinchGate)
            _pinchTarget = target;
    }

    public void EndPinch()
    {
        lock (_pinchGate)
        {
            _pinchRelease = true;
            _pinchRequest = null;
        }
    }

    /// <summary>Start of a frame: act on what the user did since the last one.</summary>
    private void UpdatePinch()
    {
        Vector3? request;
        float radius;
        bool recapture;
        lock (_pinchGate)
        {
            if (_pinchRelease)
            {
                // Let go without a fling: while held, the cloth carries the speed of being dragged against its own
                // seams and stretch, which threw a sleeve 12 cm the moment it was released.
                if (_accelerator == null)
                {
                    foreach (int i in _pinched)
                        _velocity[i] = Vector3.Zero;
                }
                _pinched = Array.Empty<int>();
                _pinchRelease = false;
                _pinchRecapture = false;
                _pinchGarment = -1;
                _pinchChanged = true;
                RestorePinchCore();
            }
            request = _pinchRequest;
            radius = _pinchRadius;
            recapture = _pinchRecapture;
            _pinchRequest = null;
            _pinchRecapture = false;
        }
        if (request is { } point)
        {
            CapturePinch(point, radius, snapToCloth: true);
            return;
        }
        if (recapture && _pinched.Length > 0)
            CapturePinch(_pinchHand, radius, snapToCloth: false);
    }

    private void CapturePinch(Vector3 point, float radius, bool snapToCloth)
    {
        // The held core's own masses come back first, so the new set is chosen from the cloth as it is.
        RestorePinchCore();
        string? onlyPiece;
        lock (_pinchGate)
            onlyPiece = _pinchPieceId;
        var x = Positions;
        int garment = snapToCloth ? -1 : _pinchGarment;
        int nearest = -1;
        float best = PinchPickDistance * PinchPickDistance;
        for (int i = 0; i < x.Length; i++)
        {
            if (_invMass[i] == 0 || (onlyPiece != null && Pieces[_pieceOf[i]].Piece.Id != onlyPiece))
                continue;
            if (garment >= 0 && _garmentOfPiece[_pieceOf[i]] != garment)
                continue;
            float d = Vector3.DistanceSquared(x[i], point);
            if (d < best)
            {
                best = d;
                nearest = i;
            }
        }
        if (nearest < 0)
        {
            // Nothing to take hold of here: whatever was held stays held, with its rigid core back.
            BuildPinchCore();
            return;
        }
        if (garment < 0)
            garment = _pinchGarment = _garmentOfPiece[_pieceOf[nearest]];

        // Everything within the radius comes along, fading out towards the rim so the cloth is not creased there.
        var centre = snapToCloth ? x[nearest] : _pinchHand;
        var particles = new List<int>();
        var strength = new List<float>();
        var offsets = new List<Vector3>();
        for (int i = 0; i < x.Length; i++)
        {
            if (_invMass[i] == 0 || _garmentOfPiece[_pieceOf[i]] != garment)
                continue;
            float d = Vector3.Distance(x[i], centre);
            if (d >= radius && i != nearest)
                continue;
            float falloff = MathF.Max(0f, 1f - d / radius);
            particles.Add(i);
            strength.Add(i == nearest ? 1f : falloff * falloff);
            offsets.Add(x[i] - centre);
        }
        if (snapToCloth)
            _pinchHand = centre;
        _pinched = particles.ToArray();
        _pinchStrength = strength.ToArray();
        _pinchOffset = offsets.ToArray();
        BuildPinchCore();
    }

    /// <summary>
    /// Holds the middle of the held patch rigidly (inverse mass 0) and tells the accelerator about the new set.
    /// Call <see cref="RestorePinchCore"/> before changing the held set.
    /// </summary>
    private void BuildPinchCore()
    {
        var core = new List<int>();
        for (int k = 0; k < _pinched.Length; k++)
        {
            if (_pinchStrength[k] >= PinchCoreStrength)
                core.Add(_pinched[k]);
        }
        _pinchCore = core.ToArray();
        _pinchCoreMass = _pinchCore.Select(i => _invMass[i]).ToArray();
        foreach (int i in _pinchCore)
            _invMass[i] = 0f;
        // The accelerator is handed the new set on its next frame.
        _pinchChanged = true;
    }

    private void RestorePinchCore()
    {
        for (int k = 0; k < _pinchCore.Length; k++)
            _invMass[_pinchCore[k]] = _pinchCoreMass[k];
        _pinchCore = Array.Empty<int>();
        _pinchCoreMass = Array.Empty<float>();
    }

    /// <summary>Hands the held cloth to the accelerator when it changed, and the hand's path through this frame.</summary>
    private Vector3[]? PinchForAccelerator(int substeps, float h)
    {
        if (_pinchChanged)
        {
            _accelerator!.SetPinch(_pinched, _pinchStrength, _pinchOffset, PinchCoreStrength);
            _pinchChanged = false;
        }
        if (_pinched.Length == 0)
            return null;
        if (_pinchHands.Length != substeps)
            _pinchHands = new Vector3[substeps];
        for (int s = 0; s < substeps; s++)
            _pinchHands[s] = MoveHand(h);
        return _pinchHands;
    }

    /// <summary>One substep of the hand towards where the user is dragging, at a limited speed.</summary>
    private Vector3 MoveHand(float h)
    {
        Vector3 target;
        lock (_pinchGate)
            target = _pinchTarget;
        var toTarget = target - _pinchHand;
        float distance = toTarget.Length();
        float step = PinchMaxSpeed * h;
        _pinchHand = distance <= step ? target : _pinchHand + toTarget * (step / distance);
        return _pinchHand;
    }

    /// <summary>Every substep: draw the held particles towards the hand.</summary>
    private void ApplyPinch(float h)
    {
        if (_pinched.Length == 0)
            return;
        MoveHand(h);
        var x = Positions;
        for (int k = 0; k < _pinched.Length; k++)
        {
            int i = _pinched[k];
            x[i] += (_pinchHand + _pinchOffset[k] - x[i]) * _pinchStrength[k];
        }
    }
}
