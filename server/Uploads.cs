using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.EntityFrameworkCore;

namespace GosKnowledge;

public interface IDocumentStore
{
    Task PutAsync(KnowledgeDocument document, Stream content, string mediaType, CancellationToken ct);
}

public sealed class BlobDocumentStore(IConfiguration config, TokenCredential credential) : IDocumentStore
{
    private readonly BlobContainerClient container = string.IsNullOrWhiteSpace(config["Storage:ConnectionString"])
        ? new BlobServiceClient(new Uri(config["Storage:ServiceUri"]!), credential).GetBlobContainerClient(config["Storage:Container"])
        : new BlobContainerClient(config["Storage:ConnectionString"], config["Storage:Container"]);

    public async Task PutAsync(KnowledgeDocument document, Stream content, string mediaType, CancellationToken ct)
    {
        await container.GetBlobClient(document.BlobName).UploadAsync(content, new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = mediaType },
            Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            Metadata = new Dictionary<string, string>
            {
                ["gos_category"] = document.CategoryId.ToString("D"),
                ["gos_document"] = document.Id.ToString("D")
            }
        }, ct);
    }
}

public interface IIndexerTrigger
{
    Task RunAsync(CancellationToken ct);
}

// Starts the configured Search indexer right after an upload so new documents don't wait for the schedule.
public sealed class SearchIndexerTrigger(HttpClient http, IConfiguration config, TokenCredential credential,
    ILogger<SearchIndexerTrigger> logger) : IIndexerTrigger
{
    public async Task RunAsync(CancellationToken ct)
    {
        if (config["FoundryIq:Indexer"] is not { Length: > 0 } indexer) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"{config["FoundryIq:Endpoint"]!.TrimEnd('/')}/indexers('{indexer}')/search.run?api-version=2026-10-01");
            await CloudHttp.AuthorizeAsync(request, credential, "https://search.azure.com/.default", ct);
            using var response = await http.SendAsync(request, ct);
            // 409 means a run is already in progress; the schedule picks up anything it misses.
            if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Conflict)
                logger.LogWarning("Indexer run request returned {Status}.", (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or Azure.Identity.AuthenticationFailedException or TaskCanceledException)
        {
            logger.LogWarning("Indexer run request failed: {Error}", e.GetType().Name);
        }
    }
}

public static class Uploads
{
    public const int MaxBytes = 25 * 1024 * 1024;
    public static async Task<IResult> UploadAsync(HttpContext context, KnowledgeDb db, IDocumentStore store,
        IIndexerTrigger indexer, ILoggerFactory logs, CancellationToken ct)
    {
        if (!context.Request.HasFormContentType ||
            !context.Request.ContentType!.StartsWith("multipart/form-data;", StringComparison.OrdinalIgnoreCase))
            return Invalid("Select a document to upload.");
        IFormCollection form;
        try { form = await context.Request.ReadFormAsync(ct); }
        catch (InvalidDataException) { return Invalid("The upload could not be read. The file limit is 25 MB."); }
        catch (BadHttpRequestException e) when (e.StatusCode == 413)
        { return Results.Problem("The file limit is 25 MB.", statusCode: 413); }

        if (form.Files.Count != 1 || form.Files.GetFile("file") is not { Length: > 0 and <= MaxBytes } file)
            return Invalid("Select one non-empty document of up to 25 MB.");
        if (form["approvedForPublicRelease"] != "true")
            return Invalid("Confirm the document is approved for use in the knowledge base.");
        if (!Guid.TryParse(form["categoryId"], out var category) || !await db.Categories.AnyAsync(x => x.Id == category, ct))
            return Invalid("Select a valid category.");
        var title = Path.GetFileName(file.FileName.Replace('\\', '/')).Trim();
        if (title.Length is 0 or > 200 || title.Any(char.IsControl))
            return Invalid("Use a file name between 1 and 200 characters.");
        var extension = Path.GetExtension(title).ToLowerInvariant();
        await using var stream = file.OpenReadStream();
        var mediaType = await GetMediaTypeAsync(stream, extension, ct);
        if (mediaType is null)
            return Invalid("Use a valid PDF, Word (.docx), or UTF-8 text file.");

        var id = Guid.NewGuid();
        var document = new KnowledgeDocument
        {
            Id = id, Title = title, BlobName = $"{id:N}{extension}", CategoryId = category,
            UploadedBy = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!, UploadedAt = DateTimeOffset.UtcNow
        };
        db.Documents.Add(document);
        await db.SaveChangesAsync(ct);
        try { await store.PutAsync(document, stream, mediaType, ct); }
        catch (RequestFailedException e)
        {
            logs.CreateLogger(nameof(Uploads)).LogWarning("Storage upload {DocumentId} failed with status {Status}.", id, e.Status);
            return Results.Problem("The document could not be stored. Try again later.", statusCode: 503);
        }
        document.Uploaded = true;
        await db.SaveChangesAsync(ct);
        await indexer.RunAsync(ct);
        return Results.Json(new { id, title, status = "awaitingIndexing" }, statusCode: 201);
    }

    public static async Task<string?> GetMediaTypeAsync(Stream stream, string extension, CancellationToken ct)
    {
        try
        {
            switch (extension)
            {
                case ".pdf":
                    var header = new byte[8];
                    return await stream.ReadAtLeastAsync(header, header.Length, false, ct) == header.Length &&
                        header.AsSpan().StartsWith("%PDF-"u8) &&
                        header[5] is (byte)'1' or (byte)'2' && header[6] == '.' && header[7] is >= (byte)'0' and <= (byte)'9'
                        ? "application/pdf" : null;
                case ".docx":
                    using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
                        return zip.Entries.Count <= 4096 && zip.Entries.Sum(x => (decimal)x.Length) <= 100 * 1024 * 1024 &&
                            zip.GetEntry("[Content_Types].xml") is { Length: > 0 } &&
                            zip.GetEntry("word/document.xml") is { Length: > 0 } &&
                            !zip.Entries.Any(x => x.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                            ? "application/vnd.openxmlformats-officedocument.wordprocessingml.document" : null;
                case ".txt":
                    using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, leaveOpen: true))
                    {
                        var buffer = new char[4096];
                        var hasText = false;
                        int count;
                        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
                            for (var i = 0; i < count; i++)
                            {
                                var ch = buffer[i];
                                if (char.IsControl(ch) && ch is not ('\t' or '\r' or '\n')) return null;
                                hasText |= !char.IsWhiteSpace(ch) && ch != '\uFEFF';
                            }
                        return hasText ? "text/plain" : null;
                    }
                default: return null;
            }
        }
        catch (Exception e) when (e is InvalidDataException or DecoderFallbackException) { return null; }
        finally { stream.Position = 0; }
    }

    private static IResult Invalid(string message) => Results.Problem(message, statusCode: 400);
}
