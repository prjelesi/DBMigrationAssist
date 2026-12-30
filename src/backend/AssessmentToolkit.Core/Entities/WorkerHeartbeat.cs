namespace AssessmentToolkit.Core.Entities;

public sealed class WorkerHeartbeat
{
    public const int SharedId = 1;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Freshness = TimeSpan.FromMinutes(2);

    public int Id { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
}
