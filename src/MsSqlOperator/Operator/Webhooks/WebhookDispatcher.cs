using System.Reflection;
using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.Extensions.DependencyInjection;
using MsSqlOperator.Operator.Registration;

namespace MsSqlOperator.Operator.Webhooks;

/// <summary>
/// Routes admission requests to the matching <see cref="ValidationWebhook{T}"/>, replacing
/// KubeOps' generated webhook endpoints. Webhooks are keyed by the lower-cased entity kind,
/// matching the path used in the ValidatingWebhookConfiguration (e.g. <c>/validate/sqlinstance</c>).
/// </summary>
public sealed class WebhookDispatcher
{
    /// <summary>The validator of one kind, and what turns a request into a call to it.</summary>
    private abstract class Registration
    {
        public abstract Task<ValidationResult> ValidateAsync(IServiceProvider services, AdmissionRequest request, CancellationToken ct);
    }

    private sealed class Registration<TEntity>(Type validatorType) : Registration
    {
        public override Task<ValidationResult> ValidateAsync(IServiceProvider services, AdmissionRequest request, CancellationToken ct)
        {
            var validator = (ValidationWebhook<TEntity>)services.GetRequiredService(validatorType);
            var dryRun = request.DryRun ?? false;
            return request.Operation switch
            {
                "CREATE" => validator.CreateAsync(Read(request.Object), dryRun, ct),
                "UPDATE" => validator.UpdateAsync(Read(request.OldObject), Read(request.Object), dryRun, ct),
                // No DELETE branch — it was never declared in
                // the webhook's operations: and gave a false impression of coverage. Deletion
                // protection belongs to finalizers/ownerReferences. Reintroduce atomically
                // (code + operations: declaration + e2e test) if a real need appears.
                // Known bypasses: objects created before the webhook installation, and
                // updates via the /status subresource (rules do not match subresources).
                _ => Task.FromResult(new ValidationResult(true)),
            };
        }

        private static TEntity Read(JsonElement? raw) => raw is { } element ? KubernetesJson.Deserialize<TEntity>(element) : default!;
    }

    private readonly Dictionary<string, Registration> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly IServiceProvider _services;
    private readonly Microsoft.Extensions.Logging.ILogger<WebhookDispatcher> _logger;

    public WebhookDispatcher(IServiceProvider services, OperatorOptions options,
        Microsoft.Extensions.Logging.ILogger<WebhookDispatcher> logger)
    {
        _services = services;
        _logger = logger;
        foreach (var asm in options.Assemblies)
        {
            foreach (var type in asm.GetTypes())
            {
                var attr = type.GetCustomAttribute<ValidationWebhookAttribute>();
                if (attr is null || type.IsAbstract)
                    continue;
                var entityAttr = attr.EntityType.GetCustomAttribute<KubernetesEntityAttribute>()
                    ?? throw new InvalidOperationException($"{attr.EntityType.Name} is missing [KubernetesEntity].");
                _byPath[entityAttr.Kind.ToLowerInvariant()] =
                    (Registration)Activator.CreateInstance(typeof(Registration<>).MakeGenericType(attr.EntityType), type)!;
            }
        }
    }

    public IReadOnlyCollection<string> Paths => _byPath.Keys;

    public async Task<AdmissionReview> ValidateAsync(string path, AdmissionReview review, CancellationToken ct)
    {
        var request = review.Request;
        var uid = request?.Uid ?? string.Empty;

        if (request is null || !_byPath.TryGetValue(path, out var reg))
            return Respond(uid, allowed: false, 404, $"No validating webhook registered for '{path}'.");

        using var scope = _services.CreateScope();
        ValidationResult result;
        try
        {
            result = await reg.ValidateAsync(scope.ServiceProvider, request, ct).ConfigureAwait(false);
        }
        catch (ArgumentException e) when (e is not ArgumentNullException)
        {
            // Validators are pure functions of the submitted object; an ArgumentException
            // escaping one (a SqlQuoting value check) is an invalid input, not a server fault.
            result = new ValidationResult(false) { StatusCode = 422, Message = e.Message };
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // The raw exception text may leak internals to any CR author — keep the client
            // message generic, the detail goes to the operator logs.
            //
            // "the operator logs" is only true now. This used to write to
            // System.Diagnostics.Trace, for which nothing is registered as a listener — so the detail
            // went precisely nowhere. With failurePolicy: Fail, a validator throwing on every request
            // blocks all CRD writes, and the one message explaining why was silently discarded.
            _logger.LogError(e, "Validation webhook error for {Operation} on {Path}",
                LogValues.OneLine(request.Operation), LogValues.OneLine(path));
            result = new ValidationResult(false) { StatusCode = 500, Message = "internal validation error; see operator logs" };
        }

        // The spec was judged when it was written. Refusing a write that leaves it as it is blocked the
        // operator's own finalizers and annotations: a resource created while the webhook was off, or
        // that a later rule refuses, stayed in Terminating for ever.
        if (!result.Valid && SpecIsUnchanged(request))
            return Respond(uid, allowed: true, 200, null,
                [$"spec is not valid, and this update does not change it: {result.Message}", .. result.Warnings ?? []]);

        return Respond(uid, result.Valid, result.StatusCode ?? (result.Valid ? 200 : 400), result.Message, result.Warnings);
    }

    private static bool SpecIsUnchanged(AdmissionRequest request)
        => request is { Operation: "UPDATE", Object: { ValueKind: JsonValueKind.Object } next, OldObject: { ValueKind: JsonValueKind.Object } previous }
           && next.TryGetProperty("spec", out var nextSpec) && previous.TryGetProperty("spec", out var previousSpec)
           && JsonElement.DeepEquals(nextSpec, previousSpec);

    private static AdmissionReview Respond(string uid, bool allowed, int code, string? message, string[]? warnings = null)
        => new()
        {
            Response = new AdmissionResponse
            {
                Uid = uid,
                Allowed = allowed,
                Warnings = warnings,
                Status = allowed && message is null
                    ? null
                    : new AdmissionStatus { Code = code, Message = message },
            },
        };
}
