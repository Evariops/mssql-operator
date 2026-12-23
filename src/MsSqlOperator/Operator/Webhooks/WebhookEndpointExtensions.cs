using k8s;
using k8s.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MsSqlOperator.Operator.Webhooks;

/// <summary>Maps the validating admission webhook endpoints, replacing KubeOps' MVC webhook controllers.</summary>
public static class WebhookEndpointExtensions
{
    public static IEndpointRouteBuilder MapValidationWebhooks(this IEndpointRouteBuilder endpoints)
    {
        // A literal route, matched before /validate/{kind}.
        endpoints.MapPost(EvictionWebhook.Path, async (HttpRequest request, EvictionWebhook webhook, CancellationToken ct) =>
            await ReadAsync(request, ct) is { } review
                ? Results.Text(KubernetesJson.Serialize(await webhook.ReviewAsync(review, ct)), "application/json")
                : Results.BadRequest("Invalid AdmissionReview payload."));

        endpoints.MapPost("/validate/{kind}", async (
            string kind, HttpRequest request, WebhookDispatcher dispatcher, CancellationToken ct) =>
            await ReadAsync(request, ct) is { } review
                ? Results.Text(KubernetesJson.Serialize(await dispatcher.ValidateAsync(kind, review, ct)), "application/json")
                : Results.BadRequest("Invalid AdmissionReview payload."));

        return endpoints;
    }

    /// <summary>The review sent, or null when the body is not one. Parsed from its bytes: a string would be
    /// a second copy of the objects, twice the size.</summary>
    private static async Task<AdmissionReview?> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, ct);
        body.Position = 0;
        try
        {
            return KubernetesJson.Deserialize<AdmissionReview>(body);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
