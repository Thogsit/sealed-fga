using System;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SealedFga.Exceptions;

namespace SealedFga.Middleware;

/// <summary>
///     Middleware for handling SealedFGA-specific exceptions.
///     Maps custom exceptions to appropriate HTTP responses.
/// </summary>
/// <param name="next">The next middleware in the pipeline.</param>
/// <param name="options">
///     The SealedFGA options; <c>null</c> (direct construction) behaves like the defaults.
/// </param>
/// <param name="logger">Receives the exception detail that is withheld from the response.</param>
public class SealedFgaExceptionHandlerMiddleware(
    RequestDelegate next,
    IOptions<SealedFgaOptions>? options = null,
    ILogger<SealedFgaExceptionHandlerMiddleware>? logger = null
) {
    /// <summary>
    ///     Invokes the middleware to handle exceptions.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task InvokeAsync(HttpContext context) {
        try {
            await next(context);
        } catch (Exception ex) {
            HttpStatusCode? status = ex switch {
                FgaInvalidIdException => HttpStatusCode.BadRequest,
                FgaUnauthenticatedException => HttpStatusCode.Unauthorized,
                FgaForbiddenException => HttpStatusCode.Forbidden,
                FgaEntityNotFoundException => HttpStatusCode.NotFound,
                _ => null,
            };
            if (status is null) {
                // Not ours: rethrow with the original stack trace intact.
                ExceptionDispatchInfo.Capture(ex).Throw();
            }

            await WriteResponseAsync(context, status!.Value, ex);
        }
    }

    /// <summary>
    ///     Writes the status and a plain-text body. The exception message names the caller's OpenFGA
    ///     subject, the relation and the object ID, so it only reaches the client when
    ///     <see cref="SealedFgaOptions.ExposeErrorDetails" /> is on; it is always logged.
    /// </summary>
    private async Task WriteResponseAsync(HttpContext context, HttpStatusCode status, Exception exception) {
        logger?.LogInformation(
            exception,
            "SealedFGA rejected {Method} {Path} with {StatusCode}: {Reason}",
            context.Request.Method,
            context.Request.Path,
            (int) status,
            exception.Message
        );

        context.Response.StatusCode = (int) status;
        context.Response.ContentType = "text/plain";

        var exposeDetails = options?.Value.ExposeErrorDetails ?? false;
        await context.Response.WriteAsync(
            exposeDetails
                ? exception.Message
                : status switch {
                    HttpStatusCode.BadRequest => "Bad Request",
                    HttpStatusCode.Unauthorized => "Unauthorized",
                    HttpStatusCode.Forbidden => "Forbidden",
                    _ => "Not Found",
                }
        );
    }
}
