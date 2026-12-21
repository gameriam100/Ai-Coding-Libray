using System.Windows;

namespace VoxelForge.Native;

public partial class MainWindow
{
    private void AttributePickBlocks_Click(object sender, RoutedEventArgs e)
    {
        _attributePickMode = !_attributePickMode;
        UpdateAttributesPanel();
        ShowStatus(_attributePickMode
            ? "Block attribute selection active. Click blocks; Shift-click to add or remove."
            : "Block attribute selection paused.");
        OpenGlViewport.Focus();
    }

    private void ClearAttributeSelection_Click(object sender, RoutedEventArgs e)
    {
        _attributeSelectedBlocks.Clear();
        UpdateAttributesPanel();
        UpdateSelectionVisual();
    }

    private void AttributeLightRange_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AttributeLightRangeValue is not null)
            AttributeLightRangeValue.Text = $"{(int)Math.Round(AttributeLightRangeSlider.Value)} blocks";
    }

    private void ApplyBlockAttributes_Click(object sender, RoutedEventArgs e)
    {
        _attributeSelectedBlocks.RemoveWhere(cell => !_voxels.ContainsKey(cell));
        Cell[] selected = _attributeSelectedBlocks.ToArray();
        if (selected.Length == 0)
        {
            ShowStatus("Select one or more blocks first.");
            UpdateAttributesPanel();
            return;
        }

        bool enableLight = AttributeLightCheckBox.IsChecked == true;
        int range = Math.Clamp((int)Math.Round(AttributeLightRangeSlider.Value), 1, 16);
        foreach (Cell cell in selected)
        {
            if (enableLight)
                _blockAttributes[cell] = new BlockAttributeState(true, range);
            else
                _blockAttributes.Remove(cell);
        }

        RefreshChunksForCells(selected, immediateBuild: true, chunkPadding: 1);
        ScheduleAutosave();
        UpdateAttributesPanel();
        ShowStatus(enableLight
            ? $"Applied Light ({range}-block range) to {selected.Length:N0} block(s)."
            : $"Removed Light from {selected.Length:N0} block(s).");
    }

    private void UpdateAttributesPanel()
    {
        if (AttributeSelectionSummary is null || AttributeLightCheckBox is null ||
            AttributeLightRangeSlider is null || AttributePickBlocksButton is null)
            return;

        _attributeSelectedBlocks.RemoveWhere(cell => !_voxels.ContainsKey(cell));
        Cell[] selected = _attributeSelectedBlocks.ToArray();
        _updatingAttributesUi = true;
        try
        {
            AttributePickBlocksButton.Content = _attributePickMode ? "Stop selecting blocks" : "Select blocks in viewport";
            AttributeSelectionSummary.Text = selected.Length switch
            {
                0 => "No blocks selected",
                1 => $"Selected block: {selected[0].X}, {selected[0].Y}, {selected[0].Z}",
                _ => $"{selected.Length:N0} blocks selected"
            };
            bool hasSelection = selected.Length > 0;
            AttributeLightCheckBox.IsEnabled = hasSelection;
            AttributeLightRangeSlider.IsEnabled = hasSelection;
            ApplyBlockAttributesButton.IsEnabled = hasSelection;
            bool allHaveLight = hasSelection &&
                selected.All(cell => _blockAttributes.TryGetValue(cell, out BlockAttributeState state) && state.LightEnabled);
            AttributeLightCheckBox.IsChecked = allHaveLight;
            if (allHaveLight)
            {
                int averageRange = (int)Math.Round(selected.Average(cell => _blockAttributes[cell].LightRange));
                AttributeLightRangeSlider.Value = Math.Clamp(averageRange, 1, 16);
            }
            AttributeLightRangeValue.Text = $"{(int)Math.Round(AttributeLightRangeSlider.Value)} blocks";
        }
        finally
        {
            _updatingAttributesUi = false;
        }
    }

    private BlockLightSource[] CaptureBlockLightSourcesForChunk(RenderChunkKey key)
    {
        const int maximumLightRange = 16;
        int minX = key.X * RenderChunkSize - maximumLightRange;
        int minY = key.Y * RenderChunkSize - maximumLightRange;
        int minZ = key.Z * RenderChunkSize - maximumLightRange;
        int maxX = (key.X + 1) * RenderChunkSize - 1 + maximumLightRange;
        int maxY = (key.Y + 1) * RenderChunkSize - 1 + maximumLightRange;
        int maxZ = (key.Z + 1) * RenderChunkSize - 1 + maximumLightRange;
        var sources = new List<BlockLightSource>();
        foreach (var pair in _blockAttributes)
        {
            if (!pair.Value.LightEnabled || pair.Key.X < minX || pair.Key.X > maxX ||
                pair.Key.Y < minY || pair.Key.Y > maxY || pair.Key.Z < minZ || pair.Key.Z > maxZ)
                continue;
            if (_voxels.ContainsKey(pair.Key))
                sources.Add(new BlockLightSource(pair.Key, Math.Clamp(pair.Value.LightRange, 1, maximumLightRange)));
        }
        return sources.ToArray();
    }

    private static byte ComputeBlockLightBucket(Cell cell, BlockLightSource[] sources)
    {
        float best = 0f;
        foreach (BlockLightSource source in sources)
        {
            float dx = cell.X - source.Cell.X;
            float dy = cell.Y - source.Cell.Y;
            float dz = cell.Z - source.Cell.Z;
            float distanceSquared = dx * dx + dy * dy + dz * dz;
            float radius = Math.Clamp(source.Range, 1, 16) + 1f;
            if (distanceSquared >= radius * radius) continue;
            float intensity = 1f - MathF.Sqrt(distanceSquared) / radius;
            if (intensity > best) best = intensity;
            if (best >= 0.999f) break;
        }
        return (byte)Math.Clamp((int)MathF.Round(best * 255f), 0, 255);
    }

    private static byte[] BuildAmbientLightMap(
        byte[] occupancy, SkylightHeightSnapshot skylight, int originY, CancellationToken token)
    {
        const int width = 18;
        const int height = 18;
        const int depth = 18;
        const int volume = width * height * depth;
        var levels = new byte[volume];
        var queue = new int[volume];
        int head = 0, tail = 0;

        // Seed only boundary air that is actually above the terrain surface.
        // Underground tunnels remain dark unless they connect to a real opening.
        for (int z = 0; z < depth; z++)
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int index = x + width * (y + height * z);
            if (occupancy[index] != 0) continue;
            int worldY = originY + y - 1;
            if (worldY < 0) continue;
            int surfaceHeight = skylight.GetSurfaceHeight(skylight.MinX + x, skylight.MinZ + z);
            // Every air cell above its own column's highest block is directly
            // skylit. This keeps exposed side walls and top faces bright even
            // when their chunk boundary is many blocks away.
            if (surfaceHeight >= 0 && worldY <= surfaceHeight) continue;
            levels[index] = 7;
            queue[tail++] = index;
        }

        // Propagate seven attenuation steps through air. Cave entrances fade
        // inward; sealed rooms receive no connected-air light.
        while (head < tail)
        {
            if ((head & 255) == 0) token.ThrowIfCancellationRequested();
            int index = queue[head++];
            byte nextLevel = (byte)(levels[index] - 1);
            if (nextLevel == 0) continue;
            int x = index % width;
            int yz = index / width;
            int y = yz % height;
            int z = yz / height;
            TryVisit(x - 1, y, z);
            TryVisit(x + 1, y, z);
            TryVisit(x, y - 1, z);
            TryVisit(x, y + 1, z);
            TryVisit(x, y, z - 1);
            TryVisit(x, y, z + 1);

            void TryVisit(int nx, int ny, int nz)
            {
                if ((uint)nx >= width || (uint)ny >= height || (uint)nz >= depth) return;
                int nextIndex = nx + width * (ny + height * nz);
                if (occupancy[nextIndex] != 0 || levels[nextIndex] != 0) return;
                levels[nextIndex] = nextLevel;
                queue[tail++] = nextIndex;
            }
        }

        return levels;
    }

    private static int GetFaceAmbientLightLevel(byte[] levels, int x, int y, int z, int face)
    {
        int lx = x + 1, ly = y + 1, lz = z + 1;
        switch (face)
        {
            case 0: ly++; break;
            case 1: ly--; break;
            case 2: lx++; break;
            case 3: lx--; break;
            case 4: lz++; break;
            default: lz--; break;
        }
        return levels[lx + 18 * (ly + 18 * lz)];
    }
}
