using Kalati.Api.Contracts;
using Kalati.Api.Infrastructure;
using Kalati.Domain;
using Kalati.Infrastructure.Audit;
using Kalati.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kalati.Api.Controllers;

/// <summary>
/// Journal d'audit. Réservé aux auditeurs habilités et aux administrateurs :
/// les empreintes suffisent à la traçabilité, mais leur consultation reste un
/// acte encadré.
/// </summary>
[Route("api/audit")]
[Authorize(Roles = KalatiRoles.Auditeur + "," + KalatiRoles.Admin)]
public class AuditController : KalatiControllerBase
{
    private readonly KalatiDbContext _db;
    private readonly IAuditChainService _audit;

    public AuditController(KalatiDbContext db, IAuditChainService audit)
    {
        _db = db;
        _audit = audit;
    }

    [HttpGet("entries")]
    public async Task<IActionResult> List([FromQuery] DateTime? from, [FromQuery] DateTime? to,
        [FromQuery] string? outcome, [FromQuery] string? department,
        [FromQuery] string? agentHash, [FromQuery] string? model,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var query = _db.AuditEntries.AsNoTracking().AsQueryable();

        if (from.HasValue) query = query.Where(e => e.Timestamp >= from.Value.ToUniversalTime());
        if (to.HasValue) query = query.Where(e => e.Timestamp <= to.Value.ToUniversalTime());

        if (!string.IsNullOrWhiteSpace(outcome) &&
            Enum.TryParse<InteractionOutcome>(outcome, ignoreCase: true, out var parsed))
        {
            query = query.Where(e => e.Outcome == parsed);
        }

        if (!string.IsNullOrWhiteSpace(department))
        {
            query = query.Where(e => e.Department == department);
        }

        if (!string.IsNullOrWhiteSpace(agentHash))
        {
            query = query.Where(e => e.AgentHash == agentHash);
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            query = query.Where(e => EF.Functions.ILike(e.Model, "%" + model.Trim() + "%"));
        }

        var total = await query.CountAsync(ct);

        var items = await query
            .OrderByDescending(e => e.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return Ok(new Paged<AuditEntryDto>(items.Select(Mapping.ToDto).ToList(), page, pageSize, total));
    }

    [HttpGet("entries/{id:long}")]
    public async Task<IActionResult> GetEntry(long id, CancellationToken ct)
    {
        var entry = await _db.AuditEntries.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
        if (entry is null) return NotFoundError("Entrée d'audit introuvable.");
        return Ok(Mapping.ToDto(entry));
    }

    /// <summary>
    /// Recalcule la chaîne d'empreintes sur l'intervalle demandé.
    /// Une rupture désigne la première entrée dont le recalcul diverge.
    /// </summary>
    [HttpPost("verify")]
    public async Task<IActionResult> Verify([FromBody] VerifyChainRequest? request, CancellationToken ct)
    {
        var result = await _audit.VerifyAsync(request?.FromId, request?.ToId, ct);
        return Ok(new ChainVerificationDto(result.Valid, result.CheckedCount,
            result.FirstInvalidId, result.VerifiedAt));
    }

    /// <summary>Export CSV pour transmission à un tiers auditeur.</summary>
    [HttpGet("export")]
    public async Task<IActionResult> Export([FromQuery] DateTime? from, [FromQuery] DateTime? to,
        CancellationToken ct)
    {
        var query = _db.AuditEntries.AsNoTracking().AsQueryable();
        if (from.HasValue) query = query.Where(e => e.Timestamp >= from.Value.ToUniversalTime());
        if (to.HasValue) query = query.Where(e => e.Timestamp <= to.Value.ToUniversalTime());

        var entries = await query.OrderBy(e => e.Id).Take(50_000).ToListAsync(ct);

        var csv = new System.Text.StringBuilder();
        csv.AppendLine("id;timestamp;agent_hash;grade;departement;question_hash;answer_hash;" +
                       "rbac_filter;retrieved;kept;model;confidence;faithfulness;outcome;latency_ms;prev_hash;hash");

        foreach (var e in entries)
        {
            csv.Append(e.Id).Append(';')
               .Append(e.Timestamp.ToString("O")).Append(';')
               .Append(e.AgentHash).Append(';')
               .Append(e.Grade).Append(';')
               .Append(e.Department).Append(';')
               .Append(e.QuestionHash).Append(';')
               .Append(e.AnswerHash).Append(';')
               .Append('"').Append(e.RbacFilter.Replace("\"", "\"\"")).Append('"').Append(';')
               .Append(e.RetrievedCount).Append(';')
               .Append(e.KeptCount).Append(';')
               .Append(e.Model).Append(';')
               .Append(e.Confidence.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
               .Append(e.Faithfulness.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
               .Append(e.Outcome).Append(';')
               .Append(e.LatencyMs).Append(';')
               .Append(e.PrevHash).Append(';')
               .Append(e.Hash).AppendLine();
        }

        var bytes = System.Text.Encoding.UTF8.GetPreamble()
            .Concat(System.Text.Encoding.UTF8.GetBytes(csv.ToString()))
            .ToArray();

        return File(bytes, "text/csv", "kalati-audit-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmm") + ".csv");
    }
}
