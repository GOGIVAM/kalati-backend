using Kalati.Api.Contracts;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Kalati.Api.Infrastructure;

/// <summary>
/// Traduit toute exception non gérée en réponse d'erreur du contrat d'API.
/// Le détail technique reste dans les journaux serveur : le client ne reçoit
/// qu'un code, un message et l'identifiant de corrélation.
/// </summary>
public class ApiExceptionHandler : IExceptionHandler
{
    private readonly ILogger<ApiExceptionHandler> _log;

    public ApiExceptionHandler(ILogger<ApiExceptionHandler> log) => _log = log;

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception,
        CancellationToken ct)
    {
        var traceId = context.TraceIdentifier;

        var (status, code, message) = exception switch
        {
            UnauthorizedAccessException => (StatusCodes.Status401Unauthorized, "UNAUTHENTICATED",
                "Authentification requise."),
            KeyNotFoundException => (StatusCodes.Status404NotFound, "NOT_FOUND",
                "Ressource introuvable."),
            ArgumentException ae => (StatusCodes.Status400BadRequest, "VALIDATION_FAILED", ae.Message),
            InvalidOperationException ioe => (StatusCodes.Status409Conflict, "CONFLICT", ioe.Message),
            NotSupportedException nse => (StatusCodes.Status501NotImplemented, "NOT_IMPLEMENTED", nse.Message),
            // 499 : le client a fermé la connexion (convention nginx).
            OperationCanceledException => (499, "CANCELLED", "Requête annulée."),
            _ => (StatusCodes.Status500InternalServerError, "INTERNAL_ERROR",
                "Erreur interne du service KALATI.")
        };

        if (status >= 500)
        {
            _log.LogError(exception, "Erreur non gérée ({TraceId}).", traceId);
        }
        else
        {
            _log.LogWarning("Requête rejetée : {Code} ({TraceId}).", code, traceId);
        }

        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ApiError(code, message, traceId), ct);
        return true;
    }
}

/// <summary>Base des contrôleurs : réponses d'erreur homogènes.</summary>
[ApiController]
public abstract class KalatiControllerBase : ControllerBase
{
    protected IActionResult Fail(int status, string code, string message) =>
        StatusCode(status, new ApiError(code, message, HttpContext.TraceIdentifier));

    protected IActionResult NotFoundError(string message = "Ressource introuvable.") =>
        Fail(StatusCodes.Status404NotFound, "NOT_FOUND", message);

    protected IActionResult Forbidden(string message = "Accès non autorisé.") =>
        Fail(StatusCodes.Status403Forbidden, "FORBIDDEN", message);

    protected IActionResult Validation(string message) =>
        Fail(StatusCodes.Status400BadRequest, "VALIDATION_FAILED", message);
}
