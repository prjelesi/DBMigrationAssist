using System.Security.Cryptography;
using AssessmentToolkit.Api.Middleware;
using AssessmentToolkit.Api.Services;
using AssessmentToolkit.Core.Entities;
using AssessmentToolkit.Core.Enums;
using AssessmentToolkit.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AssessmentToolkit.Api.Controllers;

[ApiController]
[Route("api/evidence")]
[ControllerProjectScope]
public class EvidenceController(
    AssessmentDbContext db,
    IConfiguration config,
    IAiAdapterService ai,
    ProjectAccessService projectAccess) : ControllerBase
{
    private const long MaxFileBytes = 50 * 1024 * 1024;
    private const long MaxUploadRequestBytes = 51 * 1024 * 1024;

    private string StorageRoot =>
        config["Evidence:StorageRoot"] ?? Path.Combine(Directory.GetCurrentDirectory(), "evidence");

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] Guid projectId)
    {
        var environments = await projectAccess.GetReadableEnvironmentIdsAsync(HttpContext, projectId);
        if (environments.Length == 0) return Forbid();

        var reports = ScopedEvidence().Where(r => r.ProjectId == projectId);
        if (!environments.Contains(null))
            reports = reports.Where(r => r.QuestionnaireResponse != null
                ? r.QuestionnaireResponse.Database != null && environments.Contains(r.QuestionnaireResponse.Database.EnvironmentId)
                : r.Database != null && environments.Contains(r.Database.EnvironmentId));

        return Ok(await reports
            .OrderByDescending(r => r.UploadedAt)
            .Select(r => new
            {
                r.ReportId, r.FileName, r.SourceType,
                r.DatabaseId, DatabaseName = r.Database != null ? r.Database.Name : null,
                r.FileSizeBytes, r.ParseStatus, r.ParseConfidence,
                r.UploadedBy, r.UploadedAt, r.ParseErrorMessage,
                r.QuestionnaireResponseId, r.QuestionId,
                HasSummary = r.ParseSummaryJson != null
            })
            .ToListAsync());
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        var target = await FindEvidenceAsync(id);
        if (target is null) return NotFound();
        if (!await projectAccess.AuthorizeAsync(HttpContext, target.Report.ProjectId, target.EnvironmentId, write: false))
            return Forbid();

        var report = await db.UploadedReports
            .Where(r => r.ReportId == id)
            .Select(r => new
            {
                r.ReportId, r.ProjectId,
                r.DatabaseId, DatabaseName = r.Database != null ? r.Database.Name : null,
                r.QuestionnaireResponseId, r.QuestionId,
                r.FileName, r.SourceType, r.FileSizeBytes, r.FileHash,
                r.ParseStatus, r.ParseConfidence, r.ParseSummaryJson, r.ParseErrorMessage,
                r.UploadedBy, r.UploadedAt, r.UpdatedAt
            })
            .FirstOrDefaultAsync();
        return report is null ? NotFound() : Ok(report);
    }

    [HttpGet("{id:guid}/download")]
    public async Task<IActionResult> Download(Guid id)
    {
        var target = await FindEvidenceAsync(id);
        if (target is null) return NotFound();
        var report = target.Report;
        if (!await projectAccess.AuthorizeAsync(HttpContext, report.ProjectId, target.EnvironmentId, write: false))
            return Forbid();
        if (!System.IO.File.Exists(report.StoragePath)) return NotFound("File not found on storage.");

        return PhysicalFile(report.StoragePath, "application/octet-stream", report.FileName);
    }

    [HttpPost("upload")]
    [RequestSizeLimit(MaxUploadRequestBytes)]
    public async Task<IActionResult> Upload(
        [FromForm] Guid projectId,
        [FromForm] Guid? databaseId,
        [FromForm] string uploadedBy,
        [FromForm] string? sourceType,
        [FromForm] Guid? questionnaireResponseId,
        [FromForm] Guid? questionId,
        IFormFile file)
    {
        if (file.Length == 0) return BadRequest("File is empty.");
        if (file.Length > MaxFileBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = "The evidence file must not exceed 50 MiB." });

        if (questionnaireResponseId.HasValue != questionId.HasValue)
            return BadRequest("Questionnaire response and question must be provided together.");

        var response = questionnaireResponseId.HasValue
            ? await db.QuestionnaireResponses.AsNoTracking().FirstOrDefaultAsync(r =>
                r.ResponseId == questionnaireResponseId && r.ProjectId == projectId)
            : null;
        if (questionnaireResponseId.HasValue && response is null)
            return BadRequest("Questionnaire response does not belong to this project.");
        if (response is not null)
        {
            if (databaseId.HasValue && databaseId != response.DatabaseId)
                return BadRequest("The evidence database must match the questionnaire response.");
            databaseId = response.DatabaseId;
        }

        Guid? environmentId = null;
        if (databaseId.HasValue)
        {
            var database = await db.Databases.AsNoTracking().FirstOrDefaultAsync(d =>
                d.DatabaseId == databaseId && d.ProjectId == projectId);
            if (database is null) return BadRequest("Database does not belong to this project.");
            environmentId = database.EnvironmentId;
        }
        if (!await projectAccess.AuthorizeAsync(HttpContext, projectId, environmentId, write: true))
            return Forbid();
        if (!await db.Projects.AnyAsync(project => project.ProjectId == projectId))
            return BadRequest("Project not found.");

        if (response is not null)
        {
            if (response.Status == ResponseStatus.Submitted)
                return BadRequest("Cannot attach documents to a submitted response.");

            var allowsAttachments = await db.Questions.AnyAsync(question =>
                question.QuestionId == questionId &&
                question.AllowAttachments &&
                question.Section.TemplateId == response.TemplateId);
            if (!allowsAttachments)
                return BadRequest("This question does not allow attachments.");
        }

        // Compute SHA-256 of file content
        await using var stream = file.OpenReadStream();
        var hashBytes = await SHA256.HashDataAsync(stream);
        var fileHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        stream.Position = 0;

        // Detect source type
        var detectedType = EvidenceParserService.DetectSourceType(file.FileName, sourceType);

        // Persist to storage volume
        var projectDir = Path.Combine(StorageRoot, projectId.ToString());
        Directory.CreateDirectory(projectDir);
        var storedName = $"{Guid.NewGuid()}_{Path.GetFileName(file.FileName)}";
        var storagePath = Path.Combine(projectDir, storedName);

        await using (var dest = System.IO.File.Create(storagePath))
            await file.CopyToAsync(dest);

        // Create metadata record (status Pending — parse will run next)
        var report = new UploadedReport
        {
            ProjectId = projectId,
            DatabaseId = databaseId,
            QuestionnaireResponseId = questionnaireResponseId,
            QuestionId = questionId,
            FileName = file.FileName,
            SourceType = detectedType,
            FileSizeBytes = file.Length,
            FileHash = fileHash,
            StoragePath = storagePath,
            ParseStatus = questionnaireResponseId.HasValue ? ParseStatus.ReviewRequired : ParseStatus.Pending,
            UploadedBy = uploadedBy
        };

        db.UploadedReports.Add(report);
        await db.SaveChangesAsync();

        // Questionnaire documents are retained as respondent-supplied evidence and reviewed as-is.
        if (!questionnaireResponseId.HasValue)
            await ParseInlineAsync(report);

        return CreatedAtAction(nameof(Get), new { id = report.ReportId }, new
        {
            report.ReportId, report.FileName, report.SourceType,
            report.DatabaseId,
            report.FileSizeBytes, report.ParseStatus, report.ParseConfidence,
            report.ParseErrorMessage
        });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var target = await FindEvidenceAsync(id);
        if (target is null) return NotFound();
        var report = target.Report;
        if (!await projectAccess.AuthorizeAsync(HttpContext, report.ProjectId, target.EnvironmentId, write: true))
            return Forbid();

        // Remove file from storage
        if (System.IO.File.Exists(report.StoragePath))
            System.IO.File.Delete(report.StoragePath);

        db.UploadedReports.Remove(report);
        await db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("{id:guid}/reparse")]
    public async Task<IActionResult> Reparse(Guid id)
    {
        var target = await FindEvidenceAsync(id);
        if (target is null) return NotFound();
        var report = target.Report;
        if (!await projectAccess.AuthorizeAsync(HttpContext, report.ProjectId, target.EnvironmentId, write: true))
            return Forbid();
        if (!System.IO.File.Exists(report.StoragePath))
            return BadRequest("File not found on storage. Cannot reparse.");

        await ParseInlineAsync(report);
        return Ok(new { report.ReportId, report.ParseStatus, report.ParseConfidence });
    }

    private IQueryable<UploadedReport> ScopedEvidence() => db.UploadedReports.Where(report =>
        (report.Database == null || report.Database.ProjectId == report.ProjectId) &&
        (report.QuestionnaireResponse == null ||
            (report.QuestionnaireResponse.ProjectId == report.ProjectId &&
                (report.DatabaseId == null || report.DatabaseId == report.QuestionnaireResponse.DatabaseId) &&
                (report.QuestionnaireResponse.Database == null ||
                    report.QuestionnaireResponse.Database.ProjectId == report.ProjectId))));

    private Task<EvidenceTarget?> FindEvidenceAsync(Guid id) => ScopedEvidence().Where(report => report.ReportId == id)
        .Select(report => new EvidenceTarget(report, report.QuestionnaireResponse != null
            ? (report.QuestionnaireResponse.Database == null ? null : report.QuestionnaireResponse.Database.EnvironmentId)
            : (report.Database == null ? null : report.Database.EnvironmentId)))
        .FirstOrDefaultAsync(HttpContext.RequestAborted);

    private sealed record EvidenceTarget(UploadedReport Report, Guid? EnvironmentId);

    // ── Private helpers ───────────────────────────────────────────────────

    private async Task ParseInlineAsync(UploadedReport report)
    {
        try
        {
            report.ParseStatus = ParseStatus.Parsing;
            await db.SaveChangesAsync();

            var content = await System.IO.File.ReadAllTextAsync(report.StoragePath);

            // Use deterministic parsers for known formats, including AWR, and AI for remaining free-form evidence.
            var result = await EvidenceParserService.ParseWithAiAsync(report.SourceType, content, ai);

            report.ParseStatus      = result.Status;
            report.ParseConfidence  = result.Confidence;
            report.ParseSummaryJson = result.SummaryJson;
            report.ParseErrorMessage = result.ErrorMessage;
            report.UpdatedAt = DateTimeOffset.UtcNow;
        }
        catch (Exception ex)
        {
            report.ParseStatus       = ParseStatus.Failed;
            report.ParseErrorMessage = ex.Message;
            report.UpdatedAt         = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync();
    }
}
