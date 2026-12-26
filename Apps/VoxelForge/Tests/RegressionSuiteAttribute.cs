using System.Reflection;

namespace VoxelForge.Native;

/// <summary>
/// Marks a static diagnostics class whose parameterless RunAll method runs with the
/// standalone suite, so adding a suite does not require editing Program.cs.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class RegressionSuiteAttribute : Attribute
{
    public static void RunDiscovered()
    {
        foreach (Type suite in typeof(RegressionSuiteAttribute).Assembly.GetTypes()
            .Where(type => type.GetCustomAttribute<RegressionSuiteAttribute>() is not null)
            .OrderBy(type => type.Name, StringComparer.Ordinal))
        {
            MethodInfo run = suite.GetMethod("RunAll", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"{suite.Name} has no RunAll method.");
            try { run.Invoke(null, null); }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                throw new InvalidOperationException($"{suite.Name} failed.", exception.InnerException);
            }
            Console.WriteLine($"PASS: {suite.Name}");
        }
    }
}
