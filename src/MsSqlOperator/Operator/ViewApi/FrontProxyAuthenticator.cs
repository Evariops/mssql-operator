using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using k8s;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MsSqlOperator.Operator.ViewApi;

/// <summary>
/// Authenticates incoming aggregated-API requests as genuinely originating from the kube-aggregator
/// (the API server's front proxy), not a client that merely set <c>X-Remote-User</c> by hand.
///
/// The aggregator opens an mTLS connection presenting its front-proxy client certificate. We:
///   1. read the trust anchors and policy from the <c>extension-apiserver-authentication</c> ConfigMap
///      in kube-system (<c>requestheader-client-ca-file</c>, <c>requestheader-allowed-names</c>,
///      <c>requestheader-username-headers</c>, <c>requestheader-group-headers</c>,
///      <c>requestheader-extra-headers-prefix</c>);
///   2. validate the presented client certificate chains to that CA and (when allowed-names is set) its
///      CN is whitelisted;
///   3. only then trust the identity headers it forwarded.
///
/// Config is cached and refreshed on a TTL so a rotated front-proxy CA is picked up without a restart.
/// Requires Kestrel client-cert negotiation (<c>ClientCertificateMode=AllowCertificate</c> on the HTTPS
/// endpoint) — set by the Helm chart when the view API is enabled.
/// </summary>
public sealed class FrontProxyAuthenticator(IKubernetes client, ILogger<FrontProxyAuthenticator> logger, TimeProvider? timeProvider = null)
{
    // The clock is injected (TimeProvider.System by default) — time-dependent logic is testable.
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The configuration and its load time, published together by one
    /// reference write — a reader never sees a new configuration with an old date, or the reverse.</summary>
    private sealed record Loaded(Snapshot Config, DateTimeOffset At);

    private Loaded? _loaded;

    /// <summary>The ConfigMap changed — the next request reloads it.</summary>
    public void Invalidate() => Volatile.Write(ref _loaded, Volatile.Read(ref _loaded) is { } l ? l with { At = DateTimeOffset.MinValue } : null);

    /// <summary>The identity the front proxy forwarded: user, groups, and the extra attributes of the
    /// authenticator (<c>X-Remote-Extra-*</c>).</summary>
    public sealed record AuthResult(bool Ok, string? User, List<string> Groups, int Status, string? Reason,
        IReadOnlyDictionary<string, IList<string>>? Extra = null);

    /// <summary>The last configuration each client certificate chained to, and until when the chain is
    /// valid. Kestrel keeps one certificate object per connection, the persistent one of the aggregator:
    /// keyed by that object, a verdict never outlives its connection, nor the configuration it was given
    /// under.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<X509Certificate2, Trusted> _trusted = [];

    private sealed record Trusted(Snapshot Config, DateTimeOffset Until);

    public async Task<AuthResult> AuthenticateAsync(HttpContext ctx, CancellationToken ct)
    {
        // Before the configuration: a client without a certificate costs no request to the API server.
        var clientCert = await ctx.Connection.GetClientCertificateAsync(ct);
        if (clientCert is null)
            return new AuthResult(false, null, [], StatusCodes.Status401Unauthorized,
                "no client certificate (request did not arrive through the kube-aggregator)");

        var config = await GetConfigAsync(ct);
        if (config is null)
            return new AuthResult(false, null, [], StatusCodes.Status403Forbidden, "front-proxy authentication config unavailable");

        if (!IsTrusted(clientCert, config))
            return new AuthResult(false, null, [], StatusCodes.Status401Unauthorized,
                "client certificate does not chain to requestheader-client-ca");

        if (config.AllowedNames.Count > 0)
        {
            var cn = clientCert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            if (!config.AllowedNames.Contains(cn))
                return new AuthResult(false, null, [], StatusCodes.Status401Unauthorized,
                    $"client certificate CN '{cn}' is not in requestheader-allowed-names");
        }

        var user = FirstHeader(ctx, config.UserHeaders);
        if (string.IsNullOrEmpty(user))
            return new AuthResult(false, null, [], StatusCodes.Status401Unauthorized, "missing remote-user header");

        var groups = config.GroupHeaders
            .SelectMany(h => ctx.Request.Headers[h].Where(v => v is not null).Cast<string>())
            .Distinct().ToList();

        return new AuthResult(true, user, groups, StatusCodes.Status200OK, null, ExtraOf(ctx.Request.Headers, config.ExtraPrefixes));
    }

