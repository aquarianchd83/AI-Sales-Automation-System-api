using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using WhatsAppSalesAutomation.Application.Common.Exceptions;
using WhatsAppSalesAutomation.Application.ErrorLogs;

namespace WhatsAppSalesAutomation.Api.Middleware;

public class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;

    public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception exception)
        {
            await HandleExceptionAsync(context, exception);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var (statusCode, title, errors) = exception switch
        {
            NotFoundException notFound => (StatusCodes.Status404NotFound, notFound.Message, (IReadOnlyList<string>?)null),
            ConflictException conflict => (StatusCodes.Status409Conflict, conflict.Message, null),
            FeatureDisabledException disabled => (StatusCodes.Status403Forbidden, disabled.Message, null),
            AuthenticationFailedException auth => (StatusCodes.Status401Unauthorized, auth.Message, null),
            StorageUnavailableException storage => (StatusCodes.Status503ServiceUnavailable, storage.Message, null),
            SetupIncompleteException incomplete => (StatusCodes.Status409Conflict, incomplete.Message, null),
            PlanLimitExceededException planLimit => (StatusCodes.Status402PaymentRequired, planLimit.Message, null),
            FluentValidation.ValidationException validation =>
                (StatusCodes.Status400BadRequest, "One or more validation errors occurred.", (IReadOnlyList<string>?)validation.Errors.Select(e => e.ErrorMessage).ToList()),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred.", null)
        };

        // Only unexpected failures get an Error ID: it is shown to the user, written into the log line, and is the key of the row the
        // Error Logs screen shows - so one code takes support from the toast to the stack trace.
        string? errorId = null;
        if (statusCode == StatusCodes.Status500InternalServerError)
        {
            errorId = ErrorCodeGenerator.New();
            _logger.LogError(exception, "Unhandled exception processing {Method} {Path} (Error ID {ErrorId})", context.Request.Method, context.Request.Path, errorId);
        }
        else
            _logger.LogWarning(exception, "Handled exception ({StatusCode}) processing {Method} {Path}", statusCode, context.Request.Method, context.Request.Path);

        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Instance = context.Request.Path
        };

        if (errorId is not null)
            problemDetails.Extensions["errorId"] = errorId;

        if (errors is { Count: > 0 })
            problemDetails.Extensions["errors"] = errors;

        // Not under "errors": clients show that list as the message, and here the message is the title - the outstanding
        // fields are for the setup wizard to point at.
        if (exception is SetupIncompleteException setupIncomplete)
            problemDetails.Extensions["missing"] = setupIncomplete.Missing;

        context.Response.ContentType = "application/problem+json";
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsJsonAsync(problemDetails);
    }
}
