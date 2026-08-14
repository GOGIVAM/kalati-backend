using Kalati.Api.Contracts;
using Kalati.Api.Infrastructure;
using Kalati.Domain;
using Kalati.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kalati.Api.Controllers;

[Route("api/documents")]
[Authorize]
public class DocumentsController : KalatiControllerBase
{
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
    public async Task<IActionResult> List([FromQuery] string? q, [FromQuery] string? category,
        [FromQuery] string? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = Visible();

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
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
