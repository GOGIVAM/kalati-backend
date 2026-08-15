using Microsoft.AspNetCore.Mvc;

namespace Kalati.Api.Infrastructure;

[ApiController]
public abstract class KalatiControllerBase : ControllerBase
{
    protected IActionResult Validation(string message) =>
        BadRequest(new { code = "VALIDATION_FAILED", message });

    protected IActionResult Fail(int statusCode, string code, string message) =>
        StatusCode(statusCode, new { code, message });

    protected IActionResult NotFoundError(string message) =>
        NotFound(new { code = "NOT_FOUND", message });

    protected IActionResult Forbidden(string code, string message) =>
        StatusCode(StatusCodes.Status403Forbidden, new { code, message });
}
