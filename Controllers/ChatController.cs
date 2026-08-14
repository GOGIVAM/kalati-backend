using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Kalati.Api.Contracts;
using Kalati.Api.Infrastructure;
using Kalati.Domain;
using Kalati.Infrastructure.Audit;
using Kalati.Infrastructure.Persistence;
using Kalati.Infrastructure.Rag;
using Kalati.Infrastructure.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kalati.Api.Controllers;

[Route("api/chat")]
[Authorize]
public class ChatController : KalatiControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Générations en cours, par identifiant de message. Permet l'arrêt manuel
    /// demandé depuis l'interface.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, CancellationTokenSource> Running = new();

    private readonly KalatiDbContext _db;
    private readonly ICurrentAgent _current;
    private readonly IRagClient _rag;
    private readonly IRbacFilterBuilder _rbac;
    private readonly IAuditChainService _audit;
    private readonly ILogger<ChatController> _log;

    public ChatController(KalatiDbContext db, ICurrentAgent current, IRagClient rag,
        IRbacFilterBuilder rbac, IAuditChainService audit, ILogger<ChatController> log)
    {
        _db = db;
        _current = current;
        _rag = rag;
        _rbac = rbac;
        _audit = audit;
        _log = log;
    }

    /// <summary>
    /// Pose une question et diffuse la réponse en Server-Sent Events.
    ///
    /// Le filtre RBAC est construit à partir des claims du jeton : les périmètres
    /// transmis par le client ne peuvent que restreindre l'accès, jamais l'étendre.
    /// Chaque interaction, y compris un refus ou une erreur, est consignée dans le
    /// journal chaîné.
    /// </summary>
    [HttpPost("ask")]
    public async Task Ask([FromBody] AskRequest request, CancellationToken ct)
    {
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        if (string.IsNullOrWhiteSpace(request.Question))
        {
            await WriteAsync(new { type = "error", code = "VALIDATION_FAILED", message = "La question est vide." }, ct);
            return;
        }

        if (!Guid.TryParse(request.ConversationId, out var conversationId))
        {
            await WriteAsync(new { type = "error", code = "VALIDATION_FAILED", message = "Conversation invalide." }, ct);
            return;
        }

        var agent = await _current.LoadAsync(ct);

        var conversation = await _db.Conversations
            .FirstOrDefaultAsync(c => c.Id == conversationId && c.AgentId == agent.Id, ct);

        if (conversation is null)
        {
            await WriteAsync(new { type = "error", code = "NOT_FOUND", message = "Conversation introuvable." }, ct);
            return;
        }

        var started = DateTime.UtcNow;

        // Question de l'agent, persistée avant génération : l'historique reste
        // cohérent même si la génération échoue.
        var question = new Message
        {
            ConversationId = conversation.Id,
            Role = MessageRole.user,
            Content = request.Question.Trim()
        };

        var answer = new Message
        {
            ConversationId = conversation.Id,
            Role = MessageRole.assistant,
            Content = string.Empty
        };

        _db.Messages.AddRange(question, answer);

        if (conversation.Title == "Nouvelle conversation")
        {
            conversation.Title = Summarize(question.Content);
        }
        conversation.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        var requestedScopes = request.Scopes ?? Mapping.Split(conversation.Scopes);
        var filter = _rbac.Build(agent.Grade, agent.Department, agent.CategoryList, requestedScopes);

        // Aucun périmètre commun : la recherche n'a rien à interroger.
        if (filter.Categories.Count == 0)
        {
            await WriteAsync(new
            {
                type = "accepted",
                messageId = answer.Id.ToString(),
                conversationId = conversation.Id.ToString(),
                queryClass = QueryClass.single_hop.ToString()
            }, ct);

            await WriteAsync(new
            {
                type = "refusal",
                reason = RefusalReason.not_authorised.ToString()
            }, ct);

            answer.RefusalReason = RefusalReason.not_authorised;
            answer.LatencyMs = (int)(DateTime.UtcNow - started).TotalMilliseconds;
            await _db.SaveChangesAsync(ct);

            await AppendAuditAsync(agent, question.Content, string.Empty, filter, 0, 0,
                "none", 0, 0, InteractionOutcome.refused, answer.LatencyMs.Value, ct);

            await WriteAsync(new { type = "done", latencyMs = answer.LatencyMs }, ct);
            return;
        }

        var history = await _db.Messages
            .AsNoTracking()
            .Where(m => m.ConversationId == conversation.Id && m.Id != question.Id && m.Id != answer.Id)
            .OrderByDescending(m => m.CreatedAt)
            .Take(8)
            .Select(m => new RagHistoryTurn(m.Role.ToString(), m.Content))
            .ToListAsync(ct);

        history.Reverse();

        var ragRequest = new RagRequest(
            question.Content,
            conversation.Id.ToString(),
            history,
            new RagRbac(filter.GradeMax, filter.Departments, filter.Categories, filter.Status),
            agent.Locale);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Running[answer.Id] = linked;

        var builder = new StringBuilder();
        var outcome = InteractionOutcome.answered;
        var retrieved = 0;
        var kept = 0;
        var modelName = "unknown";

        await WriteAsync(new
        {
            type = "accepted",
            messageId = answer.Id.ToString(),
            conversationId = conversation.Id.ToString()
        }, ct);

        try
        {
            await foreach (var evt in _rag.AskAsync(ragRequest, linked.Token))
            {
                switch (evt)
                {
                    case RagEvent.Accepted accepted:
                        answer.QueryClass = accepted.QueryClass;
                        await WriteAsync(new
                        {
                            type = "accepted",
                            messageId = answer.Id.ToString(),
                            conversationId = conversation.Id.ToString(),
                            queryClass = accepted.QueryClass.ToString()
                        }, ct);
                        break;

                    case RagEvent.Stage stage:
                        await WriteAsync(new { type = "stage", stage = stage.Name, iteration = stage.Iteration }, ct);
                        break;

                    case RagEvent.Citations citations:
                        kept = citations.Items.Count;
                        PersistCitations(answer, citations.Items, isNearest: false);
                        await WriteAsync(new
                        {
                            type = "citations",
                            citations = answer.Citations
                                .Where(c => !c.IsNearest)
                                .OrderBy(c => c.Order)
                                .Select(Mapping.ToDto)
                        }, ct);
                        break;

                    case RagEvent.Token token:
                        builder.Append(token.Text);
                        await WriteAsync(new { type = "token", text = token.Text }, ct);
                        break;

                    case RagEvent.Refusal refusal:
                        outcome = InteractionOutcome.refused;
                        builder.Clear();
                        answer.RefusalReason = refusal.Reason;
                        answer.RefusalMessage = refusal.Message;
                        answer.Faithfulness = refusal.Faithfulness;
                        answer.Confidence = refusal.Confidence;

                        // Les passages les plus proches orientent l'agent ; le texte
                        // écarté par le gate n'est jamais transmis.
                        if (refusal.NearestSources is { Count: > 0 })
                        {
                            PersistCitations(answer, refusal.NearestSources, isNearest: true);
                        }

                        await WriteAsync(new
                        {
                            type = "refusal",
                            reason = refusal.Reason.ToString(),
                            faithfulness = refusal.Faithfulness,
                            confidence = refusal.Confidence,
                            message = refusal.Message,
                            nearestSources = answer.Citations
                                .Where(c => c.IsNearest)
                                .OrderBy(c => c.Order)
                                .Select(Mapping.ToDto)
                        }, ct);
                        break;

                    case RagEvent.Done done:
                        retrieved = done.RetrievedCount;
                        if (done.KeptCount > 0) kept = done.KeptCount;

                        if (done.Model is not null)
                        {
                            answer.ModelId = done.Model.Id;
                            answer.ModelLabel = done.Model.Label;
                            answer.ModelTier = done.Model.Tier;
                            modelName = done.Model.Id;
                        }

                        answer.QueryClass ??= done.QueryClass;
                        answer.ModelFallback = done.ModelFallback;
                        answer.Faithfulness ??= done.Faithfulness;
                        answer.Confidence ??= done.Confidence;
                        answer.LatencyMs = done.LatencyMs ?? (int)(DateTime.UtcNow - started).TotalMilliseconds;
                        answer.Iterations = done.Iterations;

                        if (done.Ragas is not null)
                        {
                            answer.Faithfulness = done.Ragas.Faithfulness ?? answer.Faithfulness;
                            answer.AnswerRelevancy = done.Ragas.AnswerRelevancy;
                            answer.ContextPrecision = done.Ragas.ContextPrecision;
                            answer.ContextRecall = done.Ragas.ContextRecall;
                        }

                        if (done.Verification is not null)
                        {
                            answer.VerificationModel = done.Verification.Model;
                            answer.VerificationVerdict = done.Verification.Verdict;
                            answer.VerificationTrace = done.Verification.Trace;
                        }

                        await WriteAsync(new
                        {
                            type = "done",
                            model = done.Model is null
                                ? null
                                : new { id = done.Model.Id, label = done.Model.Label, tier = done.Model.Tier.ToString() },
                            queryClass = answer.QueryClass?.ToString(),
                            ragas = done.Ragas is null
                                ? null
                                : new
                                {
                                    faithfulness = done.Ragas.Faithfulness,
                                    answerRelevancy = done.Ragas.AnswerRelevancy,
                                    contextPrecision = done.Ragas.ContextPrecision,
                                    contextRecall = done.Ragas.ContextRecall
                                },
                            // La trace de raisonnement reste réservée aux administrateurs.
                            criticalVerification = done.Verification is null
                                ? null
                                : new
                                {
                                    model = done.Verification.Model,
                                    verdict = done.Verification.Verdict.ToString(),
                                    trace = _current.IsAdmin ? done.Verification.Trace : null
                                },
                            modelFallback = done.ModelFallback,
                            faithfulness = answer.Faithfulness,
                            confidence = answer.Confidence,
                            latencyMs = answer.LatencyMs,
                            iterations = answer.Iterations
                        }, ct);
                        break;

                    case RagEvent.Failure failure:
                        outcome = InteractionOutcome.error;
                        await WriteAsync(new { type = "error", code = failure.Code, message = failure.Message }, ct);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Arrêt demandé par l'agent : le texte déjà produit est conservé.
            answer.Cancelled = true;
            outcome = InteractionOutcome.error;
            _log.LogInformation("Génération interrompue pour le message {MessageId}.", answer.Id);
        }
        catch (Exception ex)
        {
            outcome = InteractionOutcome.error;
            _log.LogError(ex, "Échec de génération pour le message {MessageId}.", answer.Id);
            await WriteAsync(new
            {
                type = "error",
                code = "GENERATION_FAILED",
                message = "La génération a échoué. Réessayez ou contactez la Coordination Informatique."
            }, CancellationToken.None);
        }
        finally
        {
            Running.TryRemove(answer.Id, out _);
        }

        answer.Content = builder.ToString();
        answer.LatencyMs ??= (int)(DateTime.UtcNow - started).TotalMilliseconds;
        conversation.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(CancellationToken.None);

        await AppendAuditAsync(agent, question.Content, answer.Content, filter, retrieved, kept,
            modelName, answer.Confidence ?? 0, answer.Faithfulness ?? 0, outcome,
            answer.LatencyMs ?? 0, CancellationToken.None);
    }

    /// <summary>Interrompt une génération en cours.</summary>
    [HttpPost("stop")]
    public IActionResult Stop([FromBody] StopRequest request)
    {
        if (!Guid.TryParse(request.MessageId, out var id)) return Validation("Identifiant de message invalide.");

        if (Running.TryGetValue(id, out var source))
        {
            source.Cancel();
            return NoContent();
        }

        // Génération déjà terminée : rien à interrompre, ce n'est pas une erreur.
        return NoContent();
    }

    /// <summary>Retour de l'agent sur une réponse, pour le suivi qualité.</summary>
    [HttpPost("messages/{id:guid}/feedback")]
    public async Task<IActionResult> Feedback(Guid id, [FromBody] FeedbackRequest request, CancellationToken ct)
    {
        if (request.Verdict is not ("useful" or "not_useful"))
        {
            return Validation("Verdict non reconnu. Valeurs admises : useful, not_useful.");
        }

        var owns = await _db.Messages
            .AnyAsync(m => m.Id == id && m.Conversation!.AgentId == _current.Id, ct);

        if (!owns) return NotFoundError("Message introuvable.");

        _db.Feedback.Add(new MessageFeedback
        {
            MessageId = id,
            AgentId = _current.Id,
            Verdict = request.Verdict,
            Comment = request.Comment
        });

        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    private void PersistCitations(Message message, IReadOnlyList<RagCitation> citations, bool isNearest)
    {
        var order = message.Citations.Count;

        foreach (var citation in citations)
        {
            Guid? documentId = Guid.TryParse(citation.DocumentId, out var parsed) ? parsed : null;

            message.Citations.Add(new CitationEntity
            {
                MessageId = message.Id,
                DocumentId = documentId,
                DocumentTitle = citation.DocumentTitle,
                Section = citation.Section,
                Article = citation.Article,
                Page = citation.Page,
                Excerpt = citation.Excerpt,
                Score = citation.Score,
                Category = citation.Category,
                ChunkType = citation.ChunkType,
                Superseded = citation.Superseded,
                IsNearest = isNearest,
                Order = order++
            });
        }
    }

    private async Task AppendAuditAsync(Agent agent, string question, string answer, RbacFilter filter,
        int retrieved, int kept, string model, double confidence, double faithfulness,
        InteractionOutcome outcome, int latencyMs, CancellationToken ct)
    {
        await _audit.AppendAsync(new AuditDraft(
            agent.Matricule, agent.Grade, agent.Department, question, answer,
            filter.ToAuditString(), retrieved, kept, model, confidence, faithfulness,
            outcome, latencyMs), ct);
    }

    private static string Summarize(string question)
    {
        var trimmed = question.Trim();
        return trimmed.Length <= 72 ? trimmed : trimmed[..69].TrimEnd() + "…";
    }

    private async Task WriteAsync(object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, Json);
        await Response.WriteAsync("data: " + json + "\n\n", ct);
        await Response.Body.FlushAsync(ct);
    }
}
