using AssessmentToolkit.Core.Entities;
using AssessmentToolkit.Data;
using Microsoft.EntityFrameworkCore;

namespace AssessmentToolkit.Worker;

/// <summary>
/// Publishes worker liveness through PostgreSQL and logs pending work every five minutes.
/// </summary>
public sealed class WorkerStatusReporter(
    IDbContextFactory<AssessmentDbContext> dbFactory,
    ILogger<WorkerStatusReporter> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("AssessmentToolkit.Worker started.");
        var nextSummary = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO core.worker_heartbeat ("Id", "LastSeenAt")
                    VALUES ({WorkerHeartbeat.SharedId}, clock_timestamp())
                    ON CONFLICT ("Id") DO UPDATE SET "LastSeenAt" = clock_timestamp()
                    """, stoppingToken);

                if (DateTimeOffset.UtcNow >= nextSummary)
                {
                    var pendingJobs  = await db.Jobs.CountAsync(j => j.Status == Core.Enums.JobStatus.Pending, stoppingToken);
                    var runningJobs  = await db.Jobs.CountAsync(j => j.Status == Core.Enums.JobStatus.Running || j.Status == Core.Enums.JobStatus.Assigned, stoppingToken);
                    var activeAgents = await db.Agents.CountAsync(a => a.Status == Core.Enums.AgentStatus.Active, stoppingToken);

                    log.LogInformation(
                        "[Status] Agents active: {Active} | Jobs pending: {Pending} | Jobs in-progress: {Running}",
                        activeAgents, pendingJobs, runningJobs);
                    nextSummary = DateTimeOffset.UtcNow.AddMinutes(5);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Could not publish worker heartbeat or read the database status summary.");
            }

            await Task.Delay(WorkerHeartbeat.Interval, stoppingToken);
        }
    }
}
