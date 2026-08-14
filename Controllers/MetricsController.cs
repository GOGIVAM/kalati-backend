using Kalati.Api.Contracts;
using Kalati.Api.Infrastructure;
using Kalati.Domain;
using Kalati.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kalati.Api.Controllers;

/// <summary>
/// Indicateurs d'exploitation, calculés sur le journal d'audit et les messages.
/// Réservés aux auditeurs et administrateurs.
/// </summary>
[Route("api/metrics")]
[Authorize(Roles = KalatiRoles.Auditeur + "," + KalatiRoles.Admin)]
public class MetricsController : KalatiControllerBase
{
    private readonly KalatiDbContext _db;

    public MetricsController(KalatiDbContext db) => _db = db;

    [HttpGet("overview")]
    public async Task<IActionResult> Overview([FromQuery] string range = "30d", CancellationToken ct = default)
    {
        var days = ParseRange(range);
        var since = DateTime.UtcNow.AddDays(-days);
        var previousSince = since.AddDays(-days);

        var current = await _db.AuditEntries.AsNoTracking()
            .Where(e => e.Timestamp >= since).ToListAsync(ct);

        var previous = await _db.AuditEntries.AsNoTracking()
            .Where(e => e.Timestamp >= previousSince && e.Timestamp < since).ToListAsync(ct);

        var messages = await _db.Messages.AsNoTracking()
            .Where(m => m.Role == MessageRole.assistant && m.CreatedAt >= since)
            .Select(m => new
            {
                m.ModelTier, m.Faithfulness, m.AnswerRelevancy,
                m.ContextPrecision, m.ContextRecall
            })
            .ToListAsync(ct);

        var indexedDocuments = await _db.Documents.CountAsync(d => d.Status == IngestionStatus.indexed, ct);
        var activeAgents = await _db.Agents.CountAsync(a => a.Enabled, ct);

        var reasoning = messages.Count(m => m.ModelTier == ModelTier.reasoning);
        var split = messages.Count == 0
            ? new ModelSplitDto(0, 0)
            : new ModelSplitDto(
                Math.Round((double)(messages.Count - reasoning) / messages.Count, 3),
                Math.Round((double)reasoning / messages.Count, 3));

        RagasAveragesDto? ragas = messages.Count == 0
            ? null
            : new RagasAveragesDto(
                Metric(Average(messages.Select(m => m.Faithfulness)), 0),
                Metric(Average(messages.Select(m => m.AnswerRelevancy)), 0),
                Metric(Average(messages.Select(m => m.ContextPrecision)), 0),
                Metric(Average(messages.Select(m => m.ContextRecall)), 0));

        return Ok(new MetricsOverviewDto(
            Metric(current.Count, previous.Count),
            Metric(Rate(current, InteractionOutcome.answered), Rate(previous, InteractionOutcome.answered)),
            Metric(Rate(current, InteractionOutcome.refused), Rate(previous, InteractionOutcome.refused)),
            Metric(Average(current.Select(e => (double?)e.Faithfulness)),
                Average(previous.Select(e => (double?)e.Faithfulness))),
            Metric(Average(current.Select(e => (double?)e.Confidence)),
                Average(previous.Select(e => (double?)e.Confidence))),
            Metric(Average(current.Select(e => (double?)e.LatencyMs)),
                Average(previous.Select(e => (double?)e.LatencyMs))),
            split,
            Metric(indexedDocuments, 0),
            Metric(activeAgents, 0),
            ragas));
    }

    [HttpGet("timeseries")]
    public async Task<IActionResult> TimeSeries([FromQuery] string metric = "questions",
        [FromQuery] string range = "30d", CancellationToken ct = default)
    {
        var days = ParseRange(range);
        var since = DateTime.UtcNow.Date.AddDays(-days);

        var entries = await _db.AuditEntries.AsNoTracking()
            .Where(e => e.Timestamp >= since)
            .Select(e => new { e.Timestamp, e.Outcome, e.Faithfulness, e.Confidence, e.LatencyMs })
            .ToListAsync(ct);

        var grouped = entries.GroupBy(e => DateOnly.FromDateTime(e.Timestamp.Date));

        var points = new List<TimeSeriesPointDto>();
        var unit = "count";

        foreach (var day in grouped.OrderBy(g => g.Key))
        {
            double value;
            switch (metric)
            {
                case "refusalRate":
                    unit = "ratio";
                    value = Math.Round((double)day.Count(e => e.Outcome == InteractionOutcome.refused) / day.Count(), 3);
                    break;
                case "faithfulness":
                    unit = "score";
                    value = Math.Round(day.Average(e => e.Faithfulness), 3);
                    break;
                case "latency":
                    unit = "ms";
                    value = Math.Round(day.Average(e => e.LatencyMs), 0);
                    break;
                default:
                    value = day.Count();
                    break;
            }

            points.Add(new TimeSeriesPointDto(day.Key.ToString("yyyy-MM-dd"), value));
        }

        return Ok(new TimeSeriesDto(metric, unit, points));
    }

    [HttpGet("scopes")]
    public async Task<IActionResult> Scopes([FromQuery] string range = "30d", CancellationToken ct = default)
    {
        var since = DateTime.UtcNow.AddDays(-ParseRange(range));

        // Le journal ne conserve pas la catégorie interrogée, seulement le filtre
        // appliqué : le décompte se fait donc par département émetteur.
        var entries = await _db.AuditEntries.AsNoTracking()
            .Where(e => e.Timestamp >= since)
            .Select(e => new { e.Department, e.Outcome })
            .ToListAsync(ct);

        var result = entries
            .GroupBy(e => e.Department)
            .Select(g => new ScopeMetricDto(
                g.Key,
                g.Count(),
                Math.Round((double)g.Count(e => e.Outcome == InteractionOutcome.refused) / g.Count(), 3)))
            .OrderByDescending(s => s.Questions)
            .ToList();

        return Ok(result);
    }

    [HttpGet("quality-runs")]
    public async Task<IActionResult> QualityRuns([FromQuery] int limit = 12, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 100);

        var runs = await _db.QualityRuns.AsNoTracking()
            .OrderByDescending(r => r.RunAt)
            .Take(limit)
            .ToListAsync(ct);

        return Ok(runs.Select(Mapping.ToDto).ToList());
    }

    private static int ParseRange(string range) => range switch
    {
        "7d" => 7,
        "90d" => 90,
        _ => 30
    };

    private static double Average(IEnumerable<double?> values)
    {
        var kept = values.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return kept.Count == 0 ? 0 : Math.Round(kept.Average(), 3);
    }

    private static double Rate(IReadOnlyCollection<AuditEntry> entries, InteractionOutcome outcome) =>
        entries.Count == 0 ? 0 : Math.Round((double)entries.Count(e => e.Outcome == outcome) / entries.Count, 3);

    /// <summary>Variation relative par rapport à la période précédente.</summary>
    private static MetricDto Metric(double value, double previous)
    {
        var delta = previous == 0 ? 0 : Math.Round((value - previous) / previous, 3);
        return new MetricDto(value, delta);
    }
}
