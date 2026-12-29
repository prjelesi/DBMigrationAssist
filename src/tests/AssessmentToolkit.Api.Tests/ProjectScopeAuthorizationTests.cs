using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using AssessmentToolkit.Api.Controllers;
using AssessmentToolkit.Api.Middleware;
using AssessmentToolkit.Api.Services;
using AssessmentToolkit.Core.Entities;
using AssessmentToolkit.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NPOI.XSSF.UserModel;
using Xunit;

namespace AssessmentToolkit.Api.Tests;

public sealed class ProjectScopeAuthorizationTests : IAsyncLifetime
{
    private readonly Project _project = new() { Name = "First" };
    private readonly Project _otherProject = new() { Name = "Second" };
    private readonly ProjectEnvironment _allowedEnvironment = new() { Name = "Dev" };
    private readonly ProjectEnvironment _restrictedEnvironment = new() { Name = "Production" };
    private readonly DatabaseInstance _allowedDatabase = new() { Name = "Dev database" };
    private readonly DatabaseInstance _restrictedDatabase = new() { Name = "Production database" };
    private readonly DatabaseInstance _otherDatabase = new() { Name = "Other project database" };
    private readonly QuestionnaireResponse _allowedResponse = new();
    private readonly QuestionnaireResponse _restrictedResponse = new();
    private readonly QuestionnaireResponse _projectResponse = new();
    private readonly QuestionnaireResponse _otherResponse = new();
    private readonly UploadedReport _allowedEvidence = new() { FileName = "allowed.txt" };
    private readonly UploadedReport _restrictedEvidence = new() { FileName = "restricted.txt" };
    private readonly UploadedReport _projectEvidence = new() { FileName = "project.txt" };
    private readonly UploadedReport _otherEvidence = new() { FileName = "other.txt" };
    private readonly Question _question = new() { AllowAttachments = true, Text = "Context" };
    private readonly GraphEdge _edge = new() { Notes = "Original project edge" };
    private readonly GraphEdge _otherEdge = new() { Notes = "Other project edge" };
    private readonly Guid _contributor = Guid.NewGuid();
    private readonly Guid _scopedContributor = Guid.NewGuid();
    private readonly Guid _scopedViewer = Guid.NewGuid();
    private readonly Guid _otherContributor = Guid.NewGuid();
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private DirectoryInfo _storage = null!;

    [Fact]
    public async Task Questionnaire_ReadsAreFilteredAndWritesUseTheResponseEnvironment()
    {
        var list = await SendAsync(_scopedViewer, HttpMethod.Get, $"/api/questionnaires/responses?projectId={_project.ProjectId}", HttpStatusCode.OK);
        Assert.Contains(_allowedResponse.ResponseId.ToString(), list);
        Assert.DoesNotContain(_restrictedResponse.ResponseId.ToString(), list);
        Assert.DoesNotContain(_projectResponse.ResponseId.ToString(), list);

        var allowed = $"/api/questionnaires/responses/{_allowedResponse.ResponseId}";
        var restricted = $"/api/questionnaires/responses/{_restrictedResponse.ResponseId}";
        var other = $"/api/questionnaires/responses/{_otherResponse.ResponseId}";
        await SendAsync(_scopedViewer, HttpMethod.Get, allowed, HttpStatusCode.OK);
        await SendAsync(_scopedViewer, HttpMethod.Get, $"{allowed}/attachments", HttpStatusCode.OK);
        await SendAsync(_scopedViewer, HttpMethod.Get, restricted, HttpStatusCode.Forbidden);
        await SendAsync(_contributor, HttpMethod.Get, $"{other}/attachments", HttpStatusCode.Forbidden);
        await SendAsync(_scopedViewer, HttpMethod.Put, $"{allowed}/answers", HttpStatusCode.Forbidden, Answers());
        await SendAsync(_scopedContributor, HttpMethod.Put, $"{allowed}/answers", HttpStatusCode.OK, Answers());
        await SendAsync(_scopedContributor, HttpMethod.Post, $"{restricted}/submit", HttpStatusCode.Forbidden);
        await SendAsync(_scopedContributor, HttpMethod.Post, $"{allowed}/submit", HttpStatusCode.OK);

        var start = "/api/questionnaires/responses";
        await SendAsync(_scopedContributor, HttpMethod.Post, start, HttpStatusCode.OK,
            JsonContent.Create(new StartResponseRequest(_project.ProjectId, _allowedDatabase.DatabaseId, _allowedResponse.TemplateId, null)));
        await SendAsync(_scopedContributor, HttpMethod.Post, start, HttpStatusCode.Forbidden,
            JsonContent.Create(new StartResponseRequest(_project.ProjectId, null, _allowedResponse.TemplateId, null)));

        await using var scope = _app.Services.CreateAsyncScope();
        var audit = await scope.ServiceProvider.GetRequiredService<AssessmentDbContext>().AuditEvents
            .SingleAsync(a => a.Method == "PUT");
        Assert.Equal(_project.ProjectId, audit.ProjectId);
        Assert.Equal(_allowedEnvironment.EnvironmentId, audit.EnvironmentId);
    }

