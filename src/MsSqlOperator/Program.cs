using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Codegen;
using MsSqlOperator.Operator.Registration;
using MsSqlOperator.Operator.ViewApi;
using MsSqlOperator.Operator.Webhooks;
using MsSqlOperator.Services.Backup;
using MsSqlOperator.Services.Breakout;
using MsSqlOperator.Services.Filters;
using MsSqlOperator.Services.GitHub;
using MsSqlOperator.Services.Health;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Metrics;
using MsSqlOperator.Services.S3;
using MsSqlOperator.Services.SqlServer;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

// Code generation mode (replaces `kubeops generate`): `dotnet run -- generate <output-dir>`.
if (args.Length > 0 && args[0] == "generate")
    return await CodegenRunner.RunAsync(args);

// Refreshes the snapshot of the tags MCR publishes: `dotnet run -- refresh-images [output-file]`.
// Never called at runtime — admission must not depend on the registry being reachable.
if (args.Length > 0 && args[0] == "refresh-images")
    return await ImageCatalogRefresher.RunAsync(args);

// The configuration comes from the environment, and the file system of the image is read-only: watching its
// files for changes only takes an inotify instance, which a node may refuse, and the process did not start.
var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false", .. args]);

// Built-in console logging. Levels are driven by the `Logging` configuration section
// (e.g. the env var Logging__LogLevel__Default the Helm chart sets), so verbosity changes without
// a rebuild. `Logging:Format=json` (Helm: logFormat) switches to structured JSON lines for
// log pipelines; both formats carry the per-reconcile scope (kind, key, reconcileId) opened by the
// runtime, so every line of one pass can be correlated.
builder.Logging.ClearProviders();
// The kubelet probes /healthz and /readyz every few seconds on each pod: at Information, ASP.NET
// Core logged four lines per probe and buried the operator's own logs. Default it to Warning, as
// the lowest-precedence source so Logging__LogLevel__Microsoft.AspNetCore still overrides it.
builder.Configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
{
    InitialData = new Dictionary<string, string?> { ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning" },
});
if (string.Equals(builder.Configuration["Logging:Format"], "json", StringComparison.OrdinalIgnoreCase))
{
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = true;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        options.UseUtcTimestamp = true;
    });
}
else
{
    builder.Logging.AddSimpleConsole(options =>
    {
        options.SingleLine = true;
        options.IncludeScopes = true;
        options.TimestampFormat = "HH:mm:ss ";
    });
}

// The aggregated view API authenticates the kube-aggregator by its front-proxy client certificate,
// which is issued by the cluster's requestheader CA — NOT by anything in the operator's trust store.
// Kestrel's default client-certificate validation would therefore reject it at the TLS layer (the
// aggregator sees "unexpected EOF" → FailedDiscoveryCheck). We accept any client cert at the TLS layer
// and defer the real trust decision (chain to requestheader-client-ca + allowed-names) to
// FrontProxyAuthenticator. The cert is only *requested* when ClientCertificateMode is set on the HTTPS
// endpoint (Helm sets AllowCertificate when viewApi is enabled), so admission-webhook calls — which
// present no client cert — are unaffected.
//
// With Webhook:CertificateDirectory (Helm sets it), the serving certificate comes from the
// mounted Secret and is reloaded when the Secret is renewed — no restart, no window in which the API
// server rejects the certificate still served.
var certificateDirectory = builder.Configuration["Webhook:CertificateDirectory"];
var servingCertificate = string.IsNullOrEmpty(certificateDirectory)
    ? null
    : new ServingCertificate(certificateDirectory, TimeProvider.System);
builder.WebHost.ConfigureKestrel(kestrel =>
    kestrel.ConfigureHttpsDefaults(https => ServingCertificate.ConfigureHttps(https, servingCertificate)));

// Operator:Role (see OperatorOptions.Role) — the breakout controller can run in a dedicated
// Deployment, with its own ServiceAccount, instead of inside the process that serves the webhook.
var role = builder.Configuration["Operator:Role"] ?? "All";
var runsControllers = !role.Equals("Breakout", StringComparison.OrdinalIgnoreCase);
var runsBreakout = !role.Equals("Operator", StringComparison.OrdinalIgnoreCase);

