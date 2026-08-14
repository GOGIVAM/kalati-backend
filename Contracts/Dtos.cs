using Kalati.Domain;

namespace Kalati.Api.Contracts;

/* ---------------------------------------------------------------- enveloppes */

public record ApiError(string Code, string Message, string? TraceId = null,
    Dictionary<string, string>? FieldErrors = null);

public record Paged<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

/* ---------------------------------------------------------------- authentification */

public record LoginRequest(string Matricule, string Password);

public record AgentProfileDto(
    string Id,
    string Matricule,
    string FullName,
    string? Email,
    int Grade,
    string GradeLabel,
    string Department,
    string DepartmentLabel,
    string[] Roles,
    string[] AllowedCategories,
    string Locale,
    bool TransparencyAccepted,
    string[] DefaultScopes,
    DateTime? LastLoginAt);

public record LoginResponse(string? AccessToken, DateTime? ExpiresAt, AgentProfileDto User);

public record PreferencesRequest(string? Locale, string[]? DefaultScopes);

/* ---------------------------------------------------------------- conversations */

public record ConversationDto(
    string Id,
    string Title,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    int MessageCount,
    string[] Scopes);

public record CitationDto(
    string Id,
    string DocumentId,
    string DocumentTitle,
    string? Section,
    string? Article,
    int? Page,
    string? Excerpt,
    double? Score,
    string? Category,
    string? ChunkType,
    bool Superseded);

public record ModelInfoDto(string Id, string Label, string Tier);

public record RagasDto(double? Faithfulness, double? AnswerRelevancy, double? ContextPrecision, double? ContextRecall);

public record RefusalDto(string Reason, double? Faithfulness, double? Confidence, string? Message,
    IReadOnlyList<CitationDto>? NearestSources);

public record VerificationDto(string Model, string Verdict, string? Trace);

public record MessageDto(
    string Id,
    string Role,
    string Content,
    DateTime CreatedAt,
    ModelInfoDto? Model,
    string? QueryClass,
    RagasDto? Ragas,
    VerificationDto? CriticalVerification,
    bool ModelFallback,
    double? Faithfulness,
    double? Confidence,
    int? LatencyMs,
    int? Iterations,
    RefusalDto? Refusal,
    IReadOnlyList<CitationDto> Citations);

public record ConversationDetailDto(
    string Id,
    string Title,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string[] Scopes,
    IReadOnlyList<MessageDto> Messages);

public record CreateConversationRequest(string? Title, string[]? Scopes);

public record RenameConversationRequest(string Title);

/* ---------------------------------------------------------------- chat */

public record AskRequest(string ConversationId, string Question, string[]? Scopes);

public record StopRequest(string MessageId);

public record FeedbackRequest(string Verdict, string? Comment);

/* ---------------------------------------------------------------- documents */

public record DocumentDto(
    string Id,
    string DocId,
    string Title,
    string Reference,
    string Category,
    string? DocumentClass,
    string Department,
    int GradeMin,
    int PageCount,
    string SourceType,
    string? OcrEngine,
    bool Stamped,
    bool HasTables,
    string Status,
    int ChunkCount,
    string Lifecycle,
    string? SupersededBy,
    string? Version,
    DateOnly? EffectiveDate,
    DateTime? IndexedAt,
    DateTime UpdatedAt);

public record IngestionStepDto(string Key, string Label, string Status, DateTime? FinishedAt);

public record IngestionDto(string Status, IReadOnlyList<IngestionStepDto> Steps, string? ErrorMessage);

public record DocumentDetailDto(DocumentDto Document, IngestionDto Ingestion)
{
    public string Id => Document.Id;
}

public record DocumentPageDto(int Page, string Text, string? ImageUrl);

/* ---------------------------------------------------------------- audit */

public record AuditEntryDto(
    long Id,
    DateTime Timestamp,
    string AgentHash,
    int Grade,
    string Department,
    string QuestionHash,
    string AnswerHash,
    string RbacFilter,
    int RetrievedCount,
    int KeptCount,
    string Model,
    double Confidence,
    double Faithfulness,
    string Outcome,
    int LatencyMs,
    string PrevHash,
    string Hash);

public record VerifyChainRequest(long? FromId, long? ToId);

public record ChainVerificationDto(bool Valid, int CheckedCount, long? FirstInvalidId, DateTime VerifiedAt);

/* ---------------------------------------------------------------- administration */

public record ScopeDto(string Code, string Label);

public record AdminAgentDto(
    string Id,
    string Matricule,
    string FullName,
    string? Email,
    int Grade,
    string Department,
    string[] Roles,
    string[] AllowedCategories,
    bool Enabled,
    DateTime? LastLoginAt);

public record CreateAgentRequest(
    string Matricule,
    string FullName,
    string? Email,
    int Grade,
    string Department,
    string[]? Roles,
    string[]? AllowedCategories,
    string? Password);

public record UpdateAgentRequest(
    string? FullName,
    string? Email,
    int? Grade,
    string? Department,
    string[]? Roles,
    string[]? AllowedCategories,
    bool? Enabled);

public record GradeDto(int Level, string Label);

public record DepartmentDto(string Code, string Label);

public record CategoryDto(string Code, string Label, int GradeMin);

/* ---------------------------------------------------------------- indicateurs */

public record MetricDto(double Value, double Delta);

public record ModelSplitDto(double Light, double Reasoning);

public record RagasAveragesDto(MetricDto Faithfulness, MetricDto AnswerRelevancy,
    MetricDto ContextPrecision, MetricDto ContextRecall);

