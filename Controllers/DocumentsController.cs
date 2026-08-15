using Kalati.Api.Contracts;
using Kalati.Api.Infrastructure;
using Kalati.Domain;
using Kalati.Infrastructure.Persistence;
using Kalati.Infrastructure.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kalati.Api.Controllers;

[Route("api/documents")]
[Authorize]
public class DocumentsController : KalatiControllerBase
{
    private const long MaxUploadBytes = 50 * 1024 * 1024;

    private readonly KalatiDbContext _db;
    private readonly ICurrentAgent _current;

    public DocumentsController(KalatiDbContext db, ICurrentAgent current)
    {
        _db = db;
        _current = current;
    }

    /// <summary>
    /// Bibliothèque documentaire, filtrée sur les habilitations de l'agent.
    /// Un administrateur voit tout le corpus, y compris les documents en cours
    /// d'ingestion et ceux qui sont remplacés.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? search, [FromQuery] string? category,
        [FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = Visible();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(d =>
                EF.Functions.ILike(d.Title, "%" + term + "%") ||
                EF.Functions.ILike(d.Reference, "%" + term + "%"));
        }

        if (!string.IsNullOrWhiteSpace(category))
        {
            query = query.Where(d => d.Category == category);
        }

        if (!string.IsNullOrWhiteSpace(status) &&
            Enum.TryParse<IngestionStatus>(status, ignoreCase: true, out var parsedStatus))
        {
            query = query.Where(d => d.Status == parsedStatus);
        }

        var total = await query.CountAsync(ct);

        var items = await query
            .OrderByDescending(d => d.UpdatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return Ok(new Paged<DocumentDto>(items.Select(Mapping.ToDto).ToList(), page, pageSize, total));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var document = await Visible()
            .Include(d => d.Steps)
            .FirstOrDefaultAsync(d => d.Id == id, ct);

        if (document is null) return NotFoundError("Document introuvable ou hors de vos habilitations.");

        var steps = document.Steps
            .OrderBy(s => s.Order)
            .Select(s => new IngestionStepDto(s.Key, s.Label, s.Status.ToString(), s.FinishedAt))
            .ToList();

        return Ok(new DocumentDetailDto(
            Mapping.ToDto(document),
            new IngestionDto(document.Status.ToString(), steps, document.IngestionError)));
    }

    /// <summary>Texte d'une page, servant la visionneuse et le panneau source.</summary>
    [HttpGet("{id:guid}/pages/{page:int}")]
    public async Task<IActionResult> Page(Guid id, int page, CancellationToken ct)
    {
        var allowed = await Visible().AnyAsync(d => d.Id == id, ct);
        if (!allowed) return NotFoundError("Document introuvable ou hors de vos habilitations.");

        var entity = await _db.DocumentPages
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.DocumentId == id && p.Page == page, ct);

        if (entity is null) return NotFoundError("Page introuvable.");

        var imageUrl = entity.ImagePath is null
            ? null
            : "/api/documents/" + id + "/pages/" + page + "/image";

