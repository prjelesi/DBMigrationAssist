using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using AssessmentToolkit.Api.Controllers;
using AssessmentToolkit.Api.Services;
using AssessmentToolkit.Core.Entities;
using AssessmentToolkit.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssessmentToolkit.Api.Tests;

public sealed class EvidenceUploadTests
{
    [Fact]
    public async Task Upload_AcceptsExactFileLimitWithMultipartOverhead_AndRejectsOneByteOver()
    {
        const int fileLimit = 50 * 1024 * 1024;
        var storage = Directory.CreateTempSubdirectory("evidence-test-");
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration["Evidence:StorageRoot"] = storage.FullName;
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Services.AddControllers().AddApplicationPart(typeof(EvidenceController).Assembly);
            builder.Services.AddDbContext<AssessmentDbContext>(options => options.UseInMemoryDatabase(storage.Name));
            builder.Services.AddScoped<ProjectAccessService>();
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddLogging();
            builder.Services.AddSingleton<IAiAdapterService, AiAdapterService>();
            await using var app = builder.Build();
            app.Use(async (context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Role, "Administrator")], "Test"));
                await next(context);
            });
            app.MapControllers();
            var project = new Project { Customer = new Customer() };
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AssessmentDbContext>();
                db.Projects.Add(project);
                await db.SaveChangesAsync();
            }
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var bytes = new byte[fileLimit + 1];

            using var accepted = await UploadAsync(fileLimit);
            Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
            using var rejected = await UploadAsync(fileLimit + 1);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, rejected.StatusCode);
            Assert.Contains("must not exceed 50 MiB", await rejected.Content.ReadAsStringAsync());
            var stored = Assert.Single(storage.GetFiles("*", SearchOption.AllDirectories));
            Assert.Equal(fileLimit, stored.Length);

            async Task<HttpResponseMessage> UploadAsync(int length)
            {
                using var request = new MultipartFormDataContent();
                request.Add(new StringContent(project.ProjectId.ToString()), "projectId");
                request.Add(new StringContent("test"), "uploadedBy");
                using var file = new ByteArrayContent(bytes, 0, length);
                file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                request.Add(file, "file", "assessment.txt");
                return await client.PostAsync("/api/evidence/upload", request);
            }
        }
        finally
        {
            storage.Delete(recursive: true);
        }
    }
}
