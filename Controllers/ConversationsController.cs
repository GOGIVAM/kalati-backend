using Kalati.Api.Contracts;
using Kalati.Api.Infrastructure;
using Kalati.Domain;
using Kalati.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kalati.Api.Controllers;

[Route("api/conversations")]
[Authorize]
public class ConversationsController : KalatiControllerBase
{
    private readonly KalatiDbContext _db;
    private readonly ICurrentAgent _current;

    public ConversationsController(KalatiDbContext db, ICurrentAgent current)
    {
        _db = db;
        _current = current;
    }

    /// <summary>Historique de l'agent connecté, le plus récent d'abord.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? search, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        // Cloisonnement : un agent ne voit que ses propres conversations.
        var query = _db.Conversations
            .AsNoTracking()
            .Where(c => c.AgentId == _current.Id);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(c => EF.Functions.ILike(c.Title, "%" + term + "%"));
        }

        var total = await query.CountAsync(ct);

        // Les périmètres sont stockés à plat : la découpe se fait hors SQL.
        var rows = await query
            .OrderByDescending(c => c.UpdatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => new
            {
                c.Id,
                c.Title,
                c.CreatedAt,
                c.UpdatedAt,
                c.Scopes,
                MessageCount = c.Messages.Count
            })
            .ToListAsync(ct);

        var items = rows
            .Select(r => new ConversationDto(
                r.Id.ToString(), r.Title, r.CreatedAt, r.UpdatedAt,
                r.MessageCount, Mapping.Split(r.Scopes)))
            .ToList();

        return Ok(new Paged<ConversationDto>(items, page, pageSize, total));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateConversationRequest request, CancellationToken ct)
    {
        var agent = await _current.LoadAsync(ct);

        // Un périmètre non autorisé est ignoré silencieusement plutôt qu'accepté.
        var scopes = (request.Scopes ?? agent.DefaultScopeList)
            .Where(s => agent.CategoryList.Contains(s, StringComparer.OrdinalIgnoreCase))
            .Distinct()
            .ToArray();

        var conversation = new Conversation
        {
            AgentId = agent.Id,
            Title = string.IsNullOrWhiteSpace(request.Title) ? "Nouvelle conversation" : request.Title.Trim(),
            Scopes = string.Join(',', scopes)
        };

        _db.Conversations.Add(conversation);
        await _db.SaveChangesAsync(ct);

        return CreatedAtAction(nameof(Get), new { id = conversation.Id },
            Mapping.ToDto(conversation, 0));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var conversation = await _db.Conversations
            .AsNoTracking()
            .Include(c => c.Messages.OrderBy(m => m.CreatedAt))
            .ThenInclude(m => m.Citations)
            .FirstOrDefaultAsync(c => c.Id == id && c.AgentId == _current.Id, ct);

        if (conversation is null) return NotFoundError("Conversation introuvable.");

        var messages = conversation.Messages.Select(Mapping.ToDto).ToList();

        // La trace de raisonnement du vérificateur n'est exposée qu'aux administrateurs.
        if (!_current.IsAdmin)
        {
            messages = messages
                .Select(m => m.CriticalVerification is null
                    ? m
                    : m with { CriticalVerification = m.CriticalVerification with { Trace = null } })
                .ToList();
        }

        return Ok(new ConversationDetailDto(
            conversation.Id.ToString(),
            conversation.Title,
            conversation.CreatedAt,
            conversation.UpdatedAt,
            Mapping.Split(conversation.Scopes),
            messages));
    }

    [HttpPatch("{id:guid}")]
    public async Task<IActionResult> Rename(Guid id, [FromBody] RenameConversationRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Title)) return Validation("Le titre est requis.");

        var conversation = await _db.Conversations
            .FirstOrDefaultAsync(c => c.Id == id && c.AgentId == _current.Id, ct);

        if (conversation is null) return NotFoundError("Conversation introuvable.");

        conversation.Title = request.Title.Trim();
        conversation.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        var count = await _db.Messages.CountAsync(m => m.ConversationId == id, ct);
        return Ok(Mapping.ToDto(conversation, count));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var conversation = await _db.Conversations
            .FirstOrDefaultAsync(c => c.Id == id && c.AgentId == _current.Id, ct);

        if (conversation is null) return NotFoundError("Conversation introuvable.");

        // Les messages et citations suivent en cascade. Le journal d'audit, lui,
        // est immuable : la suppression d'une conversation ne l'affecte pas.
        _db.Conversations.Remove(conversation);
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    /// <summary>Périmètres métier ouverts à l'agent, pour les filtres du composer.</summary>
    [HttpGet("/api/admin/scopes")]
    public async Task<IActionResult> Scopes(CancellationToken ct)
    {
        var allowed = _current.Categories;

        var scopes = await _db.Categories
            .AsNoTracking()
            .Where(c => allowed.Contains(c.Code) && c.GradeMin <= _current.Grade)
            .OrderBy(c => c.Label)
            .Select(c => new ScopeDto(c.Code, c.Label))
            .ToListAsync(ct);

        return Ok(scopes);
    }
}
