using Kalati.Api.Contracts;
using Kalati.Api.Infrastructure;
using Kalati.Domain;
using Kalati.Infrastructure.Persistence;
using Kalati.Infrastructure.Rag;
using Kalati.Infrastructure.Security;
using Kalati.Infrastructure.Voice;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Kalati.Api.Controllers;

[Route("api/auth")]
public class AuthController : KalatiControllerBase
{
    private readonly KalatiDbContext _db;
    private readonly IPasswordHasher _hasher;
    private readonly IJwtTokenService _tokens;
    private readonly ITokenRevocationStore _revocation;
    private readonly ICurrentAgent _current;
    private readonly AuthOptions _options;
    private readonly ILogger<AuthController> _log;

    public AuthController(KalatiDbContext db, IPasswordHasher hasher, IJwtTokenService tokens,
        ITokenRevocationStore revocation, ICurrentAgent current, IOptions<AuthOptions> options,
        ILogger<AuthController> log)
    {
        _db = db;
        _hasher = hasher;
        _tokens = tokens;
        _revocation = revocation;
        _current = current;
        _options = options.Value;
        _log = log;
    }

    /// <summary>Authentification par matricule et mot de passe.</summary>
    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Matricule) || string.IsNullOrWhiteSpace(request.Password))
        {
            return Validation("Matricule et mot de passe sont requis.");
        }

        var agent = await _db.Agents
            .FirstOrDefaultAsync(a => a.Matricule == request.Matricule.Trim(), ct);

        // Message identique dans les deux cas : ne pas révéler l'existence d'un matricule.
        if (agent is null || !_hasher.Verify(agent.PasswordHash, request.Password))
        {
            _log.LogWarning("Échec d'authentification pour le matricule {Matricule}.", request.Matricule);
            return Fail(StatusCodes.Status401Unauthorized, "INVALID_CREDENTIALS",
                "Matricule ou mot de passe incorrect.");
        }

        if (!agent.Enabled)
        {
            return Fail(StatusCodes.Status403Forbidden, "ACCOUNT_DISABLED",
                "Ce compte est désactivé. Contactez la Coordination Informatique.");
        }

        agent.LastLoginAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        var issued = _tokens.Issue(agent);
        var profile = await BuildProfileAsync(agent, ct);

        if (_options.Transport.Equals("cookie", StringComparison.OrdinalIgnoreCase))
        {
            Response.Cookies.Append(_options.CookieName, issued.Token, new CookieOptions
            {
                HttpOnly = true,
                Secure = _options.CookieSecure,
                SameSite = SameSiteMode.Strict,
                Expires = issued.ExpiresAt,
                Path = "/"
            });

            // En transport cookie le jeton n'est pas rendu au client : il ne doit
            // jamais être accessible au JavaScript de la page.
            return Ok(new LoginResponse(null, issued.ExpiresAt, profile));
        }

        return Ok(new LoginResponse(issued.Token, issued.ExpiresAt, profile));
    }

    /// <summary>Profil de l'agent connecté, rejoué au démarrage du frontend.</summary>
    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var agent = await _current.LoadAsync(ct);
        return Ok(await BuildProfileAsync(agent, ct));
    }

    /// <summary>Révoque le jeton courant par son identifiant jti.</summary>
    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        var jti = User.FindFirst("jti")?.Value;
        var expRaw = User.FindFirst("exp")?.Value;

        if (!string.IsNullOrEmpty(jti))
        {
            var expires = long.TryParse(expRaw, out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
                : DateTime.UtcNow.AddHours(_options.AccessTokenHours);

            await _revocation.RevokeAsync(jti, expires, ct);
        }

        if (_options.Transport.Equals("cookie", StringComparison.OrdinalIgnoreCase))
        {
            Response.Cookies.Delete(_options.CookieName);
        }

        return NoContent();
    }

    /// <summary>Consigne l'acceptation du bandeau de transparence IA.</summary>
    [HttpPost("transparency")]
    [Authorize]
    public async Task<IActionResult> AcceptTransparency(CancellationToken ct)
    {
        var agent = await _current.LoadAsync(ct);
        agent.TransparencyAccepted = true;
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    /// <summary>Préférences d'affichage : langue et périmètres par défaut.</summary>
    [HttpPatch("preferences")]
    [Authorize]
    public async Task<IActionResult> Preferences([FromBody] PreferencesRequest request, CancellationToken ct)
    {
        var agent = await _current.LoadAsync(ct);

        if (!string.IsNullOrWhiteSpace(request.Locale))
        {
            if (request.Locale is not ("fr" or "en"))
            {
                return Validation("Langue non prise en charge. Valeurs admises : fr, en.");
            }
            agent.Locale = request.Locale;
        }

        if (request.DefaultScopes is not null)
        {
            // Un périmètre par défaut ne peut pas dépasser les habilitations de l'agent.
            var allowed = agent.CategoryList;
            var kept = request.DefaultScopes
                .Where(s => allowed.Contains(s, StringComparer.OrdinalIgnoreCase))
                .Distinct()
                .ToArray();

            agent.DefaultScopes = string.Join(',', kept);
        }

        await _db.SaveChangesAsync(ct);
        return Ok(await BuildProfileAsync(agent, ct));
    }

    private async Task<AgentProfileDto> BuildProfileAsync(Agent agent, CancellationToken ct)
    {
        var gradeLabel = await _db.Grades
            .Where(g => g.Level == agent.Grade)
            .Select(g => g.Label)
            .FirstOrDefaultAsync(ct) ?? ("Grade " + agent.Grade);

        var departmentLabel = await _db.Departments
            .Where(d => d.Code == agent.Department)
            .Select(d => d.Label)
            .FirstOrDefaultAsync(ct) ?? agent.Department;

        return Mapping.ToProfile(agent, gradeLabel, departmentLabel);
    }
}

/// <summary>Santé des composants, consommée par le bandeau d'état du frontend.</summary>
[Route("api/health")]
public class HealthController : KalatiControllerBase
{
    private readonly KalatiDbContext _db;
    private readonly IRagClient _rag;
    private readonly IVoiceClient _voice;
    private readonly ITokenRevocationStore _revocation;
    private readonly VoiceOptions _voiceOptions;

    public HealthController(KalatiDbContext db, IRagClient rag, IVoiceClient voice,
        ITokenRevocationStore revocation, IOptions<VoiceOptions> voiceOptions)
    {
        _db = db;
        _rag = rag;
        _voice = voice;
        _revocation = revocation;
        _voiceOptions = voiceOptions.Value;
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var components = new Dictionary<string, string>();

        components["database"] = await CanConnectAsync(ct) ? "ok" : "down";
        components["retrieval"] = await _rag.IsHealthyAsync(ct) ? "ok" : "down";
        components["redis"] = _revocation.UsesRedis
            ? (await _revocation.IsHealthyAsync(ct) ? "ok" : "down")
            : "not_configured";
        components["voice"] = !_voiceOptions.Enabled
            ? "disabled"
            : (await _voice.IsHealthyAsync(ct) ? "ok" : "down");

        var status = components.Values.Any(v => v == "down") ? "degraded" : "ok";
        return Ok(new HealthDto(status, components));
    }

    private async Task<bool> CanConnectAsync(CancellationToken ct)
    {
        try
        {
            return await _db.Database.CanConnectAsync(ct);
        }
        catch
        {
            return false;
        }
    }
}
