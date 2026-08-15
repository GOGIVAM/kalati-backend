using Kalati.Api.Contracts;
using Kalati.Domain;
using Kalati.Api.Infrastructure;
using Kalati.Infrastructure.Persistence;
using Kalati.Infrastructure.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Kalati.Api.Controllers;

/// <summary>
/// Administration des comptes et des référentiels. Réservée au rôle ADMIN,
/// c'est-à-dire à la Coordination Informatique.
/// </summary>
[Route("api/admin")]
[Authorize(Roles = KalatiRoles.Admin)]
public class AdminController : KalatiControllerBase
{
    private readonly KalatiDbContext _db;
    private readonly IPasswordHasher _hasher;
    private readonly ILogger<AdminController> _log;

    public AdminController(KalatiDbContext db, IPasswordHasher hasher, ILogger<AdminController> log)
    {
        _db = db;
        _hasher = hasher;
        _log = log;
    }

    [HttpGet("agents")]
    public async Task<IActionResult> Agents([FromQuery] string? search, [FromQuery] string? department,
        [FromQuery] int? grade, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _db.Agents.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(a =>
                EF.Functions.ILike(a.Matricule, "%" + term + "%") ||
                EF.Functions.ILike(a.FullName, "%" + term + "%"));
        }

        if (!string.IsNullOrWhiteSpace(department))
        {
            query = query.Where(a => a.Department == department);
        }

        if (grade.HasValue)
        {
            query = query.Where(a => a.Grade == grade.Value);
        }

        var total = await query.CountAsync(ct);

