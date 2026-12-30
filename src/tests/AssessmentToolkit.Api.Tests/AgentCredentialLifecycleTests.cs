using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AssessmentToolkit.Api.Controllers;
using AssessmentToolkit.Data;
using AssessmentToolkit.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace AssessmentToolkit.Api.Tests;

public sealed class AgentCredentialLifecycleTests
{
    private const string PreviousMigration = "20260907140902_AddAgentReplayProtection";
    private const string CredentialMigration = "20261229132054_AddProtectedAgentPsk";
    private const string PostgresVariable = "ASSESSMENT_AGENT_TEST_POSTGRES";

    [Fact]
    public void UpgradeScriptAddsProtectedAgentCredential()
    {
        using var db = CreateDb("Host=localhost;Database=script_only;Username=test");
        var sql = db.GetService<IMigrator>().GenerateScript(PreviousMigration);

        Assert.Contains("""ALTER TABLE assessment.agent ADD "PskProtected" text""", sql);
    }

    [DisposablePostgresFact]
    public async Task RegisteredAgentSurvivesUpgradeRestartAndRotation()
    {
        var connection = Environment.GetEnvironmentVariable(PostgresVariable)!;
        await using var db = CreateDb(connection);
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
        await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);

        var keyRing = Directory.CreateTempSubdirectory("assessment-agent-keys-");
        try
        {
            using var port = new TcpListener(IPAddress.Loopback, 0);
            port.Start();
            var url = new Uri($"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}");
            port.Stop();
            using var portal = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(5) };
            using var agent = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(5) };
            var password = PskAuthenticator.GeneratePsk();
            Guid agentId;
            string originalPsk;
            string replacementPsk;

            await using (await StartApiAsync(url, connection, keyRing.FullName, password, portal))
            {
                Assert.Contains(CredentialMigration, await db.Database.GetAppliedMigrationsAsync());
                var customer = await PostAsync(portal, "/api/customers", new { name = "Credential lifecycle" });
                var project = await PostAsync(portal, "/api/projects", new
                {
                    customerId = customer.GetProperty("customerId").GetGuid(),
                    name = "Credential lifecycle",
                    deploymentMode = "Standalone",
                    createdBy = "integration-test"
                });
                var registration = await PostAsync(portal, "/api/agents", new
                {
                    projectId = project.GetProperty("projectId").GetGuid(),
                    name = "Customer-hosted agent",
                    allowedPlugins = new[] { "oracle", "postgresql" },
                    pskMode = "SystemGenerated",
                    createdBy = "integration-test"
                });
                agentId = registration.GetProperty("agentId").GetGuid();
                originalPsk = registration.GetProperty("bootstrapPackage").GetProperty("psk").GetString()!;
                var storedPsk = await db.Agents.Where(a => a.AgentId == agentId).Select(a => a.PskProtected).SingleAsync();
                Assert.False(string.IsNullOrWhiteSpace(storedPsk));
                Assert.NotEqual(originalPsk, storedPsk);
                var listed = (await portal.GetFromJsonAsync<JsonElement>("/api/agents")).EnumerateArray().Single();
                Assert.False(listed.TryGetProperty("pskProtected", out _));
                Assert.False(listed.TryGetProperty("pskHash", out _));
                Assert.Equal(HttpStatusCode.OK, await HeartbeatAsync(agent, agentId, originalPsk));
            }

            await using (await StartApiAsync(url, connection, keyRing.FullName, password, portal))
            {
                Assert.Equal(HttpStatusCode.OK, await HeartbeatAsync(agent, agentId, originalPsk));
                using var unauthorized = await agent.PostAsync($"/api/agents/{agentId}/rotate", null);
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
                var rotation = await PostAsync(portal, $"/api/agents/{agentId}/rotate");
                replacementPsk = rotation.GetProperty("psk").GetString()!;
                Assert.NotEqual(originalPsk, replacementPsk);
                Assert.Equal(HttpStatusCode.Unauthorized, await HeartbeatAsync(agent, agentId, originalPsk));
            }

            await using (await StartApiAsync(url, connection, keyRing.FullName, password, portal))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, await HeartbeatAsync(agent, agentId, originalPsk));
                Assert.Equal(HttpStatusCode.OK, await HeartbeatAsync(agent, agentId, replacementPsk));
            }
        }
        finally
        {
            keyRing.Delete(recursive: true);
        }
    }

    private static AssessmentDbContext CreateDb(string connection) =>
        new(new DbContextOptionsBuilder<AssessmentDbContext>().UseNpgsql(connection).Options);

    private static async Task<ApiProcess> StartApiAsync(
        Uri url, string connection, string keyRing, string password, HttpClient portal)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(AgentsController).Assembly.Location);
        start.WorkingDirectory = AppContext.BaseDirectory;
        start.Environment["ASPNETCORE_URLS"] = url.GetLeftPart(UriPartial.Authority);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["ConnectionStrings__Postgres"] = connection;
        start.Environment["DataProtection__KeysPath"] = keyRing;
        start.Environment["LocalAgent__BootstrapPath"] = "";
        start.Environment["AppAdmin__Email"] = "credential-lifecycle@example.test";
        start.Environment["AppAdmin__Password"] = password;
        var process = Process.Start(start) ?? throw new InvalidOperationException("API process did not start.");
        var api = new ApiProcess(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            using var readiness = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"API exited with code {process.ExitCode}.");
                try
                {
                    using var health = await portal.GetAsync("/health", readiness.Token);
                    if (health.IsSuccessStatusCode)
                        break;
                }
                catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConnectionError)
                {
                    // The HTTP listener may not be bound yet.
                }
                await Task.Delay(200, readiness.Token);
            }

            await PostAsync(portal, "/api/auth/login", new { email = "credential-lifecycle@example.test", password });
            return api;
        }
        catch (Exception exception)
        {
            await api.DisposeAsync();
            throw new InvalidOperationException($"API startup failed.\n{await stdout}\n{await stderr}", exception);
        }
    }

    private sealed class ApiProcess(Process process) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using (process)
            {
                if (!process.HasExited)
                    process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object? body = null)
    {
        var token = await client.GetFromJsonAsync<JsonElement>("/api/auth/antiforgery");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-CSRF-TOKEN", token.GetProperty("token").GetString());
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        return content.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(content);
    }

    private static async Task<HttpStatusCode> HeartbeatAsync(HttpClient client, Guid agentId, string psk)
    {
        var path = $"/api/agent/{agentId}/heartbeat";
        var timestamp = DateTimeOffset.UtcNow.ToString("O");
        var nonce = Guid.NewGuid().ToString("D");
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("X-Agent-Id", agentId.ToString());
        request.Headers.Add("X-Agent-Timestamp", timestamp);
        request.Headers.Add("X-Agent-Nonce", nonce);
        request.Headers.Add("X-Agent-Signature",
            PskAuthenticator.ComputeSignature(psk, "POST", path, timestamp, nonce, PskAuthenticator.ComputeBodyHash([])));
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private sealed class DisposablePostgresFactAttribute : FactAttribute
    {
        public DisposablePostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PostgresVariable)))
                Skip = $"Set {PostgresVariable} to an empty, disposable PostgreSQL database.";
        }
    }
}
