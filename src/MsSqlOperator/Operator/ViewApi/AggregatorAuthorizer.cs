using System.Collections.Concurrent;
using System.Text;
using k8s;
using k8s.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MsSqlOperator.Operator.ViewApi;

/// <summary>
/// Authorizes aggregated-API requests in two gates:
///   1. <b>Authentication</b> — <see cref="FrontProxyAuthenticator"/> proves the request really came
///      through the kube-aggregator by validating its front-proxy client certificate against
///      <c>requestheader-client-ca-file</c> before trusting the forwarded <c>X-Remote-User</c>/
///      <c>X-Remote-Group</c> identity headers.
///   2. <b>Authorization</b> — a SubjectAccessReview delegates the access decision to the API server so
///      normal RBAC on the <c>view.mssql-operator.evariops.com</c> resources applies to that authenticated identity.
/// An access the API server allowed is remembered for <see cref="AllowedTtl"/>: the review was nearly all the
/// time of a listing served from the cache. A refusal or an error is never remembered.
/// </summary>
public sealed class AggregatorAuthorizer(IKubernetes client, FrontProxyAuthenticator frontProxy, ILogger<AggregatorAuthorizer> logger,
    TimeProvider? timeProvider = null)
{
    public const string Group = "view.mssql-operator.evariops.com";

    /// <summary>How long a right withdrawn in RBAC may still be granted.</summary>
    internal static readonly TimeSpan AllowedTtl = TimeSpan.FromSeconds(10);

    internal const int MaxAllowed = 1000;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _allowedUntil = new(StringComparer.Ordinal);

    /// <summary>The item of a <c>get</c> (<c>name</c>) is passed to the review, so that RBAC
    /// rules limited by <c>resourceNames</c> apply.</summary>
    public async Task<(bool Allowed, int Status, string? Reason)> AuthorizeAsync(
        HttpContext ctx, string resource, string verb, string? @namespace, CancellationToken ct, string? name = null)
    {
        var auth = await frontProxy.AuthenticateAsync(ctx, ct);
        if (!auth.Ok)
            return (false, auth.Status, auth.Reason);

        var user = auth.User!;
        var groups = auth.Groups;
        var extra = auth.Extra is { Count: > 0 } attributes ? new Dictionary<string, IList<string>>(attributes) : null;

        var access = Access(user, groups, extra, verb, resource, @namespace, name);
        var asked = _clock.GetUtcNow();
        if (_allowedUntil.TryGetValue(access, out var until) && asked < until)
            return (true, StatusCodes.Status200OK, null);

        var sar = new V1SubjectAccessReview
        {
            Spec = new V1SubjectAccessReviewSpec
            {
                User = user,
                Groups = groups.Count > 0 ? groups : null,
                Extra = extra,
                ResourceAttributes = new V1ResourceAttributes
                {
                    Group = Group,
                    Resource = resource,
                    Verb = verb,
                    NamespaceProperty = @namespace,
                    Name = name,
                },
            },
        };

        try
        {
            var result = await client.AuthorizationV1.CreateSubjectAccessReviewAsync(sar, cancellationToken: ct);
            if (result.Status?.Allowed == true)
            {
                Remember(access, asked);
                return (true, StatusCodes.Status200OK, null);
            }
            return (false, StatusCodes.Status403Forbidden, result.Status?.Reason ?? "not allowed");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "view: SubjectAccessReview failed for {User} {Verb} {Resource}",
                LogValues.OneLine(user), LogValues.OneLine(verb), LogValues.OneLine(resource));
            return (false, StatusCodes.Status403Forbidden, "authorization check failed");
        }
    }

    private void Remember(string access, DateTimeOffset asked)
    {
        if (_allowedUntil.Count >= MaxAllowed)
            foreach (var (other, until) in _allowedUntil)
                if (until <= asked)
                    _allowedUntil.TryRemove(other, out _);
        // Full of accesses still valid: this one is asked again next time.
        if (_allowedUntil.Count < MaxAllowed)
            _allowedUntil[access] = asked + AllowedTtl;
    }

    /// <summary>Everything the review was asked about. Each part is preceded by its length: no value,
    /// whatever its characters, makes two accesses look the same.</summary>
    private static string Access(string user, List<string> groups, Dictionary<string, IList<string>>? extra,
        string verb, string resource, string? ns, string? name)
    {
        var key = new StringBuilder();
        void Add(string? part) => key.Append(part?.Length ?? -1).Append(':').Append(part);
        Add(verb);
        Add(resource);
        Add(ns);
        Add(name);
        Add(user);
        Add(groups.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var group in groups.Order(StringComparer.Ordinal))
            Add(group);
        foreach (var (attribute, values) in (extra ?? []).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            Add(attribute);
            Add(values.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var value in values)
                Add(value);
        }
        return key.ToString();
    }
}