    /// <summary><c>X-Remote-Extra-Scopes: a</c> is the attribute <c>scopes</c>, as the API server reads
    /// it: the name in lower case, percent-decoded.</summary>
    internal static Dictionary<string, IList<string>> ExtraOf(IHeaderDictionary headers, List<string> prefixes)
    {
        var extra = new Dictionary<string, IList<string>>(StringComparer.Ordinal);
        foreach (var prefix in prefixes)
            foreach (var (header, values) in headers)
            {
                if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var key = Uri.UnescapeDataString(header[prefix.Length..].ToLowerInvariant());
                if (!extra.TryGetValue(key, out var all))
                    extra[key] = all = [];
                foreach (var value in values)
                    all.Add(value ?? string.Empty);
            }
        return extra;
    }

    private bool IsTrusted(X509Certificate2 cert, Snapshot config)
    {
        if (_trusted.TryGetValue(cert, out var known) && ReferenceEquals(known.Config, config) && _clock.GetUtcNow() < known.Until)
            return true;
        if (!ChainsToCa(cert, config.CaCerts, out var until))
            return false;
        _trusted.AddOrUpdate(cert, new Trusted(config, until));
        return true;
    }

    private static string? FirstHeader(HttpContext ctx, List<string> headers) =>
        headers.Select(h => ctx.Request.Headers[h].FirstOrDefault()).FirstOrDefault(v => !string.IsNullOrEmpty(v));

    // internal for unit testing — this chain decision is the entire trust boundary of the
    // aggregated API (TLS-layer client-cert validation is intentionally disabled; see Program.cs).
    internal static bool ChainsToCa(X509Certificate2 cert, X509Certificate2Collection caCerts) => ChainsToCa(cert, caCerts, out _);

    /// <summary>The same, with when the first certificate of the chain expires (<paramref name="until"/>).</summary>
    private static bool ChainsToCa(X509Certificate2 cert, X509Certificate2Collection caCerts, out DateTimeOffset until)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        // The issuer of an incomplete chain is otherwise downloaded from the URL the certificate gives:
        // any client that reaches the port would choose what the operator connects to. The CA is given below.
        chain.ChainPolicy.DisableCertificateDownloads = true;
        // A certificate the requestheader CA issued for another purpose (a server certificate,
        // say) is not a front-proxy client certificate.
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2")); // clientAuth
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(caCerts);
        chain.ChainPolicy.ExtraStore.AddRange(caCerts);
        var valid = chain.Build(cert);
        until = valid ? chain.ChainElements.Min(e => new DateTimeOffset(e.Certificate.NotAfter)) : default;
        return valid;
    }

    private async Task<Snapshot?> GetConfigAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loaded) is { } fresh && _clock.GetUtcNow() - fresh.At < CacheTtl)
            return fresh.Config;

        await _gate.WaitAsync(ct);
        try
        {
            var current = Volatile.Read(ref _loaded);
            if (current is not null && _clock.GetUtcNow() - current.At < CacheTtl)
                return current.Config;

            var snapshot = await LoadAsync(ct);
            if (snapshot is not null)
            {
                current = new Loaded(snapshot, _clock.GetUtcNow());
                Volatile.Write(ref _loaded, current);
            }
            return current?.Config; // keep last-good on a transient read failure
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Snapshot?> LoadAsync(CancellationToken ct)
    {
        try
        {
            var cm = await client.CoreV1.ReadNamespacedConfigMapAsync("extension-apiserver-authentication", "kube-system", cancellationToken: ct);
            var data = cm.Data is null ? new Dictionary<string, string>() : new Dictionary<string, string>(cm.Data);

            if (!data.TryGetValue("requestheader-client-ca-file", out var caPem) || string.IsNullOrWhiteSpace(caPem))
            {
                logger.LogWarning("view: extension-apiserver-authentication has no requestheader-client-ca-file");
                return null;
            }

            var caCerts = new X509Certificate2Collection();
            caCerts.ImportFromPem(caPem);
            if (caCerts.Count == 0)
            {
                logger.LogWarning("view: requestheader-client-ca-file contained no certificates");
                return null;
            }

            return new Snapshot(
                caCerts,
                ParseJsonStringArray(data.GetValueOrDefault("requestheader-allowed-names")),
                Defaulted(ParseJsonStringArray(data.GetValueOrDefault("requestheader-username-headers")), "X-Remote-User"),
                Defaulted(ParseJsonStringArray(data.GetValueOrDefault("requestheader-group-headers")), "X-Remote-Group"),
                Defaulted(ParseJsonStringArray(data.GetValueOrDefault("requestheader-extra-headers-prefix")), "X-Remote-Extra-"));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "view: failed to read extension-apiserver-authentication ConfigMap");
            return null;
        }
    }

    private static List<string> Defaulted(List<string> values, string fallback) =>
        values.Count > 0 ? values : [fallback];

    private static List<string> ParseJsonStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed record Snapshot(
        X509Certificate2Collection CaCerts,
        List<string> AllowedNames,
        List<string> UserHeaders,
        List<string> GroupHeaders,
        List<string> ExtraPrefixes);
}
