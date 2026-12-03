using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Seamstress.Core.Model;
using Seamstress.Core.Simulation;

namespace Seamstress.Mcp;

// Collision forms for agents: rigid spheres, capsules and boxes the cloth drapes over (see docs/MCP.md).
public sealed partial class McpToolRegistry
{
    private static readonly string[] CollisionToolNames = { "add_collision_form", "set_collision_form", "delete_collision_form" };

    /// <summary>Room left round the measured head by <c>around: "head"</c>, in cm on the radius.</summary>
    private const float HeadClearanceCm = 1.5f;

    private static void AddCollisionFormFields(JsonObject properties)
    {
        properties["shape"] = Prop("string", "sphere, capsule or box.");
        properties["position"] = Vector3Prop("Centre [x, y, z] in metres, in the avatar's space (Y up, facing +Z).");
        properties["rotationDeg"] = Vector3Prop("Rotation [x, y, z] in degrees. A capsule's length runs along its own Y.");
        properties["diameterCm"] = Prop("number", "Sphere or capsule: diameter in cm.");
        properties["radiusCm"] = Prop("number", "Sphere or capsule: radius in cm (instead of diameterCm).");
        properties["heightCm"] = Prop("number", "Capsule: overall length in cm, end cap to end cap (at least its diameter).");
        properties["sizeCm"] = Vector3Prop("Box: full size [x, y, z] in cm.");
        properties["frictionPercent"] = Prop("number", "How strongly the form grips the cloth, 0 (slippery) to 100 (default 40).");
        properties["garmentId"] = Prop("string", "Only this garment collides with the form (for a hood form: the hoodie). Empty or 'all' for every garment (default).");
        properties["name"] = Prop("string", "Name shown in the Layers panel.");
        properties["collides"] = Prop("boolean", "Whether the form pushes cloth (default true). Turn it off to keep a shape the cloth has taken and let the form go.");
        properties["visible"] = Prop("boolean", "Whether the app draws its ghost (default true). A hidden form still collides.");
    }

