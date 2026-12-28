namespace VoxelForge.Native;

internal readonly record struct FeatureIssue(
    DateTime TimestampUtc,
    string Feature,
    string Operation,
    string Message,
    string? RelatedFeature,
    string? Detail);

internal static class FeatureIssueTracker
{
    private const int Capacity = 100;
    private static readonly object Sync = new();
    private static readonly FeatureIssue[] Issues = new FeatureIssue[Capacity];
    private static int _next;
    private static int _count;

    public static void Record(
        string feature, string operation, string message,
        string? relatedFeature = null, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(feature) ||
            string.IsNullOrWhiteSpace(operation) ||
            string.IsNullOrWhiteSpace(message))
            return;

        var issue = new FeatureIssue(DateTime.UtcNow, feature, operation, message, relatedFeature, detail);
        lock (Sync)
        {
            Issues[_next] = issue;
            _next = (_next + 1) % Capacity;
            _count = Math.Min(Capacity, _count + 1);
        }
    }

    public static FeatureIssue[] GetRecent(int maximumCount = 20)
    {
        if (maximumCount <= 0) return [];
        lock (Sync)
        {
            int take = Math.Min(Math.Min(maximumCount, Capacity), _count);
            var result = new FeatureIssue[take];
            int first = (_next - take + Capacity) % Capacity;
            int firstPart = Math.Min(take, Capacity - first);
            Array.Copy(Issues, first, result, 0, firstPart);
            if (firstPart < take)
                Array.Copy(Issues, 0, result, firstPart, take - firstPart);
            return result;
        }
    }

    public static void Clear()
    {
        lock (Sync)
        {
            Array.Clear(Issues, 0, Issues.Length);
            _next = 0;
            _count = 0;
        }
    }
}
