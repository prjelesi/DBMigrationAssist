using System.Text.Json;
using AssessmentToolkit.Api.Controllers;
using AssessmentToolkit.Api.Services;
using AssessmentToolkit.Core.Entities;
using AssessmentToolkit.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AssessmentToolkit.Api.Tests;

public sealed class WorkerStatusTests
{
    [Theory]
    [InlineData(null, "Unknown")]
    [InlineData(0, "Healthy")]
    [InlineData(5, "Offline")]
    public async Task StatusReportsHeartbeatFreshness(int? ageMinutes, string expectedStatus)
    {
        await using var db = new AssessmentDbContext(new DbContextOptionsBuilder<AssessmentDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        if (ageMinutes is int age)
        {
            db.WorkerHeartbeats.Add(new WorkerHeartbeat
            {
                Id = WorkerHeartbeat.SharedId,
                LastSeenAt = DateTimeOffset.UtcNow.AddMinutes(-age)
            });
            await db.SaveChangesAsync();
        }

        var worker = await ReadWorkerStatusAsync(db);

        Assert.Equal(expectedStatus, worker.GetProperty("status").GetString());
    }

    [Fact]
    public async Task StatusReportsUnknownWhenHeartbeatCannotBeRead()
    {
        await using var db = new AssessmentDbContext(new DbContextOptionsBuilder<AssessmentDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE worker_heartbeat");

        var worker = await ReadWorkerStatusAsync(db);

        Assert.Equal("Unknown", worker.GetProperty("status").GetString());
        Assert.Contains("Could not read", worker.GetProperty("detail").GetString());
    }

    private static async Task<JsonElement> ReadWorkerStatusAsync(AssessmentDbContext db)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var ai = new AiAdapterService(new ConfigurationBuilder().Build(), NullLogger<AiAdapterService>.Instance,
            new EphemeralDataProtectionProvider());
        var controller = new SystemController(db, ai, services, NullLogger<SystemController>.Instance);
        var result = Assert.IsType<OkObjectResult>(await controller.Status(CancellationToken.None));
        return JsonSerializer.SerializeToElement(result.Value).GetProperty("components").EnumerateArray()
            .Single(component => component.GetProperty("name").GetString() == "Worker");
    }
}
