using System.Security.Claims;
using Kalati.Domain;
using Kalati.Infrastructure.Persistence;
using Kalati.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Kalati.Api.Infrastructure;

/// <summary>
/// Accès à l'agent appelant, reconstruit depuis les claims du jeton vérifié.
///
/// Toute décision d'habilitation part d'ici, jamais du corps de la requête :
/// le client ne peut donc pas s'attribuer un grade ou un périmètre.
/// </summary>
public interface ICurrentAgent
{
    Guid Id { get; }
    string Matricule { get; }
    int Grade { get; }
    string Department { get; }
    string[] Roles { get; }
    string[] Categories { get; }
    bool IsAdmin { get; }
    bool IsAuditor { get; }
    Task<Agent> LoadAsync(CancellationToken ct = default);
}

public class CurrentAgent : ICurrentAgent
{
    private readonly ClaimsPrincipal _user;
    private readonly KalatiDbContext _db;

    public CurrentAgent(IHttpContextAccessor accessor, KalatiDbContext db)
    {
        _user = accessor.HttpContext?.User ?? new ClaimsPrincipal();
        _db = db;
    }

    public Guid Id => Guid.TryParse(_user.FindFirst(JwtTokenService.ClaimAgentId)?.Value, out var id)
        ? id
        : Guid.Empty;

    public string Matricule => _user.FindFirst("sub")?.Value ?? string.Empty;

    public int Grade => int.TryParse(_user.FindFirst(JwtTokenService.ClaimGrade)?.Value, out var g) ? g : 0;

    public string Department => _user.FindFirst(JwtTokenService.ClaimDepartment)?.Value ?? string.Empty;

    public string[] Roles => _user.FindAll(JwtTokenService.ClaimRoles).Select(c => c.Value).ToArray();

    public string[] Categories => _user.FindAll(JwtTokenService.ClaimScope).Select(c => c.Value).ToArray();

    public bool IsAdmin => Roles.Contains(KalatiRoles.Admin);

    public bool IsAuditor => Roles.Contains(KalatiRoles.Auditeur) || IsAdmin;

    public async Task<Agent> LoadAsync(CancellationToken ct = default)
    {
        var agent = await _db.Agents.FirstOrDefaultAsync(a => a.Id == Id, ct);
        return agent ?? throw new UnauthorizedAccessException("Agent introuvable.");
    }
}