// Register the home-grown operator runtime with auto-discovery (controllers/finalizers/validators).
// Leader election (Lease-based) makes scaling the operator beyond 1 replica safe:
// only the leader reconciles, preventing concurrent destructive DDL (TOCTOU on AG membership).
if (runsControllers)
{
    builder.Services.AddOperator(options =>
    {
        options.LeaderElection = true;
        options.Assemblies = [typeof(Program).Assembly];

        // The worker counts (and the per-pass timeout) must be tunable at deploy time — the
        // RTO of a failover degrades with fleet size, and 2 hard-coded workers per kind were the ceiling.
        // Configure via the Operator section (Helm: env Operator__WorkerCount, Operator__WorkerCountPerKind__<kind>).
        builder.Configuration.GetSection("Operator").Bind(options);
    });
}
else
{
    builder.Services.AddKubernetesClient();
    // The breakout's actuation gateway reads the options too (identity, safety ceiling).
    var breakoutProcessOptions = new MsSqlOperator.Operator.Registration.OperatorOptions();
    builder.Configuration.GetSection("Operator").Bind(breakoutProcessOptions);
    builder.Services.AddSingleton(breakoutProcessOptions);
}

// SQL Services
builder.Services.Configure<SqlConnectionOptions>(builder.Configuration.GetSection("SqlConnection"));
// Endpoint health (circuit breakers, switch TargetCircuitBreakers: Off | Shadow | Enforce) and
// the per-target concurrency limiter shared by every kind.
builder.Services.AddSingleton(new EndpointHealth(
    Enum.TryParse<MsSqlOperator.Core.Safety.SwitchMode>(builder.Configuration["Operator:TargetCircuitBreakers"], out var breakers)
        ? breakers : MsSqlOperator.Core.Safety.SwitchMode.Shadow));
builder.Services.AddSingleton<TargetLimiter>();
builder.Services.AddSingleton<TargetProgress>();
builder.Services.AddSingleton<ISqlConnectionFactory, SqlConnectionFactory>();
builder.Services.AddSingleton<ISqlServerManager, SqlServerManager>();
builder.Services.AddSingleton<ISqlUserManager, SqlUserManager>();
builder.Services.AddSingleton<ISqlAgentManager, SqlAgentManager>();
builder.Services.AddSingleton<ISqlTdeManager, SqlTdeManager>();
builder.Services.AddSingleton<ISqlAgManager, SqlAgManager>();
builder.Services.AddSingleton<ISqlStoredProcedureManager, SqlStoredProcedureManager>();
builder.Services.AddSingleton<ISqlDatabaseManager, SqlDatabaseManager>();
builder.Services.AddSingleton<IProcDeployerLoginManager, ProcDeployerLoginManager>();
builder.Services.AddSingleton<IDatabaseMailManager, DatabaseMailManager>();
builder.Services.AddSingleton<IServiceMasterKeyManager, ServiceMasterKeyManager>();
builder.Services.AddSingleton<IFullTextManager, FullTextManager>();

// Target resolution
builder.Services.AddSingleton<ITargetResolver, TargetResolver>();

// Kubernetes builders
builder.Services.AddSingleton<IAntiAffinityBuilder, AntiAffinityBuilder>();
builder.Services.AddSingleton<ITopologySpreadBuilder, TopologySpreadBuilder>();
builder.Services.AddSingleton<IStatefulSetBuilder, StatefulSetBuilder>();
builder.Services.AddSingleton<IServiceBuilder, ServiceBuilder>();
builder.Services.AddSingleton<ICiliumNetworkPolicyBuilder, CiliumNetworkPolicyBuilder>();
builder.Services.AddSingleton<IMssqlConfBuilder, MssqlConfBuilder>();
builder.Services.AddSingleton<IMachineKeyManager, MachineKeyManager>();
builder.Services.AddSingleton<IAgPodManager, AgPodManager>();
builder.Services.AddSingleton<ISaPasswordConverger, SaPasswordConverger>();
builder.Services.AddSingleton<IRolloutBudget, RolloutBudget>();
builder.Services.AddSingleton<SettledChecks>();
builder.Services.AddSingleton<IVolumeAutoGrower, VolumeAutoGrower>();

// Filters & Health
builder.Services.AddSingleton<IDatabaseFilter, DatabaseFilter>();
builder.Services.AddSingleton<IAgHealthChecker, AgHealthChecker>();
builder.Services.AddSingleton<IAgFailoverOrchestrator, AgFailoverOrchestrator>();
builder.Services.AddSingleton<IAgRollingUpdateOrchestrator, AgRollingUpdateOrchestrator>();
// The signals of a coming node maintenance, fed by the owned-resource watch on the leader.
builder.Services.AddSingleton(sp => new MsSqlOperator.Services.Maintenance.MaintenanceSignals(
    sp.GetRequiredService<MsSqlOperator.Operator.Registration.OperatorOptions>().NodeMaintenanceTaints));
