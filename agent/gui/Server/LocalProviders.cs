using System.Text.Json;
using System.Text.Json.Serialization;
using Ensemble;
using Microsoft.AspNetCore.Routing;

namespace EnsembleGui;

public static partial class Gui
{
    private static readonly JsonSerializerOptions LocalProviderJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 5
    };

    private static partial void MapLocalProviders(IEndpointRouteBuilder routes, GlobalSettings settings,
        Func<HttpContext, bool> guard, CancellationToken stopping)
    {
        const string route = "/models/local-providers";
        routes.MapGet(route, (HttpContext context) =>
        {
            if (!guard(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try { return Results.Json(settings.LocalProviders()); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException
                or UnauthorizedAccessException or JsonException)
            {
                return Results.Conflict(new { error = "Saved local providers could not be read." });
            }
        });
        routes.MapPost(route, async (HttpContext context) =>
        {
            if (!guard(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
            CancellationToken token = operation.Token;
            const int maximum = 128 * 1024;
            if (context.Request.ContentLength > maximum) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            try
            {
                byte[] body = new byte[maximum + 1];
                int size = await context.Request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, token);
                if (size > maximum) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                var provider = JsonSerializer.Deserialize<LocalProvider>(body.AsSpan(0, size), LocalProviderJson)
                    ?? throw new JsonException();
                token.ThrowIfCancellationRequested();
                return Results.Json(settings.SaveLocalProvider(provider));
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "The local provider form is invalid." });
            }
            catch (ArgumentOutOfRangeException)
            {
                return Results.BadRequest(new { error = "Wake timeout must be between 1 and 600 seconds." });
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = error.Message });
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return Results.Conflict(new { error = "The local provider could not be saved. Check the settings file and provider limits." });
            }
        });
    }
}