        return Ok(new DocumentPageDto(entity.Page, entity.Text, imageUrl));
    }

    /// <summary>Fichier source. Le téléchargement suit les mêmes règles d'accès.</summary>
    [HttpGet("{id:guid}/file")]
    public async Task<IActionResult> File(Guid id, CancellationToken ct)
    {
        var document = await Visible().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (document is null) return NotFoundError("Document introuvable ou hors de vos habilitations.");

        if (string.IsNullOrWhiteSpace(document.StoragePath) || !System.IO.File.Exists(document.StoragePath))
        {
            return NotFoundError("Fichier source non disponible sur ce serveur.");
        }

        var stream = System.IO.File.OpenRead(document.StoragePath);
        return File(stream, "application/pdf", Path.GetFileName(document.StoragePath));
    }

    /// <summary>
    /// Dépôt d'un nouveau document : stockage du fichier source + création de
    /// l'entrée en base avec statut "pending". L'ingestion réelle (OCR, chunking,
    /// embedding) est déclenchée de manière asynchrone par le service Python.
    /// </summary>
    [HttpPost]
    [Authorize(Roles = KalatiRoles.Admin)]
    [RequestSizeLimit(MaxUploadBytes)]
    public async Task<IActionResult> Upload([FromForm] IFormFile file,
        [FromForm] string title, [FromForm] string reference,
        [FromForm] string category, [FromForm] string department,
        [FromForm] int gradeMin, CancellationToken ct)
    {
        if (file is null || file.Length == 0) return Validation("Fichier requis.");
        if (file.Length > MaxUploadBytes) return Validation("Fichier trop volumineux (max 50 Mo).");

        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(reference))
            return Validation("Titre et référence sont requis.");

        if (!await _db.Categories.AnyAsync(c => c.Code == category, ct))
            return Validation("Catégorie inconnue.");

        // Sauvegarde physique dans un dossier configurable
        var uploadDir = Path.Combine("uploads", "documents");
        Directory.CreateDirectory(uploadDir);
        var filename = $"{Guid.NewGuid()}{Path.GetExtension(file.FileName)}";
        var storagePath = Path.Combine(uploadDir, filename);

        await using (var dest = System.IO.File.Create(storagePath))
        {
            await file.CopyToAsync(dest, ct);
        }

        var document = new DocumentEntity
        {
            DocId = $"doc_{Guid.NewGuid():N}"[..12],
            Title = title.Trim(),
            Reference = reference.Trim(),
            Category = category,
            Department = department,
            GradeMin = gradeMin,
            SourceType = file.ContentType?.Contains("pdf", StringComparison.OrdinalIgnoreCase) == true
                ? DocumentSourceType.native_pdf : DocumentSourceType.scan,
            Status = IngestionStatus.pending,
            StoragePath = storagePath,
            Steps = DefaultIngestionSteps(),
        };

        _db.Documents.Add(document);
        await _db.SaveChangesAsync(ct);

        return Accepted($"/api/documents/{document.Id}", Mapping.ToDto(document));
    }

    /// <summary>Suppression d'un document et de ses chunks. Irréversible.</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Roles = KalatiRoles.Admin)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var document = await _db.Documents.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (document is null) return NotFoundError("Document introuvable.");

        _db.Documents.Remove(document);
        await _db.SaveChangesAsync(ct);

        // Nettoyage du fichier source
        if (!string.IsNullOrEmpty(document.StoragePath) && System.IO.File.Exists(document.StoragePath))
        {
            try { System.IO.File.Delete(document.StoragePath); } catch { /* best-effort */ }
        }

        return NoContent();
    }

    private static List<DocumentIngestionStep> DefaultIngestionSteps() =>
    [
        new DocumentIngestionStep { Key = "extraction", Label = "Extraction PyMuPDF", Order = 0 },
        new DocumentIngestionStep { Key = "ocr", Label = "PaddleOCR-VL 1.6", Order = 1 },
        new DocumentIngestionStep { Key = "correction", Label = "Post-correction lexique CAMRAIL", Order = 2 },
        new DocumentIngestionStep { Key = "tables", Label = "Extraction des tableaux (TATR)", Order = 3 },
        new DocumentIngestionStep { Key = "chunking", Label = "Segmentation parent-child 128 / 512 tokens", Order = 4 },
        new DocumentIngestionStep { Key = "embedding", Label = "Qwen3-Embedding-8B", Order = 5 },
        new DocumentIngestionStep { Key = "indexing", Label = "Indexation Qdrant", Order = 6 },
    ];

    /// <summary>
    /// Corpus visible par l'appelant : deux conditions cumulatives (grade et
    /// catégorie), plus le filtre sur le cycle de vie pour les non-administrateurs.
    /// </summary>
    private IQueryable<DocumentEntity> Visible()
    {
        var query = _db.Documents.AsNoTracking();

        if (_current.IsAdmin) return query;

        var categories = _current.Categories;

        return query
            .Where(d => d.GradeMin <= _current.Grade)
            .Where(d => categories.Contains(d.Category));
    }
}
