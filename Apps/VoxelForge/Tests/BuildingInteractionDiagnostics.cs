namespace VoxelForge.Native;

internal static class BuildingInteractionDiagnostics
{
    public static void RunAll()
    {
        if (BuildInteractionRules.ShouldUseConnectedBlockAction(true, false, true, false))
            throw new InvalidOperationException("Connected-block editing must not intercept the empty floor.");

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(true, false, false, false))
            throw new InvalidOperationException("Connected-block editing must not intercept an unoccupied cell.");

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(true, true, false, true))
            throw new InvalidOperationException("Connected-block editing must not override small-block editing.");

        if (!BuildInteractionRules.ShouldUseConnectedBlockAction(true, false, false, true))
            throw new InvalidOperationException("An occupied full-size voxel should activate connected-block editing.");

        if (BuildInteractionRules.ShouldUseConnectedBlockAction(false, false, false, true))
            throw new InvalidOperationException("Connected-block editing must remain disabled when the tool is off.");
    }
}