builder.Services.AddSingleton<MsSqlOperator.Services.Maintenance.MaintenanceObserver>();
// The verdicts on the evictions (leader), and the pods/eviction webhook (every replica).
builder.Services.AddSingleton<MsSqlOperator.Services.Maintenance.EvictionVerdictPublisher>();
builder.Services.AddSingleton<MsSqlOperator.Operator.Webhooks.EvictionWebhook>();
builder.Services.AddSingleton(TimeProvider.System);

// Fencing: the failover orchestrator must be able to PROVE that an unreachable old
// primary cannot write before promoting anyone, so the fencing driver is wired independently of the
// optional breakout controller. fencingDriver=none keeps the dry-run driver: nothing is ever
// detached, so fencing is never confirmed and a failover whose old primary is unreachable is
// refused rather than performed blind.
var fencingDriverName = builder.Configuration.GetSection(BreakoutOptions.SectionName).Get<BreakoutOptions>()?.FencingDriver;
if (string.Equals(fencingDriverName, "none", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddSingleton<IFencingDriver, NoneFencingDriver>();
else
    builder.Services.AddSingleton<IFencingDriver, VolumeAttachmentFencingDriver>();
builder.Services.AddSingleton<IReplicaFencer, ReplicaFencer>();

// Shared HTTP resilience: per-attempt timeout, exponential retry with jitter on
// transient failures only (5xx/408/network — 4xx is never retried), bounded total time.
void ConfigureResilience(Microsoft.Extensions.Http.Resilience.HttpStandardResilienceOptions options)
{
    options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
    options.Retry.MaxRetryAttempts = 3;
    options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(60);
}

// GitHub
builder.Services.AddSingleton<GitHubContentCache>();
builder.Services.AddHttpClient<IGitHubContentFetcher, GitHubContentFetcher>(client => client.MaxResponseContentBufferSize = GitHubContentFetcher.MaxBytes)
    .AddStandardResilienceHandler(ConfigureResilience);

// S3 & Backup
builder.Services.AddHttpClient<IS3Client, S3Client>(client => client.MaxResponseContentBufferSize = S3Client.MaxResponseBytes)
    // The endpoint comes from the CR — no loopback, link-local or metadata-service target.
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectCallback = S3EndpointGuard.ConnectAsync })
    .AddStandardResilienceHandler(ConfigureResilience);
builder.Services.AddSingleton<IBackupEncryptor, BackupEncryptor>();

// Events & Metrics
// Events are queued and written by one worker at a bounded rate; under pressure they
// are dropped (counted) before any control or status write is held back.
// The actuation gateway — every disruptive or destructive action goes through it.
var automationOptions = builder.Configuration.GetSection(MsSqlOperator.Services.Actuation.AutomationOptions.SectionName)
    .Get<MsSqlOperator.Services.Actuation.AutomationOptions>() ?? new MsSqlOperator.Services.Actuation.AutomationOptions();
builder.Services.AddSingleton(automationOptions);
builder.Services.AddSingleton(sp => new MsSqlOperator.Services.Actuation.ActuationPolicy(automationOptions, TimeProvider.System));
builder.Services.AddSingleton<MsSqlOperator.Services.Actuation.PlanStore>();
builder.Services.AddSingleton<MsSqlOperator.Services.SqlServer.IEpochStamper, MsSqlOperator.Services.SqlServer.SqlEpochStamper>();
// What the operator owns on each server, in its msdb.
builder.Services.AddSingleton<MsSqlOperator.Services.SqlServer.ISqlOwnershipRegistry, MsSqlOperator.Services.SqlServer.SqlOwnershipRegistry>();
// Operations longer than a pass (initialization backups), run in a bounded pool.
builder.Services.AddSingleton<MsSqlOperator.Services.SqlServer.LongOperations>();
builder.Services.AddSingleton(sp =>
{
    var operatorOptions = sp.GetRequiredService<MsSqlOperator.Operator.Registration.OperatorOptions>();
    var mirror = sp.GetRequiredService<MsSqlOperator.Services.Control.ControlMirror>();
    return new MsSqlOperator.Services.Actuation.ActuationGateway(
        sp.GetRequiredService<MsSqlOperator.Services.Actuation.ActuationPolicy>(),
        sp.GetRequiredService<MsSqlOperator.Services.Actuation.PlanStore>(),
        sp.GetService<MsSqlOperator.Operator.Client.IKubernetesClient>(),
        sp.GetService<IEventPublisher>(),
        sp.GetService<MsSqlOperator.Services.Metrics.OperatorMetrics>(),
        TimeProvider.System,
        sp.GetService<ILogger<MsSqlOperator.Services.Actuation.ActuationGateway>>(),
        // Topology commands under the applock and epoch stamp of their AG — Shadow by default.
        sp.GetRequiredService<MsSqlOperator.Services.SqlServer.IEpochStamper>(),
        sp.GetRequiredService<MsSqlOperator.Services.Control.IOperatorEpoch>(),
        owner => owner is MsSqlOperator.Entities.V1Alpha1.SqlAvailabilityGroup ag
            ? mirror.Mode(ag)
            : MsSqlOperator.Core.Safety.SafetyLevel.Mode(1, 0, operatorOptions.SafetyLevelMax),
        operatorOptions.Identity);
});

