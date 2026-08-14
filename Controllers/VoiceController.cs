using Kalati.Api.Contracts;
using Kalati.Api.Infrastructure;
using Kalati.Domain;
using Kalati.Infrastructure.Persistence;
using Kalati.Infrastructure.Voice;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kalati.Api.Controllers;

/// <summary>
/// Interface vocale. La reconnaissance (Whisper large-v3) et la synthèse
/// (Coqui TTS) tournent sur l'infrastructure CAMRAIL : aucun flux audio ne
/// sort du réseau interne.
/// </summary>
[Route("api/voice")]
[Authorize]
public class VoiceController : KalatiControllerBase
{
    private const long MaxAudioBytes = 25 * 1024 * 1024;

    private readonly IVoiceClient _voice;
    private readonly VoiceOptions _options;
    private readonly KalatiDbContext _db;
    private readonly ICurrentAgent _current;

    public VoiceController(IVoiceClient voice, IOptions<VoiceOptions> options,
        KalatiDbContext db, ICurrentAgent current)
    {
        _voice = voice;
        _options = options.Value;
        _db = db;
        _current = current;
    }

    [HttpPost("transcribe")]
    [RequestSizeLimit(MaxAudioBytes)]
    public async Task<IActionResult> Transcribe([FromForm] IFormFile audio, [FromForm] string? language,
        CancellationToken ct)
    {
        if (!_options.Enabled)
        {
            return Fail(StatusCodes.Status501NotImplemented, "VOICE_DISABLED",
                "L'interface vocale n'est pas déployée sur cette instance.");
        }

        if (audio is null || audio.Length == 0) return Validation("Aucun enregistrement reçu.");
        if (audio.Length > MaxAudioBytes) return Validation("Enregistrement trop volumineux.");

        var locale = language is "en" ? "en" : "fr";

        await using var stream = audio.OpenReadStream();
        var transcription = await _voice.TranscribeAsync(stream, audio.FileName, locale, ct);

        return Ok(new TranscriptionDto(transcription.Text, transcription.DurationMs, transcription.Corrected));
    }

    /// <summary>
    /// Lecture d'une réponse déjà générée et validée.
    /// Une réponse refusée n'est pas synthétisée : la faire lire à voix haute
    /// donnerait au refus l'apparence d'une réponse.
    /// </summary>
    [HttpGet("speak/{messageId:guid}")]
    public async Task<IActionResult> Speak(Guid messageId, CancellationToken ct)
    {
        if (!_options.Enabled)
        {
            return Fail(StatusCodes.Status501NotImplemented, "VOICE_DISABLED",
                "L'interface vocale n'est pas déployée sur cette instance.");
        }

        var message = await _db.Messages
            .AsNoTracking()
            .Where(m => m.Id == messageId && m.Conversation!.AgentId == _current.Id)
            .Select(m => new { m.Content, m.RefusalReason, m.Conversation!.Agent!.Locale })
            .FirstOrDefaultAsync(ct);

        if (message is null) return NotFoundError("Message introuvable.");

        if (message.RefusalReason is not null || string.IsNullOrWhiteSpace(message.Content))
        {
            return Fail(StatusCodes.Status409Conflict, "NOT_SPEAKABLE",
                "Cette réponse n'a pas été restituée et ne peut pas être lue.");
        }

        var (audio, contentType) = await _voice.SynthesizeAsync(message.Content, message.Locale ?? "fr", ct);
        return File(audio, contentType);
    }
}
