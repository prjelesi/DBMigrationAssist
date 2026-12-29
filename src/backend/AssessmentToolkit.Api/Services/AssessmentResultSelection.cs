using AssessmentToolkit.Core.Entities;
using AssessmentToolkit.Core.Enums;

namespace AssessmentToolkit.Api.Services;

public static class AssessmentResultSelection
{
    public static IQueryable<AssessmentResult> LatestSuccessfulPerDatabase(
        this IQueryable<AssessmentResult> source)
    {
        var successful = source.Where(result => result.Job.Status == JobStatus.Completed);
        return successful.Where(result => !successful.Any(other =>
            other.DatabaseId == result.DatabaseId &&
            other.PluginId == result.PluginId &&
            (other.AssessedAt > result.AssessedAt ||
                (other.AssessedAt == result.AssessedAt && other.ResultId.CompareTo(result.ResultId) > 0))));
    }
}