// The operator epoch and the control registry (Shadow by default).
builder.Services.AddSingleton<MsSqlOperator.Services.Control.IOperatorEpoch>(sp => new MsSqlOperator.Services.Control.OperatorEpoch(
    sp.GetRequiredService<MsSqlOperator.Operator.Client.IKubernetesClient>(),
    sp.GetRequiredService<MsSqlOperator.Operator.Registration.OperatorOptions>().ResolveNamespace(),
    sp.GetService<ILogger<MsSqlOperator.Services.Control.OperatorEpoch>>()));
builder.Services.AddSingleton<MsSqlOperator.Services.Control.ControlRegistry>();
builder.Services.AddSingleton<MsSqlOperator.Services.Control.ControlMirror>();
builder.Services.AddSingleton<MsSqlOperator.Services.Control.KeyFingerprints>();
// Watchdogs and election core at safety level 2 (off below the ceiling — 1 by default).
builder.Services.AddSingleton<MsSqlOperator.Services.Control.ElectionShell>();
// The latest state read of each AG.
builder.Services.AddSingleton<MsSqlOperator.Services.Health.IAgStateStore, MsSqlOperator.Services.Health.AgStateStore>();
// The event-driven AG supervisor, at safety level 3 (off below the ceiling).
builder.Services.AddSingleton<MsSqlOperator.Services.Health.AgStateReader>();
builder.Services.AddSingleton<MsSqlOperator.Services.Health.AgSupervisor>();
// What serves the controllers only runs with them — in the dedicated breakout process
// (Operator:Role=Breakout) their dependencies (OperatorOptions…) do not exist, and the host failed
// to start.
if (runsControllers)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<MsSqlOperator.Services.Health.AgSupervisor>());
    builder.Services.AddHostedService<MsSqlOperator.Services.Control.ControlRecordSweeper>();
}

builder.Services.AddSingleton<EventPublisher>();
builder.Services.AddSingleton(sp => new QueuedEventPublisher(sp.GetRequiredService<EventPublisher>(),
    sp.GetService<MsSqlOperator.Services.Metrics.OperatorMetrics>(), sp.GetService<ILogger<QueuedEventPublisher>>()));
builder.Services.AddSingleton<IEventPublisher>(sp => sp.GetRequiredService<QueuedEventPublisher>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<QueuedEventPublisher>());
builder.Services.AddSingleton<OperatorMetrics>();
builder.Services.AddSingleton<MsSqlOperator.Operator.Abstractions.IReconcileMetrics>(sp => sp.GetRequiredService<OperatorMetrics>());

// Aggregated read-only view API (view.mssql-operator.evariops.com) — live per-item detail from SQL, never etcd
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.ViewQueryGate>();
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.FrontProxyAuthenticator>();
// The front-proxy ConfigMap is watched; the authenticator's TTL stays as a fallback.
if (runsControllers)
    builder.Services.AddHostedService<MsSqlOperator.Operator.ViewApi.FrontProxyConfigWatcher>();
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.AggregatorAuthorizer>();
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.IViewResourceProvider, MsSqlOperator.Operator.ViewApi.TdeDatabaseStatesProvider>();
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.IViewResourceProvider, MsSqlOperator.Operator.ViewApi.StoredProcedureDeploymentsProvider>();
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.IViewResourceProvider, MsSqlOperator.Operator.ViewApi.SqlUserTargetsProvider>();
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.IViewResourceProvider, MsSqlOperator.Operator.ViewApi.SqlAgentJobRunsProvider>();
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.IViewResourceProvider, MsSqlOperator.Operator.ViewApi.AgReplicaStatesProvider>();
// A follower serves the plans of the leader, asked on the serving port.
if (servingCertificate is not null && builder.Configuration["Kestrel:Endpoints:Https:Url"] is { Length: > 0 } httpsUrl)
{
    builder.Services.AddSingleton(servingCertificate);
    var httpsPort = Microsoft.AspNetCore.Http.BindingAddress.Parse(httpsUrl).Port;
    builder.Services.AddSingleton(sp => new MsSqlOperator.Operator.ViewApi.LeaderPlans(
        sp.GetRequiredService<MsSqlOperator.Operator.Client.IKubernetesClient>(),
        sp.GetRequiredService<MsSqlOperator.Operator.Registration.OperatorOptions>(),
        () => servingCertificate.Current, httpsPort));
}
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.IViewResourceProvider, MsSqlOperator.Operator.ViewApi.OperatorPlansProvider>();
builder.Services.AddSingleton<MsSqlOperator.Operator.ViewApi.IViewResourceProvider, MsSqlOperator.Operator.ViewApi.LogChainsProvider>();

