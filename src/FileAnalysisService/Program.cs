using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var storeUrl = builder.Configuration["Services:FileStoreUrl"] ?? "http://localhost:8081";
var reportsPath = builder.Configuration["Storage:ReportsPath"] ?? "data/reports.json";
builder.Services.AddHttpClient("file-store", client =>
{
    client.BaseAddress = new Uri(storeUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddSingleton(new BuildReportStore(reportsPath));
builder.Services.AddSingleton<ArchiveBuildCheck>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "file-analysis" }));

app.MapPost("/analysis", async (
    AnalyzeSubmissionRequest request,
    IHttpClientFactory clients,
    ArchiveBuildCheck checker,
    BuildReportStore reports,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.StudentName) || string.IsNullOrWhiteSpace(request.AssignmentId))
        return Results.BadRequest(new { error = "Student name and assignment ID are required." });

    byte[] content;
    var storeClient = clients.CreateClient("file-store");
    try
    {
        using var response = await storeClient.GetAsync($"/artifacts/{request.ArtifactId}", cancellationToken);
        if (!response.IsSuccessStatusCode)
            return Results.Problem(
                title: "The artifact could not be loaded from file storage.",
                detail: $"File Store returned HTTP {(int)response.StatusCode}.",
                statusCode: StatusCodes.Status502BadGateway);

        content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }
    catch (HttpRequestException)
    {
        return Results.Problem(
            title: "File storage is unavailable.",
            detail: "The analysis service could not contact File Store. Try the analysis again later.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Problem(
            title: "File storage did not respond in time.",
            detail: "The analysis service stopped waiting after five seconds.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var result = checker.Check(request.FileName, content);
    var report = new BuildReport(
        Guid.NewGuid(),
        request.SubmissionId,
        request.AssignmentId,
        request.StudentName,
        request.ArtifactId,
        request.FileName,
        result.Success,
        result.Success ? "Passed" : "Failed",
        result.Details,
        DateTimeOffset.UtcNow);

    await reports.AddAsync(report, cancellationToken);
    return Results.Created($"/reports/{report.Id}", report);
});

app.MapGet("/reports/{id:guid}", async (Guid id, BuildReportStore reports, CancellationToken cancellationToken) =>
{
    var report = await reports.GetAsync(id, cancellationToken);
    return report is null ? Results.NotFound(new { error = "Build report was not found." }) : Results.Ok(report);
});

app.MapGet("/assignments/{assignmentId}/reports", async (
    string assignmentId,
    BuildReportStore reports,
    CancellationToken cancellationToken) =>
{
    var items = await reports.ListByAssignmentAsync(assignmentId, cancellationToken);
    return Results.Ok(new
    {
        assignmentId,
        total = items.Count,
        successful = items.Count(item => item.Success),
        failed = items.Count(item => !item.Success),
        reports = items
    });
});

app.Run();

public sealed record AnalyzeSubmissionRequest(
    Guid SubmissionId,
    string StudentName,
    string AssignmentId,
    Guid ArtifactId,
    string FileName,
    long SizeBytes);

public sealed record BuildReport(
    Guid Id,
    Guid SubmissionId,
    string AssignmentId,
    string StudentName,
    Guid ArtifactId,
    string FileName,
    bool Success,
    string Status,
    string Details,
    DateTimeOffset CheckedAt);

public sealed record BuildCheckResult(bool Success, string Details);

public sealed class ArchiveBuildCheck
{
    public BuildCheckResult Check(string fileName, byte[] content)
    {
        if (content.Length == 0)
            return new BuildCheckResult(false, "The artifact is empty.");
        if (!string.Equals(Path.GetExtension(fileName), ".zip", StringComparison.OrdinalIgnoreCase))
            return new BuildCheckResult(false, "Upload a ZIP archive of the source project.");

        try
        {
            using var stream = new MemoryStream(content);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            if (archive.Entries.Count == 0)
                return new BuildCheckResult(false, "The ZIP archive contains no files.");

            var hasProjectFile = archive.Entries.Any(entry =>
                string.Equals(Path.GetExtension(entry.FullName), ".sln", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetExtension(entry.FullName), ".csproj", StringComparison.OrdinalIgnoreCase));
            var hasCSharpSource = archive.Entries.Any(entry =>
                string.Equals(Path.GetExtension(entry.FullName), ".cs", StringComparison.OrdinalIgnoreCase));

            if (!hasProjectFile)
                return new BuildCheckResult(false, "No .sln or .csproj file was found in the archive.");
            if (!hasCSharpSource)
                return new BuildCheckResult(false, "No C# source file (.cs) was found in the archive.");

            return new BuildCheckResult(
                true,
                "The ZIP is readable and contains a .sln or .csproj file and at least one .cs source file. " +
                "This is a structure check; the source code was not compiled.");
        }
        catch (InvalidDataException)
        {
            return new BuildCheckResult(false, "The uploaded file is not a readable ZIP archive.");
        }
    }
}

public sealed class BuildReportStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public BuildReportStore(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
    }

    public async Task AddAsync(BuildReport report, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var reports = await ReadAllAsync(cancellationToken);
            reports.Add(report);
            await WriteAllAsync(reports, cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<BuildReport?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return (await ReadAllAsync(cancellationToken)).FirstOrDefault(report => report.Id == id);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<List<BuildReport>> ListByAssignmentAsync(string assignmentId, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return (await ReadAllAsync(cancellationToken))
                .Where(report => string.Equals(report.AssignmentId, assignmentId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(report => report.CheckedAt)
                .ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<List<BuildReport>> ReadAllAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_filePath))
            return [];

        var json = await File.ReadAllTextAsync(_filePath, cancellationToken);
        return JsonSerializer.Deserialize<List<BuildReport>>(json, _jsonOptions) ?? [];
    }

    private async Task WriteAllAsync(List<BuildReport> reports, CancellationToken cancellationToken)
    {
        var temporaryPath = $"{_filePath}.tmp";
        var json = JsonSerializer.Serialize(reports, _jsonOptions);
        await File.WriteAllTextAsync(temporaryPath, json, cancellationToken);
        File.Move(temporaryPath, _filePath, overwrite: true);
    }
}
