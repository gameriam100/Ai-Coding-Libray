using System;
using System.Numerics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Media3D;
using NumericsVector3 = System.Numerics.Vector3;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private bool TryBuildDemo7Ray(Point viewportPoint, out Demo7VoxelRay ray)
    {
        ray = default;
        Camera? camera = CurrentCamera;
        if (camera is null) return false;

        double width = RendererViewportWidthDip;
        double height = RendererViewportHeightDip;
        double ndcX = Math.Clamp(viewportPoint.X / width * 2.0 - 1.0, -1.0, 1.0);
        double ndcY = Math.Clamp(1.0 - viewportPoint.Y / height * 2.0, -1.0, 1.0);
        Vector3D origin;
        Vector3D direction;

        if (camera is PerspectiveCamera perspective)
        {
            Vector3D forward = perspective.LookDirection;
            if (forward.LengthSquared < 1e-10) return false;
            forward.Normalize();
            Vector3D right = Vector3D.CrossProduct(forward, perspective.UpDirection);
            if (right.LengthSquared < 1e-10) right = new Vector3D(1, 0, 0);
            else right.Normalize();
            Vector3D up = Vector3D.CrossProduct(right, forward);
            if (up.LengthSquared < 1e-10) up = new Vector3D(0, 1, 0);
            else up.Normalize();

            double halfHorizontal = Math.Clamp(perspective.FieldOfView, 10.0, 150.0) * Math.PI / 360.0;
            double halfVertical = Math.Atan(Math.Tan(halfHorizontal) / Math.Max(width / height, 0.01));
            direction = forward +
                right * (ndcX * Math.Tan(halfHorizontal)) +
                up * (ndcY * Math.Tan(halfVertical));
            if (direction.LengthSquared < 1e-10) return false;
            direction.Normalize();
            origin = new Vector3D(perspective.Position.X, perspective.Position.Y, perspective.Position.Z);
        }
        else if (camera is OrthographicCamera orthographic)
        {
            Vector3D forward = orthographic.LookDirection;
            if (forward.LengthSquared < 1e-10) return false;
            forward.Normalize();
            Vector3D right = Vector3D.CrossProduct(forward, orthographic.UpDirection);
            if (right.LengthSquared < 1e-10) right = new Vector3D(1, 0, 0);
            else right.Normalize();
            Vector3D up = Vector3D.CrossProduct(right, forward);
            if (up.LengthSquared < 1e-10) up = new Vector3D(0, 1, 0);
            else up.Normalize();

            origin = new Vector3D(orthographic.Position.X, orthographic.Position.Y, orthographic.Position.Z) +
                right * (ndcX * orthographic.Width * 0.5) +
                up * (ndcY * orthographic.Width / Math.Max(width / height, 0.01) * 0.5);
            direction = forward;
        }
        else
        {
            return false;
        }

        ray = new Demo7VoxelRay(
            new NumericsVector3((float)origin.X, (float)origin.Y, (float)origin.Z),
            new NumericsVector3((float)direction.X, (float)direction.Y, (float)direction.Z));
        return true;
    }

    private void HandleDemo7BlockEdit(MouseButton button, Point viewportPoint)
    {
        if (!TryBuildDemo7Ray(viewportPoint, out Demo7VoxelRay ray))
        {
            ShowStatus("Demo 7 could not construct a camera ray.");
            return;
        }

        bool place = button == MouseButton.Right;
        byte selectedMaterial = Demo7VoxelMaterials.FromBlockId(SelectedBlock.Id);
        float reach = (float)Math.Clamp(_blockRange * 32.0, 128.0, 256.0);
        if (!_demo7World.TryApplyEdit(ray, place, selectedMaterial, reach,
            out Demo7VoxelEditResult edit))
        {
            ShowStatus(place
                ? "No empty block cell beside the targeted face. Aim at a block face."
                : "No block hit. Aim at a block to remove it.");
            return;
        }

        RequestViewportRender();
        ShowStatus(place
            ? $"Demo 7: placed {SelectedBlock.Name} at {edit.X}, {edit.Y}, {edit.Z}."
            : $"Demo 7: removed block at {edit.X}, {edit.Y}, {edit.Z}.");
    }

    private void PickDemo7Block(Point viewportPoint)
    {
        if (!TryBuildDemo7Ray(viewportPoint, out Demo7VoxelRay ray) ||
            !_demo7World.TryRaycast(ray, (float)Math.Clamp(_blockRange * 32.0, 128.0, 256.0),
                out Demo7VoxelHit hit))
            return;

        SelectBlock(Demo7VoxelMaterials.ToBlockId(hit.Material));
        ShowStatus($"Demo 7: picked block at {hit.X}, {hit.Y}, {hit.Z}.");
    }
}