// Failover Breakout Controller
builder.Services.Configure<BreakoutOptions>(builder.Configuration.GetSection(BreakoutOptions.SectionName));
// Prefer the operator's own namespace (downward API: POD_NAMESPACE) for the blacklist ConfigMap so
// state isn't fragmented into 'default' for custom installs.
builder.Services.PostConfigure<BreakoutOptions>(o =>
{
    var podNamespace = Environment.GetEnvironmentVariable("POD_NAMESPACE");
    if (!string.IsNullOrWhiteSpace(podNamespace))
        o.BlacklistConfigMapNamespace = podNamespace;
});
var breakoutOptions = builder.Configuration.GetSection(BreakoutOptions.SectionName).Get<BreakoutOptions>();
var breakoutHere = runsBreakout && breakoutOptions?.Enabled == true;
if (breakoutHere)
{
    // Refuse to start with lease timings under which two breakout leaders could overlap.
    if (breakoutOptions!.LeaderElection)
        breakoutOptions.EnsureSafeLeaseTiming();
    builder.Services.AddSingleton<BreakoutMetrics>();
    builder.Services.AddSingleton<IBlacklistManager, BlacklistManager>();
    builder.Services.AddHostedService<FailoverBreakoutService>();
}

// OpenTelemetry Prometheus metrics
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddOperatorMetrics(breakoutHere))
    // One trace per operation (failover, fencing, re-seed, rotation, deployment), one span
    // per step, exported over OTLP when OTEL_EXPORTER_OTLP_ENDPOINT is set.
    .WithTracing(tracing =>
    {
        tracing.AddSource(MsSqlOperator.Services.Metrics.OperatorTracing.SourceName);
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
            tracing.AddOtlpExporter();
    });

// Readiness reflects real API-server connectivity; liveness stays a plain process probe.
// One instance: the check remembers the last answer of the API server from one probe to the next.
builder.Services.AddSingleton<MsSqlOperator.Services.Health.ApiServerHealthCheck>();
var health = builder.Services.AddHealthChecks()
    .AddCheck<MsSqlOperator.Services.Health.ApiServerHealthCheck>("kubernetes-api", tags: ["ready"]);
// A runtime with work waiting and nothing dequeued for too long fails liveness.
builder.Services.AddSingleton<MsSqlOperator.Operator.Runtime.RuntimeLiveness>();
health.AddCheck<MsSqlOperator.Operator.Runtime.RuntimeLivenessHealthCheck>("runtime-liveness", tags: ["live"]);
// A zombie owned-resource watch takes the replica out of the webhook/view-API endpoints.
if (runsControllers)
    health.AddCheck<MsSqlOperator.Services.Health.OwnedWatchHealthCheck>("owned-resource-watch", tags: ["ready"]);

var app = builder.Build();

app.UseRouting();

// Admission and view-API endpoints exist ONLY on the TLS listener. Without this
// guard they also answered in clear text on the :8080 metrics port — the trust model
// (front-proxy client certs, webhook TLS) only holds on HTTPS.
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path;
    if (!ctx.Request.IsHttps
        && (path.StartsWithSegments("/validate") || path.StartsWithSegments("/apis") || path.StartsWithSegments("/openapi")
            || path.StartsWithSegments("/internal")))
    {
        ctx.Response.StatusCode = 404;
        return;
    }
    await next();
});

if (runsControllers)
{
    app.MapValidationWebhooks();
    app.MapViewApi();
}
// Liveness: the process is up and its runtimes dequeue — no API dependency, so a
// transient API blip won't trigger a restart.
app.MapHealthChecks("/healthz", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live")
});
// Readiness: only ready when the API server is reachable.
app.MapHealthChecks("/readyz", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});
app.MapPrometheusScrapingEndpoint();

await app.RunAsync();
return 0;
