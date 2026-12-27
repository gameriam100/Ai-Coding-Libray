namespace VoxelForge.Native;

/// <summary>Lights set on their own are their own undo step (Attributes).</summary>
[RegressionSuite]
internal static class LightUndoDiagnostics
{
    public static void RunAll()
    {
        var lights = new JournaledDictionary<Cell, int>();
        var history = new BoundedEditHistory<EditStep>();
        void Attach(EditStep? step) => lights.Changing = step is null ? null : (cell, old) =>
            step.RecordLight(cell, old is { } range ? new LightValue(true, range) : null);
        int started = 0;
        void Begin()
        {
            var step = new EditStep();
            Attach(step);
            history.PushUndo(step);
            started++;
        }

        // A block edit: its step stays the journal afterwards.
        Begin();
        Cell[] lamps = [new(1, 0, 0), new(2, 0, 0)];
        history.TryPeekUndo(out EditStep blockStep);

        lights.SetAll(lamps, 7, Begin);
        Require(started == 2 && lights.Count == 2, "Lights get a step of their own.");
        Require(blockStep.Lights.Count == 0, "The block step knows nothing of the lights.");
        history.TryPeekUndo(out EditStep lightStep);
        Require(lightStep.Lights.Count == 2 && lightStep.Lights.Values.All(v => v is null), "It keeps what was before.");

        lights.SetAll(lamps, 7, Begin);
        Require(started == 2, "Nothing differs: no step.");
        lights.SetAll([new(1, 0, 0)], 9, Begin);
        Require(started == 3 && lights[new(1, 0, 0)] == 9 && lights[new(2, 0, 0)] == 7, "One range changed.");
        history.TryPeekUndo(out EditStep rangeStep);
        Require(rangeStep.Lights.Count == 1 && rangeStep.Lights[new(1, 0, 0)] == new LightValue(true, 7), "Old range.");

        lights.SetAll(lamps, null, Begin);
        Require(started == 4 && lights.Count == 0, "Switched off, as one step.");
        lights.SetAll(lamps, null, Begin);
        Require(started == 4, "Already off: no step.");

        Console.WriteLine("PASS: lights set on their own are one undo step, only when they change.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