        var items = await query
            .OrderBy(a => a.Matricule)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return Ok(new Paged<AdminAgentDto>(items.Select(Mapping.ToAdminDto).ToList(), page, pageSize, total));
    }

    [HttpPost("agents")]
    public async Task<IActionResult> CreateAgent([FromBody] CreateAgentRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Matricule) || string.IsNullOrWhiteSpace(request.FullName))
        {
            return Validation("Matricule et nom complet sont requis.");
        }

        var matricule = request.Matricule.Trim();

        if (await _db.Agents.AnyAsync(a => a.Matricule == matricule, ct))
        {
            return Fail(StatusCodes.Status409Conflict, "MATRICULE_TAKEN", "Ce matricule existe déjà.");
        }

        if (!await _db.Departments.AnyAsync(d => d.Code == request.Department, ct))
        {
            return Validation("Département inconnu.");
        }

        var validCategories = await _db.Categories.Select(c => c.Code).ToListAsync(ct);
        var categories = (request.AllowedCategories ?? Array.Empty<string>())
            .Where(c => validCategories.Contains(c))
            .Distinct()
            .ToArray();

        var roles = (request.Roles is { Length: > 0 } ? request.Roles : new[] { KalatiRoles.Agent })
            .Where(r => r is KalatiRoles.Agent or KalatiRoles.Auditeur or KalatiRoles.Admin)
            .Distinct()
            .ToArray();

        // Mot de passe provisoire si non fourni : l'agent devra le changer.
        var provisional = string.IsNullOrWhiteSpace(request.Password);
        var password = provisional ? GenerateProvisional() : request.Password!;

        var agent = new Agent
        {
            Matricule = matricule,
            FullName = request.FullName.Trim(),
            Email = request.Email?.Trim(),
            Grade = request.Grade,
            Department = request.Department,
            Roles = string.Join(',', roles),
            AllowedCategories = string.Join(',', categories),
            PasswordHash = _hasher.Hash(password),
            MustChangePassword = provisional
        };

        _db.Agents.Add(agent);
        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Compte {Matricule} créé.", agent.Matricule);

        // Le mot de passe provisoire est renvoyé une seule fois, à la création,
        // pour transmission hors bande à l'agent.
        return Created("/api/admin/agents/" + agent.Id, new
        {
            agent = Mapping.ToAdminDto(agent),
            provisionalPassword = provisional ? password : null
        });
    }

    [HttpPatch("agents/{id:guid}")]
    public async Task<IActionResult> UpdateAgent(Guid id, [FromBody] UpdateAgentRequest request,
        CancellationToken ct)
    {
        var agent = await _db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (agent is null) return NotFoundError("Agent introuvable.");

        if (!string.IsNullOrWhiteSpace(request.FullName)) agent.FullName = request.FullName.Trim();
        if (request.Email is not null) agent.Email = request.Email.Trim();
        if (request.Grade.HasValue) agent.Grade = request.Grade.Value;

        if (!string.IsNullOrWhiteSpace(request.Department))
        {
            if (!await _db.Departments.AnyAsync(d => d.Code == request.Department, ct))
            {
                return Validation("Département inconnu.");
            }
            agent.Department = request.Department;
        }

        if (request.Roles is not null)
        {
            var roles = request.Roles
                .Where(r => r is KalatiRoles.Agent or KalatiRoles.Auditeur or KalatiRoles.Admin)
                .Distinct()
                .ToArray();

            if (roles.Length == 0) return Validation("Au moins un rôle est requis.");
            agent.Roles = string.Join(',', roles);
        }

        if (request.AllowedCategories is not null)
        {
            var validCategories = await _db.Categories.Select(c => c.Code).ToListAsync(ct);
            agent.AllowedCategories = string.Join(',',
                request.AllowedCategories.Where(c => validCategories.Contains(c)).Distinct());
        }

        if (request.Enabled.HasValue) agent.Enabled = request.Enabled.Value;

        await _db.SaveChangesAsync(ct);

        // Note : les jetons déjà émis conservent les anciens claims jusqu'à
        // expiration. Pour un retrait d'habilitation immédiat, désactiver le
        // compte et révoquer la session côté Redis.
        return Ok(Mapping.ToAdminDto(agent));
    }

    [HttpPost("agents/{id:guid}/disable")]
    public async Task<IActionResult> DisableAgent(Guid id, CancellationToken ct)
    {
        var agent = await _db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (agent is null) return NotFoundError("Agent introuvable.");
        agent.Enabled = false;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Compte {Matricule} désactivé.", agent.Matricule);
        return NoContent();
    }

    [HttpPost("agents/{id:guid}/reset-password")]
    public async Task<IActionResult> ResetPassword(Guid id, CancellationToken ct)
    {
        var agent = await _db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (agent is null) return NotFoundError("Agent introuvable.");

        var password = GenerateProvisional();
        agent.PasswordHash = _hasher.Hash(password);
        agent.MustChangePassword = true;
        await _db.SaveChangesAsync(ct);

        _log.LogInformation("Mot de passe réinitialisé pour {Matricule}.", agent.Matricule);
        return Ok(new { provisionalPassword = password });
    }

    [HttpGet("grades")]
    public async Task<IActionResult> Grades(CancellationToken ct) =>
        Ok(await _db.Grades.AsNoTracking().OrderBy(g => g.Level)
            .Select(g => new GradeDto(g.Level, g.Label)).ToListAsync(ct));

    [HttpPost("grades")]
    public async Task<IActionResult> CreateGrade([FromBody] GradeDto dto, CancellationToken ct)
    {
        if (await _db.Grades.AnyAsync(g => g.Level == dto.Level, ct))
            return Fail(StatusCodes.Status409Conflict, "GRADE_EXISTS", "Ce niveau existe déjà.");
        _db.Grades.Add(new Grade { Level = dto.Level, Label = dto.Label });
        await _db.SaveChangesAsync(ct);
        return Created($"/api/admin/grades", dto);
    }

    [HttpGet("departments")]
    public async Task<IActionResult> Departments(CancellationToken ct) =>
        Ok(await _db.Departments.AsNoTracking().OrderBy(d => d.Label)
            .Select(d => new DepartmentDto(d.Code, d.Label)).ToListAsync(ct));

    [HttpPost("departments")]
    public async Task<IActionResult> CreateDepartment([FromBody] DepartmentDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Code) || string.IsNullOrWhiteSpace(dto.Label))
            return Validation("Code et libellé sont requis.");
        if (await _db.Departments.AnyAsync(d => d.Code == dto.Code, ct))
            return Fail(StatusCodes.Status409Conflict, "DEPT_EXISTS", "Ce département existe déjà.");
        _db.Departments.Add(new Department { Code = dto.Code.ToUpperInvariant(), Label = dto.Label });
        await _db.SaveChangesAsync(ct);
        return Created($"/api/admin/departments", dto);
    }

    [HttpGet("categories")]
    public async Task<IActionResult> Categories(CancellationToken ct) =>
        Ok(await _db.Categories.AsNoTracking().OrderBy(c => c.Label)
            .Select(c => new CategoryDto(c.Code, c.Label, c.GradeMin)).ToListAsync(ct));

    [HttpPost("categories")]
    public async Task<IActionResult> CreateCategory([FromBody] CategoryDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Code) || string.IsNullOrWhiteSpace(dto.Label))
            return Validation("Code et libellé sont requis.");
        if (await _db.Categories.AnyAsync(c => c.Code == dto.Code, ct))
            return Fail(StatusCodes.Status409Conflict, "CATEGORY_EXISTS", "Cette catégorie existe déjà.");
        _db.Categories.Add(new DocumentCategory { Code = dto.Code.ToUpperInvariant(), Label = dto.Label, GradeMin = dto.GradeMin });
        await _db.SaveChangesAsync(ct);
        return Created($"/api/admin/categories", dto);
    }

    private static string GenerateProvisional()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789";
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(14);
        return new string(bytes.Select(b => alphabet[b % alphabet.Length]).ToArray()) + "!7";
    }
}
