using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var dataDirectory = builder.Configuration["Storage:Directory"] ?? "data";
builder.Services.AddSingleton(new ArtifactStore(dataDirectory));

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "file-store" }));

app.MapPost("/artifacts", async (HttpRequest request, ArtifactStore store, CancellationToken cancellationToken) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "Send a multipart form with a file field named 'file'." });

    var form = await request.ReadFormAsync(cancellationToken);
    var file = form.Files.GetFile("file");
    if (file is null)
        return Results.BadRequest(new { error = "The multipart form has no 'file' field." });
    if (file.Length == 0)
        return Results.BadRequest(new { error = "The uploaded file is empty." });
    if (file.Length > 50 * 1024 * 1024)
        return Results.BadRequest(new { error = "The file is larger than the 50 MB limit." });

    await using var stream = file.OpenReadStream();
    var artifact = await store.SaveAsync(file.FileName, file.Length, stream, cancellationToken);
    return Results.Created($"/artifacts/{artifact.Id}", artifact);
});

app.MapGet("/artifacts/{id:guid}", async (Guid id, ArtifactStore store, CancellationToken cancellationToken) =>
{
    var artifact = await store.GetAsync(id, cancellationToken);
    return artifact is null
        ? Results.NotFound(new { error = "Artifact was not found." })
        : Results.File(artifact.Path, "application/octet-stream", artifact.Metadata.OriginalFileName);
});

app.MapGet("/artifacts/{id:guid}/metadata", async (Guid id, ArtifactStore store, CancellationToken cancellationToken) =>
{
    var artifact = await store.GetAsync(id, cancellationToken);
    return artifact is null ? Results.NotFound() : Results.Ok(artifact.Metadata);
});

app.Run();

public sealed record ArtifactMetadata(Guid Id, string OriginalFileName, long SizeBytes, DateTimeOffset SavedAt);
public sealed record StoredArtifact(ArtifactMetadata Metadata, string Path);

public sealed class ArtifactStore
{
    private readonly string _directory;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };

    public ArtifactStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    public async Task<ArtifactMetadata> SaveAsync(
        string originalFileName,
        long sizeBytes,
        Stream content,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var safeExtension = Path.GetExtension(Path.GetFileName(originalFileName));
        var filePath = Path.Combine(_directory, $"{id}{safeExtension}");
        await using (var destination = File.Create(filePath))
            await content.CopyToAsync(destination, cancellationToken);

        var metadata = new ArtifactMetadata(
            id,
            Path.GetFileName(originalFileName),
            sizeBytes,
            DateTimeOffset.UtcNow);
        var metadataPath = Path.Combine(_directory, $"{id}.json");
        await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(metadata, _jsonOptions), cancellationToken);
        return metadata;
    }

    public async Task<StoredArtifact?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var metadataPath = Path.Combine(_directory, $"{id}.json");
        if (!File.Exists(metadataPath))
            return null;

        var json = await File.ReadAllTextAsync(metadataPath, cancellationToken);
        var metadata = JsonSerializer.Deserialize<ArtifactMetadata>(json);
        if (metadata is null)
            return null;

        var path = Path.Combine(_directory, $"{id}{Path.GetExtension(metadata.OriginalFileName)}");
        return File.Exists(path) ? new StoredArtifact(metadata, path) : null;
    }
}