    [Fact]
    public async Task Evidence_UsesPersistedScopeForReadsAndWrites_AndInheritsAttachmentScope()
    {
        var list = await SendAsync(_scopedViewer, HttpMethod.Get, $"/api/evidence?projectId={_project.ProjectId}", HttpStatusCode.OK);
        Assert.Contains(_allowedEvidence.ReportId.ToString(), list);
        Assert.DoesNotContain(_restrictedEvidence.ReportId.ToString(), list);
        Assert.DoesNotContain(_projectEvidence.ReportId.ToString(), list);

        await SendAsync(_scopedViewer, HttpMethod.Get, $"/api/evidence/{_allowedEvidence.ReportId}/download", HttpStatusCode.OK);
        await SendAsync(_scopedViewer, HttpMethod.Delete, $"/api/evidence/{_allowedEvidence.ReportId}", HttpStatusCode.Forbidden);
        await SendAsync(_scopedContributor, HttpMethod.Post, $"/api/evidence/{_restrictedEvidence.ReportId}/reparse", HttpStatusCode.Forbidden);
        await SendAsync(_contributor, HttpMethod.Get, $"/api/evidence/{_otherEvidence.ReportId}?projectId={_project.ProjectId}", HttpStatusCode.Forbidden);

        var upload = "/api/evidence/upload";
        await SendAsync(_scopedViewer, HttpMethod.Post, upload, HttpStatusCode.Forbidden,
            EvidenceForm(_project, _allowedDatabase));
        await SendAsync(_scopedContributor, HttpMethod.Post, upload, HttpStatusCode.Forbidden,
            EvidenceForm(_project, _restrictedDatabase));
        await SendAsync(_contributor, HttpMethod.Post, upload, HttpStatusCode.BadRequest,
            EvidenceForm(_project, _allowedDatabase, _restrictedResponse));
        var uploaded = await SendAsync(_scopedContributor, HttpMethod.Post, upload, HttpStatusCode.Created,
            EvidenceForm(_project, null, _allowedResponse));
        Assert.Contains(_allowedDatabase.DatabaseId.ToString(), uploaded);
        await SendAsync(_scopedContributor, HttpMethod.Delete, $"/api/evidence/{_allowedEvidence.ReportId}", HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Graph_BatchAndDeleteCannotChangeAnotherProjectsEdges()
    {
        var graph = "/api/graph/edges";
        await SendAsync(_scopedViewer, HttpMethod.Get, $"{graph}?projectId={_project.ProjectId}", HttpStatusCode.Forbidden);
        await SendAsync(_contributor, HttpMethod.Get, $"{graph}?projectId={_project.ProjectId}", HttpStatusCode.OK);
        await SendAsync(_contributor, HttpMethod.Delete, $"{graph}/{_otherEdge.EdgeId}", HttpStatusCode.Forbidden);
        await SendAsync(_contributor, HttpMethod.Post, $"{graph}/batch", HttpStatusCode.BadRequest,
            JsonContent.Create(new BatchSaveRequest(_project.ProjectId, [EdgeInput(_otherEdge.EdgeId, _allowedDatabase)])));
        await SendAsync(_contributor, HttpMethod.Post, $"{graph}/batch", HttpStatusCode.BadRequest,
            JsonContent.Create(new BatchSaveRequest(_project.ProjectId, [EdgeInput(Guid.NewGuid(), _otherDatabase)])));

        var own = await SendAsync(_contributor, HttpMethod.Get, $"{graph}?projectId={_project.ProjectId}", HttpStatusCode.OK);
        var other = await SendAsync(_otherContributor, HttpMethod.Get, $"{graph}?projectId={_otherProject.ProjectId}", HttpStatusCode.OK);
        Assert.Contains(_edge.Notes!, own);
        Assert.Contains(_otherEdge.Notes!, other);
        await SendAsync(_contributor, HttpMethod.Post, $"{graph}/batch", HttpStatusCode.OK,
            JsonContent.Create(new BatchSaveRequest(_project.ProjectId, [EdgeInput(_edge.EdgeId, _allowedDatabase)])));
        await SendAsync(_contributor, HttpMethod.Delete, $"{graph}/{_edge.EdgeId}", HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task InventoryImport_RequiresProjectWideWriteAccessForTheFormProject()
    {
        var import = "/api/databases/import";
        await SendAsync(_contributor, HttpMethod.Post, $"{import}?projectId={_project.ProjectId}", HttpStatusCode.Forbidden, InventoryForm(_otherProject));
        await SendAsync(_scopedContributor, HttpMethod.Post, import, HttpStatusCode.Forbidden, InventoryForm(_project));
        await SendAsync(_contributor, HttpMethod.Post, import, HttpStatusCode.OK, InventoryForm(_project));

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AssessmentDbContext>();
        var database = await db.Databases.SingleAsync(d => d.Name == "Imported database");
        Assert.Equal(_project.ProjectId, database.ProjectId);
        Assert.Equal(_allowedEnvironment.EnvironmentId, database.EnvironmentId);
        Assert.Equal(_project.ProjectId, (await db.AuditEvents.SingleAsync()).ProjectId);
    }

    public async Task InitializeAsync()
    {
        _storage = Directory.CreateTempSubdirectory("project-scope-test-");
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Evidence:StorageRoot"] = _storage.FullName;
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", null);
        builder.Services.AddAuthorization(options => options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser().Build());
        builder.Services.AddControllers().AddApplicationPart(typeof(EvidenceController).Assembly);
        builder.Services.AddDbContext<AssessmentDbContext>(options => options.UseInMemoryDatabase(_storage.Name)
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        builder.Services.AddScoped<ProjectAccessService>();
        builder.Services.AddSingleton<IQuestionnaireTemplateLoader, QuestionnaireTemplateLoader>();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddSingleton<IAiAdapterService, AiAdapterService>();
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseMiddleware<GovernanceMiddleware>();
        _app.MapControllers();
        await SeedAsync();
        await _app.StartAsync();
        _client = new HttpClient
        {
            BaseAddress = new Uri(_app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single())
        };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        _storage?.Delete(recursive: true);
    }

    private async Task SeedAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AssessmentDbContext>();
        _project.Customer = _otherProject.Customer = new Customer { Name = "Customer" };
        _allowedEnvironment.Project = _restrictedEnvironment.Project = _project;
        _allowedDatabase.Project = _restrictedDatabase.Project = _project;
        _allowedDatabase.Environment = _allowedEnvironment;
        _restrictedDatabase.Environment = _restrictedEnvironment;
        _otherDatabase.Project = _otherProject;
        var template = new QuestionnaireTemplate { Name = "Baseline" };
        _question.Section = new QuestionnaireSection { Template = template };
        _allowedResponse.Project = _restrictedResponse.Project = _projectResponse.Project = _project;
        _otherResponse.Project = _otherProject;
        _allowedResponse.Database = _allowedDatabase;
        _restrictedResponse.Database = _restrictedDatabase;
        _otherResponse.Database = _otherDatabase;
        _allowedResponse.Template = _restrictedResponse.Template = _projectResponse.Template = _otherResponse.Template = template;
        _allowedEvidence.Project = _restrictedEvidence.Project = _projectEvidence.Project = _project;
        _otherEvidence.Project = _otherProject;
        _allowedEvidence.QuestionnaireResponse = _allowedResponse;
        _allowedEvidence.Question = _question;
        _restrictedEvidence.Database = _restrictedDatabase;
        _otherEvidence.Database = _otherDatabase;
        _allowedEvidence.StoragePath = Path.Combine(_storage.FullName, "allowed.txt");
        await File.WriteAllTextAsync(_allowedEvidence.StoragePath, "sample");
        _edge.Project = _project;
        _edge.SourceDatabase = _edge.TargetDatabase = _allowedDatabase;
        _otherEdge.Project = _otherProject;
        _otherEdge.SourceDatabase = _otherEdge.TargetDatabase = _otherDatabase;
        db.AddRange(_question, _allowedResponse, _restrictedResponse, _projectResponse, _otherResponse,
            _allowedEvidence, _restrictedEvidence, _projectEvidence, _otherEvidence, _edge, _otherEdge,
            Membership(_contributor, _project, null, "Contributor"),
            Membership(_scopedContributor, _project, _allowedEnvironment, "Contributor"),
            Membership(_scopedViewer, _project, _allowedEnvironment, "Viewer"),
            Membership(_otherContributor, _otherProject, null, "Contributor"));
        await db.SaveChangesAsync();
    }

    private async Task<string> SendAsync(Guid user, HttpMethod method, string path, HttpStatusCode expected, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("X-Test-User", user.ToString());
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: expected {expected}, got {response.StatusCode}. {body}");
        return body;
    }

    private JsonContent Answers() => JsonContent.Create(new SaveAnswersRequest([new AnswerInput(_question.QuestionId, "answer")]));

    private MultipartFormDataContent EvidenceForm(Project project, DatabaseInstance? database, QuestionnaireResponse? response = null)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(project.ProjectId.ToString()), "projectId" },
            { new StringContent("test"), "uploadedBy" },
            { new StringContent("sample"), "file", "sample.txt" }
        };
        if (database is not null) form.Add(new StringContent(database.DatabaseId.ToString()), "databaseId");
        if (response is not null)
        {
            form.Add(new StringContent(response.ResponseId.ToString()), "questionnaireResponseId");
            form.Add(new StringContent(_question.QuestionId.ToString()), "questionId");
        }
        return form;
    }

    private static MultipartFormDataContent InventoryForm(Project project)
    {
        using var workbook = new XSSFWorkbook();
        using var stream = new MemoryStream();
        var sheet = workbook.CreateSheet("Databases");
        WriteRow(0, ["Name", "Engine", "Version", "HostName", "Port", "Criticality", "OwnerName", "Environment"]);
        WriteRow(1, ["Imported database", "PostgreSQL", "", "localhost", "5432", "", "", "Dev"]);
        workbook.Write(stream, leaveOpen: true);
        return new MultipartFormDataContent
        {
            { new StringContent(project.ProjectId.ToString()), "projectId" },
            { new ByteArrayContent(stream.ToArray()), "file", "inventory.xlsx" }
        };

        void WriteRow(int index, string[] values)
        {
            var row = sheet.CreateRow(index);
            for (var i = 0; i < values.Length; i++) row.CreateCell(i).SetCellValue(values[i]);
        }
    }

    private static EdgeDto EdgeInput(Guid id, DatabaseInstance database) =>
        new(id, database.DatabaseId, database.DatabaseId, null, null, null, null, "New notes");

    private static ProjectMembership Membership(Guid user, Project project, ProjectEnvironment? environment, string role) =>
        new() { UserId = user, Project = project, Environment = environment, Role = role };

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Guid.TryParse(Request.Headers["X-Test-User"], out var user)
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(
                    new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }
}
