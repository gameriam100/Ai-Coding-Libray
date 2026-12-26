using System;
using System.Collections.Generic;

namespace VoxelForge.Native;

internal enum EditKind { Place, Paint, Break }

/// <summary>Why a cell is left out of an edit; the higher value is the one reported.</summary>
internal enum EditRefusal { None, Unchanged, Outside, Occupied, Player }

/// <summary>The brush around a centre cell, including mirroring and the flat drawing layer.</summary>
internal readonly record struct BrushSpec(
    int Size, string Shape, bool Drawing, string DrawingAxis, bool MirrorX, bool MirrorY);

/// <summary>The space the player fills. No edit puts anything into it.</summary>
internal readonly record struct PlayerVolume(
    double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
{
    private const double Slack = 0.0001;

    public static PlayerVolume At(double eyeX, double eyeY, double eyeZ, double width, double height, double eyeHeight)
    {
        double feet = eyeY - eyeHeight, radius = width / 2;
        return new PlayerVolume(eyeX - radius, feet, eyeZ - radius, eyeX + radius, feet + height, eyeZ + radius);
    }

    private bool Overlaps(double x, double y, double z, double size) =>
        x + size > MinX + Slack && x < MaxX - Slack &&
        y + size > MinY + Slack && y < MaxY - Slack &&
        z + size > MinZ + Slack && z < MaxZ - Slack;

    public bool Touches(Cell cell) => Overlaps(cell.X, cell.Y, cell.Z, 1.0);

    /// <summary>The same test for a cell of the 1/16 grid, given in microvoxel coordinates.</summary>
    public bool TouchesMicro(int x, int y, int z) => Overlaps(x / 16.0, y / 16.0, z / 16.0, 1.0 / 16.0);

    /// <summary>The microvoxels the player is in, as the same test as <see cref="TouchesMicro"/>.</summary>
    public MicroVoxelRegionBounds MicroBounds() => new(
        (int)Math.Floor((MinX + Slack) * 16), (int)Math.Floor((MinY + Slack) * 16), (int)Math.Floor((MinZ + Slack) * 16),
        (int)Math.Ceiling((MaxX - Slack) * 16) - 1, (int)Math.Ceiling((MaxY - Slack) * 16) - 1,
        (int)Math.Ceiling((MaxZ - Slack) * 16) - 1);

    /// <summary>The block cells the player is in.</summary>
    public IEnumerable<Cell> Cells()
    {
        for (int x = (int)Math.Floor(MinX); x <= (int)Math.Floor(MaxX); x++)
        for (int y = (int)Math.Floor(MinY); y <= (int)Math.Floor(MaxY); y++)
        for (int z = (int)Math.Floor(MinZ); z <= (int)Math.Floor(MaxZ); z++)
        {
            var cell = new Cell(x, y, z);
            if (Touches(cell)) yield return cell;
        }
    }
}

/// <summary>What the resolver needs to know about the world.</summary>
internal interface IEditWorld
{
    bool InBounds(Cell cell);
    /// <summary>Something is there that a new block may not replace.</summary>
    bool IsSolid(Cell cell);
    /// <summary>Id of the full-size block in the cell, or null.</summary>
    string? BlockId(Cell cell);
    bool HasSmallBlocks(Cell cell);
}

/// <summary>What is placed: its id, and whether it is a 3D block (which fills one cell and cannot paint).</summary>
internal readonly record struct EditMaterial(string Id, bool CustomShape);

/// <summary>The cells an edit changes; the rest of the request is left out for <see cref="Refusal"/>.</summary>
internal readonly record struct EditResult(HashSet<Cell> Cells, EditRefusal Refusal);

/// <summary>
/// The one place that decides which cells an edit changes. The preview draws this
/// result and the edit writes it, so what is shown is what gets built.
/// </summary>
internal static class EditRules
{
    /// <summary>The cells the brush covers at a centre. Repeats are possible with mirroring.</summary>
    public static IEnumerable<Cell> Brush(Cell center, BrushSpec brush)
    {
        int size = Math.Clamp(brush.Size, 1, 16);
        int start = -(size - 1) / 2;
        int end = start + size - 1;
        bool drawing = brush.Drawing;
        string axis = drawing ? brush.DrawingAxis : "";
        for (int x = start; x <= end; x++)
        for (int y = start; y <= end; y++)
        for (int z = start; z <= end; z++)
        {
            if (drawing)
            {
                if (axis == "y" && y != 0) continue;
                if (axis == "x" && x != 0) continue;
                if (axis == "z" && z != 0) continue;
            }
            if (!IsInsideBrush(x, y, z, size, brush.Shape, drawing, axis)) continue;
            int px = center.X + x, py = center.Y + y, pz = center.Z + z;
            yield return new Cell(px, py, pz);
            if (brush.MirrorX)
            {
                if (drawing && axis == "y") yield return new Cell(center.X - x, py, pz);
                else if (drawing && axis == "x") yield return new Cell(px, py, center.Z - z);
                else if (drawing && axis == "z") yield return new Cell(center.X - x, py, pz);
                else if (!drawing) yield return new Cell(center.X - x, py, pz);
            }
            if (brush.MirrorY)
            {
                if (drawing && axis == "y") yield return new Cell(px, py, center.Z - z);
                else if (drawing && axis == "x") yield return new Cell(px, center.Y - y, pz);
                else if (drawing && axis == "z") yield return new Cell(px, center.Y - y, pz);
                else if (!drawing) yield return new Cell(px, center.Y - y, pz);
            }
            if (brush.MirrorX && brush.MirrorY)
            {
                if (drawing && axis == "y") yield return new Cell(center.X - x, py, center.Z - z);
                else if (drawing && axis == "x") yield return new Cell(px, center.Y - y, center.Z - z);
                else if (drawing && axis == "z") yield return new Cell(center.X - x, center.Y - y, pz);
                else if (!drawing) yield return new Cell(center.X - x, center.Y - y, pz);
            }
        }
    }

    private static bool IsInsideBrush(int x, int y, int z, int size, string shape, bool drawing, string axis)
    {
        if (shape == "Cube" || size == 1) return true;
        double radius = Math.Max(0.5, size / 2.0);
        double nx = (x + 0.5) / radius;
        double ny = (y + 0.5) / radius;
        double nz = (z + 0.5) / radius;
        if (drawing)
        {
            if (axis == "y") return shape switch
            {
                "Sphere" => nx * nx + nz * nz <= 1.3,
                "Cylinder" => nx * nx + nz * nz <= 1.2,
                "Pyramid" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Plane" => true,
                "Cone" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Diamond" => Math.Abs(x) + Math.Abs(z) <= size / 2.0,
                "Hollow cube" => Math.Abs(x) == (size - 1) / 2 || Math.Abs(z) == (size - 1) / 2,
                "Ring" => nx * nx + nz * nz <= 1.4 && nx * nx + nz * nz >= 0.35,
                "Dome" => nx * nx + nz * nz <= 1.3,
                _ => true
            };
            if (axis == "x") return Math.Abs(y) + Math.Abs(z) <= size / 2.0;
            if (axis == "z") return Math.Abs(x) + Math.Abs(y) <= size / 2.0;
        }
        return shape switch
        {
            "Sphere" => nx * nx + ny * ny + nz * nz <= 1.3,
            "Cylinder" => nx * nx + nz * nz <= 1.2,
            "Pyramid" => Math.Abs(x) + Math.Abs(z) <= (size - 1) / 2.0 + (size - 1 - Math.Abs(y)) / 2.0,
            "Plane" => y == 0,
            "Cone" => Math.Abs(x) + Math.Abs(z) <= Math.Max(0, (size - 1 - y) / 2.0),
            "Diamond" => Math.Abs(x) + Math.Abs(y) + Math.Abs(z) <= size / 2.0,
            "Hollow cube" => Math.Abs(x) == (size - 1) / 2 || Math.Abs(y) == (size - 1) / 2 || Math.Abs(z) == (size - 1) / 2,
            "Ring" => nx * nx + nz * nz <= 1.4 && nx * nx + nz * nz >= 0.35,
            "Dome" => nx * nx + nz * nz + ny * ny <= 1.3 && y >= 0,
            _ => true
        };
    }

    /// <summary>
    /// The cells one stroke centre asks for. A 3D block placed outside drawing mode takes
    /// its own cell only; everything else takes the brush.
    /// </summary>
    public static IEnumerable<Cell> Candidates(Cell center, EditKind kind, EditMaterial material, BrushSpec brush) =>
        material.CustomShape && kind != EditKind.Break && !brush.Drawing ? [center] : Brush(center, brush);

    /// <summary>Which of the requested cells the edit changes.</summary>
    public static EditResult Resolve(IEnumerable<Cell> candidates, EditKind kind, EditMaterial material,
        IEditWorld world, PlayerVolume? player)
    {
        var cells = new HashSet<Cell>();
        var refusal = EditRefusal.None;
        foreach (Cell cell in candidates)
        {
            EditRefusal reason = Judge(cell, kind, material, world, player);
            if (reason == EditRefusal.None) cells.Add(cell);
            else if (reason > refusal) refusal = reason;
        }
        return new EditResult(cells, refusal);
    }

    public static EditRefusal Judge(Cell cell, EditKind kind, EditMaterial material,
        IEditWorld world, PlayerVolume? player)
    {
        if (!world.InBounds(cell)) return EditRefusal.Outside;
        if (kind == EditKind.Break)
            return world.BlockId(cell) is null ? EditRefusal.Unchanged : EditRefusal.None;
        if (kind == EditKind.Paint)
        {
            // 3D blocks cannot be painted on.
            if (material.CustomShape || world.BlockId(cell) is not string id || id == material.Id)
                return EditRefusal.Unchanged;
        }
        if (player is PlayerVolume body && body.Touches(cell)) return EditRefusal.Player;
        if (kind == EditKind.Place &&
            (world.IsSolid(cell) || material.CustomShape && world.HasSmallBlocks(cell)))
            return EditRefusal.Occupied;
        return EditRefusal.None;
    }

    /// <summary>
    /// Breaking where the brush holds no full block takes the small blocks of the centre cell.
    /// </summary>
    public static bool BreaksSmallBlocks(Cell center, BrushSpec brush, IEditWorld world)
    {
        if (!world.HasSmallBlocks(center)) return false;
        foreach (Cell cell in Brush(center, brush))
            if (world.InBounds(cell) && world.BlockId(cell) is not null) return false;
        return true;
    }

    /// <summary>One or two words for a click that changed nothing.</summary>
    public static string? Word(EditRefusal refusal) => refusal switch
    {
        EditRefusal.Player => "Blocked",
        EditRefusal.Occupied => "Occupied",
        EditRefusal.Outside => "Outside",
        _ => null
    };

    /// <summary>True when some point of the cell is within reach of the eye.</summary>
    public static bool WithinReach(Cell cell, double eyeX, double eyeY, double eyeZ, double reach)
    {
        double dx = Math.Max(0, Math.Max(cell.X - eyeX, eyeX - (cell.X + 1.0)));
        double dy = Math.Max(0, Math.Max(cell.Y - eyeY, eyeY - (cell.Y + 1.0)));
        double dz = Math.Max(0, Math.Max(cell.Z - eyeZ, eyeZ - (cell.Z + 1.0)));
        return dx * dx + dy * dy + dz * dz <= reach * reach + 1e-9;
    }

    /// <summary>
    /// The cell a drag aims at on the locked plane of the first face: both directions of the
    /// plane follow the ray, the cell along the plane's axis stays. False beyond reach.
    /// </summary>
    public static bool TryProjectOnPlane(
        double originX, double originY, double originZ,
        double directionX, double directionY, double directionZ,
        int axis, double plane, int layer, double reach, out Cell cell)
    {
        cell = default;
        double origin = axis == 0 ? originX : axis == 1 ? originY : originZ;
        double direction = axis == 0 ? directionX : axis == 1 ? directionY : directionZ;
        double length = Math.Sqrt(directionX * directionX + directionY * directionY + directionZ * directionZ);
        if (Math.Abs(direction) < 1e-8 || length < 1e-12) return false;
        double t = (plane - origin) / direction;
        if (t <= 0 || !double.IsFinite(t) || t * length > reach + 1e-9) return false;
        int x = (int)Math.Floor(originX + directionX * t);
        int y = (int)Math.Floor(originY + directionY * t);
        int z = (int)Math.Floor(originZ + directionZ * t);
        cell = axis == 0 ? new Cell(layer, y, z) : axis == 1 ? new Cell(x, layer, z) : new Cell(x, y, layer);
        return true;
    }

    /// <summary>
    /// The face a ray hit: the one the traversal reported. Only a ray that starts inside
    /// a cell has none; then it is the face looking back along the ray.
    /// </summary>
    public static (double X, double Y, double Z) HitFace(
        double normalX, double normalY, double normalZ,
        double directionX, double directionY, double directionZ)
    {
        double length = Math.Sqrt(normalX * normalX + normalY * normalY + normalZ * normalZ);
        if (length > 1e-5) return (normalX / length, normalY / length, normalZ / length);
        double x = Math.Abs(directionX), y = Math.Abs(directionY), z = Math.Abs(directionZ);
        if (x == 0 && y == 0 && z == 0) return (0, 1, 0);
        if (y >= x && y >= z) return (0, -Math.Sign(directionY), 0);
        return x >= z ? (-Math.Sign(directionX), 0, 0) : (0, 0, -Math.Sign(directionZ));
    }
}
