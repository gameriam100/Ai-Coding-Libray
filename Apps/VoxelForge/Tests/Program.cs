namespace VoxelForge.Native;

internal static class Program
{
    private static int Main()
    {
        try
        {
            foreach (RleStorageDiagnosticResult result in RleVoxelStorageDiagnostics.RunAll(CancellationToken.None))
            {
                Console.WriteLine($"{result.Name}");
                Console.WriteLine($"  Average: {result.AverageMilliseconds:0.00} ms");
                Console.WriteLine($"  Allocated: {result.AverageAllocatedBytes:N0} bytes");
                Console.WriteLine($"  Output: {result.OutputCount:N0} {result.OutputLabel}");
                Console.WriteLine($"  Iterations: {result.Iterations:N0}");
            }

            Console.WriteLine("PASS: all RLE storage regression checks completed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("FAIL: " + exception);
            return 1;
        }
    }
}