public record MetricsOverviewDto(
    MetricDto Questions,
    MetricDto AnswerRate,
    MetricDto RefusalRate,
    MetricDto AvgFaithfulness,
    MetricDto AvgConfidence,
    MetricDto AvgLatencyMs,
    ModelSplitDto ModelSplit,
    MetricDto IndexedDocuments,
    MetricDto ActiveAgents,
    RagasAveragesDto? Ragas);

public record TimeSeriesPointDto(string T, double V);

public record TimeSeriesDto(string Metric, string Unit, IReadOnlyList<TimeSeriesPointDto> Points);

public record ScopeMetricDto(string Code, int Questions, double RefusalRate);

public record QualityRunDto(
    string Id,
    DateTime RunAt,
    string Trigger,
    int QuestionCount,
    double Faithfulness,
    double AnswerRelevancy,
    double ContextPrecision,
    double ContextRecall,
    double? AresDivergence,
    string Status);

/* ---------------------------------------------------------------- santé */

public record HealthDto(string Status, Dictionary<string, string> Components);

/* ---------------------------------------------------------------- voix */

public record TranscriptionDto(string Text, int DurationMs, bool Corrected);

/* ---------------------------------------------------------------- projections */

public static class Mapping
{
    public static AgentProfileDto ToProfile(Agent agent, string gradeLabel, string departmentLabel) => new(
        agent.Id.ToString(),
        agent.Matricule,
        agent.FullName,
        agent.Email,
        agent.Grade,
        gradeLabel,
        agent.Department,
        departmentLabel,
        agent.RoleList,
        agent.CategoryList,
        agent.Locale,
        agent.TransparencyAccepted,
        agent.DefaultScopeList,
        agent.LastLoginAt);

    public static ConversationDto ToDto(Conversation conversation, int messageCount) => new(
        conversation.Id.ToString(),
        conversation.Title,
        conversation.CreatedAt,
        conversation.UpdatedAt,
        messageCount,
        Split(conversation.Scopes));

    public static CitationDto ToDto(CitationEntity citation) => new(
        citation.Id.ToString(),
        citation.DocumentId?.ToString() ?? string.Empty,
        citation.DocumentTitle,
        citation.Section,
        citation.Article,
        citation.Page,
        citation.Excerpt,
        citation.Score,
        citation.Category,
        citation.ChunkType?.ToString(),
        citation.Superseded);

    public static MessageDto ToDto(Message message)
    {
        var cited = message.Citations.Where(c => !c.IsNearest).OrderBy(c => c.Order).Select(ToDto).ToList();
        var nearest = message.Citations.Where(c => c.IsNearest).OrderBy(c => c.Order).Select(ToDto).ToList();

        ModelInfoDto? model = message.ModelId is null
            ? null
            : new ModelInfoDto(message.ModelId, message.ModelLabel ?? message.ModelId,
                (message.ModelTier ?? Domain.ModelTier.light).ToString());

        RagasDto? ragas = message.Faithfulness is null && message.AnswerRelevancy is null
            ? null
            : new RagasDto(message.Faithfulness, message.AnswerRelevancy,
                message.ContextPrecision, message.ContextRecall);

        RefusalDto? refusal = message.RefusalReason is null
            ? null
            : new RefusalDto(message.RefusalReason.Value.ToString(), message.Faithfulness,
                message.Confidence, message.RefusalMessage, nearest.Count == 0 ? null : nearest);

        VerificationDto? verification = message.VerificationModel is null
            ? null
            : new VerificationDto(message.VerificationModel,
                (message.VerificationVerdict ?? Domain.VerificationVerdict.confirmed).ToString(),
                message.VerificationTrace);

        return new MessageDto(
            message.Id.ToString(),
            message.Role.ToString(),
            message.Content,
            message.CreatedAt,
            model,
            message.QueryClass?.ToString(),
            ragas,
            verification,
            message.ModelFallback,
            message.Faithfulness,
            message.Confidence,
            message.LatencyMs,
            message.Iterations,
            refusal,
            cited);
    }

    public static DocumentDto ToDto(DocumentEntity d) => new(
        d.Id.ToString(),
        d.DocId,
        d.Title,
        d.Reference,
        d.Category,
        d.DocumentClass?.ToString(),
        d.Department,
        d.GradeMin,
        d.PageCount,
        d.SourceType.ToString(),
        d.OcrEngine == OcrEngine.None ? null : d.OcrEngine.ToString().Replace('_', '-'),
        d.Stamped,
        d.HasTables,
        d.Status.ToString(),
        d.ChunkCount,
        d.Lifecycle.ToString(),
        d.SupersededByDocId,
        d.Version,
        d.EffectiveDate,
        d.IndexedAt,
        d.UpdatedAt);

    public static AuditEntryDto ToDto(AuditEntry e) => new(
        e.Id, e.Timestamp, e.AgentHash, e.Grade, e.Department, e.QuestionHash, e.AnswerHash,
        e.RbacFilter, e.RetrievedCount, e.KeptCount, e.Model, e.Confidence, e.Faithfulness,
        e.Outcome.ToString(), e.LatencyMs, e.PrevHash, e.Hash);

    public static AdminAgentDto ToAdminDto(Agent a) => new(
        a.Id.ToString(), a.Matricule, a.FullName, a.Email, a.Grade, a.Department,
        a.RoleList, a.CategoryList, a.Enabled, a.LastLoginAt);

    public static QualityRunDto ToDto(QualityRun r) => new(
        r.Id.ToString(), r.RunAt, r.Trigger.ToString(), r.QuestionCount,
        r.Faithfulness, r.AnswerRelevancy, r.ContextPrecision, r.ContextRecall,
        r.AresDivergence, r.Status.ToString());

    public static string[] Split(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
