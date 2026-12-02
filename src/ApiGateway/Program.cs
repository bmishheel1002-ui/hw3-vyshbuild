using System.Net;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var storeUrl = builder.Configuration["Services:FileStoreUrl"] ?? "http://localhost:8081";
var analysisUrl = builder.Configuration["Services:FileAnalysisUrl"] ?? "http://localhost:8082";

builder.Services.AddHttpClient("file-store", client =>
{
    client.BaseAddress = new Uri(storeUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddHttpClient("file-analysis", client =>
{
    client.BaseAddress = new Uri(analysisUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
});

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "api-gateway" }));

app.MapPost("/api/submissions", async (
    HttpRequest request,
    IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "Send studentName, assignmentId, and file as multipart form data." });

    var form = await request.ReadFormAsync(cancellationToken);
    var studentName = form["studentName"].ToString().Trim();
    var assignmentId = form["assignmentId"].ToString().Trim();
    var file = form.Files.GetFile("file");

    if (string.IsNullOrWhiteSpace(studentName) || string.IsNullOrWhiteSpace(assignmentId))
        return Results.BadRequest(new { error = "Student name and assignment ID are required." });
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "Choose a non-empty source archive in the 'file' field." });
    if (file.Length > 50 * 1024 * 1024)
        return Results.BadRequest(new { error = "The file is larger than the 50 MB limit." });

    var clientsFactory = clients;
    var storeClient = clientsFactory.CreateClient("file-store");
    using var multipart = new MultipartFormDataContent();
    await using var input = file.OpenReadStream();
    using var fileContent = new StreamContent(input);
    fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
    multipart.Add(fileContent, "file", Path.GetFileName(file.FileName));

    ArtifactMetadata? artifact;
    try
    {
        using var storeResponse = await storeClient.PostAsync("/artifacts", multipart, cancellationToken);
        if (!storeResponse.IsSuccessStatusCode)
        {
            var detail = await storeResponse.Content.ReadAsStringAsync(cancellationToken);
            return Results.Problem(
                title: "File Store could not save the artifact.",
                detail: detail,
                statusCode: storeResponse.StatusCode == HttpStatusCode.BadRequest
                    ? StatusCodes.Status400BadRequest
                    : StatusCodes.Status503ServiceUnavailable);
        }

        artifact = await storeResponse.Content.ReadFromJsonAsync<ArtifactMetadata>(cancellationToken);
    }
    catch (HttpRequestException)
    {
        return Results.Problem(
            title: "File Store is unavailable.",
            detail: "The submission was not accepted because the file could not be saved.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Problem(
            title: "File Store did not respond in time.",
            detail: "The submission was not accepted because the file could not be saved.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    if (artifact is null)
        return Results.Problem(title: "File Store returned an invalid response.", statusCode: StatusCodes.Status502BadGateway);

    var submissionId = Guid.NewGuid();
    var analysisRequest = new AnalyzeSubmissionRequest(
        submissionId,
        studentName,
        assignmentId,
        artifact.Id,
        artifact.OriginalFileName,
        artifact.SizeBytes);

    try
    {
        var analyzer = clientsFactory.CreateClient("file-analysis");
        using var analysisResponse = await analyzer.PostAsJsonAsync("/analysis", analysisRequest, cancellationToken);
        if (!analysisResponse.IsSuccessStatusCode)
        {
            var detail = await analysisResponse.Content.ReadAsStringAsync(cancellationToken);
            return Results.Json(new
            {
                error = "The artifact was saved, but analysis did not finish.",
                serviceResponse = detail,
                retryRequest = analysisRequest
            }, statusCode: (int)analysisResponse.StatusCode);
        }

        var report = await analysisResponse.Content.ReadFromJsonAsync<BuildReport>(cancellationToken);
        if (report is null)
            return Results.Problem(
                title: "The artifact was saved, but the analysis response was invalid.",
                detail: $"Artifact ID: {artifact.Id}.",
                statusCode: StatusCodes.Status502BadGateway);

        return Results.Created($"/api/reports/{report.Id}", new SubmissionResponse(submissionId, artifact, report));
    }
    catch (HttpRequestException)
    {
        return Results.Json(new
        {
            error = "The artifact was saved, but File Analysis is unavailable.",
            retryRequest = analysisRequest
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Json(new
        {
            error = "The artifact was saved, but File Analysis timed out.",
            retryRequest = analysisRequest
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.MapPost("/api/analysis/retry", async (
    AnalyzeSubmissionRequest request,
    IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    try
    {
        using var response = await clients.CreateClient("file-analysis")
            .PostAsJsonAsync("/analysis", request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
    }
    catch (HttpRequestException)
    {
        return Results.Problem(title: "File Analysis is unavailable.", statusCode: 503);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Problem(title: "File Analysis timed out.", statusCode: 503);
    }
});

app.MapGet("/api/reports/{id:guid}", async (
    Guid id,
    IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    return await ForwardAsync(clients.CreateClient("file-analysis"), $"/reports/{id}", cancellationToken);
});

app.MapGet("/api/assignments/{assignmentId}/reports", async (
    string assignmentId,
    IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    return await ForwardAsync(
        clients.CreateClient("file-analysis"),
        $"/assignments/{Uri.EscapeDataString(assignmentId)}/reports",
        cancellationToken);
});

app.MapGet("/dashboard/{assignmentId}", async (
    string assignmentId,
    IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    try
    {
        var response = await clients.CreateClient("file-analysis").GetFromJsonAsync<AssignmentReports>(
            $"/assignments/{Uri.EscapeDataString(assignmentId)}/reports",
            cancellationToken);
        if (response is null)
            return Results.Problem(title: "File Analysis returned an invalid response.", statusCode: 502);

        var encoder = HtmlEncoder.Default;
        var rows = string.Join("", response.Reports.Select(report =>
        {
            var statusClass = report.Success ? "passed" : "failed";
            var label = report.Success ? "PASSED" : "FAILED";
            return $"<tr><td>{encoder.Encode(report.StudentName)}</td>" +
                   $"<td>{encoder.Encode(report.FileName)}</td>" +
                   $"<td><span class='{statusClass}'>{label}</span></td>" +
                   $"<td>{encoder.Encode(report.Details)}</td>" +
                   $"<td>{report.CheckedAt:yyyy-MM-dd HH:mm} UTC</td></tr>";
        }));

        var html = $$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Build reports - {{encoder.Encode(assignmentId)}}</title>
            <style>
              body { font: 16px system-ui, sans-serif; margin: 2rem auto; max-width: 1100px; padding: 0 1rem; color: #172033; }
              h1 { margin-bottom: .3rem; } .summary { color: #536176; margin-bottom: 1.5rem; }
              table { width: 100%; border-collapse: collapse; } th, td { border-bottom: 1px solid #dce2ea; padding: .8rem; text-align: left; vertical-align: top; }
              th { background: #f3f6fa; } .passed { color: #126b38; font-weight: 700; } .failed { color: #b42318; font-weight: 700; }
            </style></head><body><h1>Build report card</h1>
            <div class="summary">Assignment: {{encoder.Encode(assignmentId)}} · Total: {{response.Total}} · Passed: {{response.Successful}} · Failed: {{response.Failed}}</div>
            <table><thead><tr><th>Student</th><th>File</th><th>Status</th><th>Details</th><th>Checked</th></tr></thead>
            <tbody>{{(rows.Length == 0 ? "<tr><td colspan='5'>No submissions yet.</td></tr>" : rows)}}</tbody></table>
            </body></html>
            """;

        return Results.Content(html, "text/html; charset=utf-8");
    }
    catch (HttpRequestException)
    {
        return Results.Problem(title: "File Analysis is unavailable.", statusCode: 503);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Problem(title: "File Analysis timed out.", statusCode: 503);
    }
});

app.Run();

static async Task<IResult> ForwardAsync(HttpClient client, string path, CancellationToken cancellationToken)
{
    try
    {
        using var response = await client.GetAsync(path, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
    }
    catch (HttpRequestException)
    {
        return Results.Problem(title: "File Analysis is unavailable.", statusCode: 503);
    }
    catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Problem(title: "File Analysis timed out.", statusCode: 503);
    }
}

public sealed record ArtifactMetadata(Guid Id, string OriginalFileName, long SizeBytes, DateTimeOffset SavedAt);
public sealed record AnalyzeSubmissionRequest(
    Guid SubmissionId, string StudentName, string AssignmentId, Guid ArtifactId, string FileName, long SizeBytes);
public sealed record BuildReport(
    Guid Id, Guid SubmissionId, string AssignmentId, string StudentName, Guid ArtifactId,
    string FileName, bool Success, string Status, string Details, DateTimeOffset CheckedAt);
public sealed record SubmissionResponse(Guid SubmissionId, ArtifactMetadata Artifact, BuildReport Report);
public sealed record AssignmentReports(
    string AssignmentId, int Total, int Successful, int Failed, List<BuildReport> Reports);
