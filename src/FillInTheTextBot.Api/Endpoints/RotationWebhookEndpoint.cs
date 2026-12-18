using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using FillInTheTextBot.Services.Configuration;
using FillInTheTextBot.Services.Rotation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace FillInTheTextBot.Api.Endpoints;

internal static class RotationWebhookEndpoint
{
    private const string SignaturePrefix = "sha256=";

    public static void MapRotationWebhook(this WebApplication app)
    {
        var configuration = app.Services.GetRequiredService<RotationConfiguration>();
        if (configuration.Enabled && !string.IsNullOrEmpty(configuration.GitHubWebhookSecret))
        {
            app.MapPost("/admin/rotation/refresh", HandleAsync);
        }
    }

    private static async Task<IResult> HandleAsync(HttpRequest request, RotationConfiguration configuration,
        RotationRefreshService refresh, CancellationToken cancellationToken)
    {
        var signature = request.Headers["X-Hub-Signature-256"].ToString();
        var providedHash = new byte[32];
        if (signature.Length != SignaturePrefix.Length + providedHash.Length * 2
            || !signature.StartsWith(SignaturePrefix, StringComparison.Ordinal)
            || Convert.FromHexString(signature.AsSpan(SignaturePrefix.Length), providedHash, out _, out _) != OperationStatus.Done)
        {
            return Results.Unauthorized();
        }

        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, cancellationToken);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(configuration.GitHubWebhookSecret),
            body.GetBuffer().AsSpan(0, (int)body.Length));
        if (!CryptographicOperations.FixedTimeEquals(providedHash, hash))
        {
            return Results.Unauthorized();
        }

        if (request.Headers["X-GitHub-Event"].ToString() != "push")
        {
            return Results.NoContent();
        }

        PushEvent push;
        try
        {
            body.Position = 0;
            push = await JsonSerializer.DeserializeAsync<PushEvent>(body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        if (push is null || push.Ref != "refs/heads/master" || push.Deleted)
        {
            return Results.NoContent();
        }

        refresh.RequestRefresh();
        return Results.Accepted();
    }

    private sealed record PushEvent(
        [property: JsonPropertyName("ref")] string Ref,
        [property: JsonPropertyName("deleted")] bool Deleted);
}