    private static JsonObject Vector3Prop(string description) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = 3,
        ["maxItems"] = 3,
        ["description"] = description,
    };

    private static JsonArray WithCollisionTools(JsonArray tools)
    {
        var add = new JsonObject();
        AddCollisionFormFields(add);
        add["fitToGarment"] = Prop("string", "Garment ID: centre and size the form round that garment as it is now (as the app's + Collision Form does) and limit it to that garment. Explicit sizes and position given as well win.");
        add["around"] = Prop("string", "'head': a sphere at the avatar's measured head (its widest section), a little larger than the head; for holding a hood up while it drapes.");
        tools.Add(Tool("add_collision_form", "Add a collision form: a rigid sphere, capsule or box that pushes cloth out while it simulates, like a dress form or a mould. Use one to hold a hood up off the head (around: 'head', garmentId the hoodie), to give a collar or shoulder a shape (a capsule or box), or to wrap a garment round a shape. Forms are saved with the project, not exported, and left out while an animation plays. Returns the form's id and placement.",
            new JsonObject { ["type"] = "object", ["properties"] = add }));

        var set = new JsonObject { ["id"] = Prop("string", "Form ID (from add_collision_form or get_project_summary), or its name.") };
        AddCollisionFormFields(set);
        tools.Add(Tool("set_collision_form", "Change a collision form: move, turn or resize it, turn its collision off or on, show or hide it, set its friction or which garment it acts on. Only the fields given change.",
            new JsonObject { ["type"] = "object", ["properties"] = set }, "id"));
        tools.Add(Tool("delete_collision_form", "Remove a collision form.", Props(
            ("id", "string", "Form ID, or its name.")), "id"));
        return tools;
    }

    private bool IsCollisionTool(string name) => CollisionToolNames.Contains(name);

    private object DispatchCollisionForms(string name, JsonElement args) => name switch
    {
        "add_collision_form" => AddCollisionForm(args),
        "set_collision_form" => SetCollisionForm(args),
        "delete_collision_form" => DeleteCollisionForm(args),
        _ => throw new ArgumentException($"Unknown tool '{name}'."),
    };

    private static CollisionShape ShapeArg(string text) => text.Trim().ToLowerInvariant() switch
    {
        "sphere" => CollisionShape.Sphere,
        "capsule" => CollisionShape.Capsule,
        "box" or "cube" => CollisionShape.Box,
        _ => throw new ArgumentException($"shape must be sphere, capsule or box, not '{text}'."),
    };

    private CollisionForm FormArg(JsonElement args)
    {
        string id = ReqString(args, "id");
        var doc = _session.Doc;
        return doc.FindCollider(id)
            ?? doc.Colliders.FirstOrDefault(c => string.Equals(c.Name, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No collision form '{id}'. Forms: "
                + (doc.Colliders.Count == 0 ? "none" : string.Join(", ", doc.Colliders.Select(c => $"{c.Name} ({c.Id})"))) + ".");
    }

    private static object DescribeForm(CollisionForm form) => new
    {
        id = form.Id,
        name = form.Name,
        shape = form.Shape.ToString().ToLowerInvariant(),
        position = new[] { MathF.Round(form.Position.X, 4), MathF.Round(form.Position.Y, 4), MathF.Round(form.Position.Z, 4) },
        rotationDeg = new[] { MathF.Round(form.Rotation.X, 1), MathF.Round(form.Rotation.Y, 1), MathF.Round(form.Rotation.Z, 1) },
        diameterCm = form.Shape == CollisionShape.Box ? (float?)null : MathF.Round(form.Size.X * 100, 2),
        heightCm = form.Shape == CollisionShape.Capsule ? MathF.Round(form.Size.Y * 100, 2) : (float?)null,
        sizeCm = form.Shape == CollisionShape.Box
            ? new[] { MathF.Round(form.Size.X * 100, 2), MathF.Round(form.Size.Y * 100, 2), MathF.Round(form.Size.Z * 100, 2) }
            : null,
        frictionPercent = MathF.Round(form.Friction, 1),
        garmentId = form.GarmentId,
        collides = form.Collides,
        visible = form.Visible,
    };

    /// <summary>Applies the placement, size and switches given in <paramref name="args"/> to a form.</summary>
    private void ApplyFormFields(CollisionForm form, JsonElement args)
    {
        if (OptString(args, "shape") is { } shape)
        {
            var kind = ShapeArg(shape);
            if (kind != form.Shape)
            {
                // The new shape starts the size of the old one: a sphere or capsule keeps its diameter (and a
                // capsule its length), a box gives its largest side.
                float d = form.Shape == CollisionShape.Box ? MathF.Max(form.Size.X, MathF.Max(form.Size.Y, form.Size.Z)) : form.Size.X;
                float length = form.Shape == CollisionShape.Sphere ? d : MathF.Max(d, form.Size.Y);
                form.Size = kind == CollisionShape.Sphere ? new Vector3(d) : new Vector3(d, length, d);
                form.Shape = kind;
            }
        }
        if (TryFloat3(args, "position", out var position))
            form.Position = position;
        if (TryFloat3(args, "rotationDeg", out var rotation))
            form.Rotation = rotation;

        float? diameterCm = TryOptFloat(args, "diameterCm") ?? (TryOptFloat(args, "radiusCm") is { } r ? r * 2 : null);
        var size = form.Size;
        switch (form.Shape)
        {
            case CollisionShape.Sphere:
                if (diameterCm is { } ds)
                    size = new Vector3(ds / 100f);
                break;
            case CollisionShape.Capsule:
                if (diameterCm is { } dc)
                    size = new Vector3(dc / 100f, size.Y, dc / 100f);
                if (TryOptFloat(args, "heightCm") is { } h)
                    size.Y = h / 100f;
                size.Y = MathF.Max(size.Y, size.X);
                break;
            default:
                if (TryFloat3(args, "sizeCm", out var box))
                    size = box / 100f;
                break;
        }
        if (!(size.X > 0 && size.Y > 0 && size.Z > 0) || float.IsInfinity(size.X + size.Y + size.Z))
            throw new ArgumentException("Collision form sizes must be greater than 0.");
        form.Size = Vector3.Clamp(size, new Vector3(0.001f), new Vector3(20f));

        if (TryOptFloat(args, "frictionPercent") is { } friction)
            form.Friction = Math.Clamp(friction, 0, 100);
        if (args.TryGetProperty("garmentId", out var g) && g.ValueKind is JsonValueKind.String or JsonValueKind.Null)
        {
            string? id = g.ValueKind == JsonValueKind.Null ? null : g.GetString();
            if (string.IsNullOrWhiteSpace(id) || string.Equals(id, "all", StringComparison.OrdinalIgnoreCase))
                form.GarmentId = null;
            else
                form.GarmentId = (_session.Doc.FindGarment(id) ?? throw new ArgumentException($"Garment '{id}' not found.")).Id;
        }
        if (OptString(args, "name") is { } name && name.Trim().Length > 0)
            form.Name = name.Trim();
        if (args.TryGetProperty("collides", out var collides) && collides.ValueKind is JsonValueKind.True or JsonValueKind.False)
            form.Collides = collides.GetBoolean();
        if (args.TryGetProperty("visible", out var visible) && visible.ValueKind is JsonValueKind.True or JsonValueKind.False)
            form.Visible = visible.GetBoolean();
    }

    /// <summary>Where a sphere round the avatar's head goes: the centre of the head's widest section, a little larger.</summary>
    private (Vector3 Centre, float DiameterCm, float HeadTopCm) HeadSphere()
    {
        var m = BodyMeasurements.Measure(_session.Avatar.Mesh);
        if (m.Head.Count == 0)
            throw new ArgumentException("The avatar's head could not be measured.");
        var widest = m.Head.MaxBy(s => s.WidthCm)!;
        float radiusCm = 0.5f * MathF.Max(widest.WidthCm, widest.DepthCm) + HeadClearanceCm;
        return (widest.Centre, 2 * radiusCm, m.HeadTopCm);
    }

    private object AddCollisionForm(JsonElement args)
    {
        var doc = _session.Doc;
        string? around = OptString(args, "around");
        string? fitTo = OptString(args, "fitToGarment");
        if (around != null && fitTo != null)
            throw new ArgumentException("Give fitToGarment or around, not both.");
        var shape = OptString(args, "shape") is { } s ? ShapeArg(s) : CollisionShape.Sphere;
        var form = new CollisionForm { Shape = shape };
        form.Name = doc.UniqueName(OptString(args, "name") is { Length: > 0 } given ? given.Trim()
            : around != null ? "Head form" : shape.ToString());
        object? head = null;
        if (around != null)
        {
            if (!string.Equals(around.Trim(), "head", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"around must be 'head', not '{around}'.");
            if (shape != CollisionShape.Sphere)
                throw new ArgumentException("around: 'head' makes a sphere; leave shape out or give 'sphere'.");
            var (centre, diameterCm, topCm) = HeadSphere();
            form.Position = centre;
            form.Size = new Vector3(diameterCm / 100f);
            head = new { headTopCm = MathF.Round(topCm, 1), clearanceCm = HeadClearanceCm };
        }
        doc.Colliders.Add(form);
        try
        {
            if (fitTo != null)
            {
                var garment = doc.FindGarment(fitTo) ?? throw new ArgumentException($"Garment '{fitTo}' not found.");
                if (!_session.Workspace.FitCollisionForm(form.Id, garment.Id))
                    throw new ArgumentException($"'{garment.Name}' has no pieces to fit the form round.");
                form = _session.Doc.FindCollider(form.Id)!;
            }
            ApplyFormFields(form, args);
        }
        catch
        {
            _session.Doc.Colliders.RemoveAll(c => c.Id == form.Id);
            throw;
        }
        return new
        {
            form = DescribeForm(form),
            head,
            note = form.GarmentId == null
                ? "Every garment collides with this form. Give garmentId to limit it to one."
                : null,
        };
    }

    private object SetCollisionForm(JsonElement args)
    {
        var form = FormArg(args);
        var before = form.Clone();
        try
        {
            ApplyFormFields(form, args);
        }
        catch
        {
            // Leave the form as it was when an argument is wrong.
            form.Shape = before.Shape; form.Position = before.Position; form.Rotation = before.Rotation; form.Size = before.Size;
            form.Friction = before.Friction; form.GarmentId = before.GarmentId; form.Name = before.Name;
            form.Collides = before.Collides; form.Visible = before.Visible;
            throw;
        }
        return DescribeForm(form);
    }

    private object DeleteCollisionForm(JsonElement args)
    {
        var form = FormArg(args);
        _session.Doc.Colliders.RemoveAll(c => c.Id == form.Id);
        return new { deleted = form.Id, name = form.Name, remaining = _session.Doc.Colliders.Count };
    }
}
