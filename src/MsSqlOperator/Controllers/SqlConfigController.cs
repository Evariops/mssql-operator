using System.Globalization;
using k8s.Models;
using Microsoft.Data.SqlClient;
using MsSqlOperator.Operator.Abstractions;
using MsSqlOperator.Operator.Client;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Configuration;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Services.ConnectionFactory;
using MsSqlOperator.Services.Kubernetes;
using MsSqlOperator.Services.SqlServer;

namespace MsSqlOperator.Controllers;

[EntityRbac(typeof(SqlConfiguration), Verbs = RbacVerb.All)]
public class SqlConfigController(
    ILogger<SqlConfigController> logger,
    IKubernetesClient kubernetesClient,
    ISqlConnectionFactory connectionFactory,
    ISqlServerManager sqlServerManager,
    IDatabaseMailManager databaseMailManager,
    Services.Metrics.OperatorMetrics metrics,
    Services.Kubernetes.IEventPublisher eventPublisher,
    TimeProvider? timeProvider = null,
    TargetLimiter? targetLimiter = null,
    ISqlOwnershipRegistry? ownership = null,
    TargetProgress? progress = null) : IEntityController<SqlConfiguration>
{
    // The clock is injected (TimeProvider.System by default) — time-dependent logic is testable.
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Per-pass state: it lived in controller fields, correct only because the
    /// controller happens to be scoped to one reconcile.</summary>
    private sealed class PassState
    {
        /// <summary>The options that wait for a restart, and the instances where they do.</summary>
        public readonly SortedDictionary<string, SortedSet<string>> PendingRestart = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Those that this pass set.</summary>
        public readonly SortedSet<string> RestartRequiredApplied = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The instances where values armed by someone else blocked the RECONFIGURE.</summary>
        public readonly List<string> ReconfigureBlocked = [];

        public void WaitsForRestart(string option, string instance)
        {
            if (!PendingRestart.TryGetValue(option, out var instances))
                PendingRestart[option] = instances = new(StringComparer.Ordinal);
            instances.Add(instance);
        }
    }

    public async Task<ReconciliationResult<SqlConfiguration>> ReconcileAsync(SqlConfiguration entity, CancellationToken ct)
    {
        logger.LogDebug("Reconciling SqlConfiguration {Name}", entity.Metadata.Name);

        var ns = entity.Metadata.NamespaceProperty;
        var uid = entity.Metadata.Uid;
        var appliedOwners = new List<string>();
        var errors = new List<string>();
        var deferred = new List<string>();
        entity.Status ??= new SqlConfigurationStatus();
        var before = (entity.Status.Phase, entity.Status.ObservedGeneration, entity.Status.MatchedInstances, entity.Status.AppliedInstances);

        // Each kind is listed once per pass; the targets of the other configurations (conflict
        // check) are computed from the same lists instead of one LIST per configuration.
        var allInstances = (await kubernetesClient.ListAsync<SqlInstance>(ns, null, ct)).ToList();
        var allAgs = (await kubernetesClient.ListAsync<SqlAvailabilityGroup>(ns, null, ct)).ToList();
        var targetInstances = SelectInstances(entity, allInstances);
        var targetAgs = SelectAgs(entity, allAgs);

        // Two SqlConfigurations whose selectors overlap and set the same option to
        // different values overwrite each other on every resync — the instance oscillates between two
        // configurations (and flushes its plan cache on each memory flip) with nothing to show for it.
        // Nothing enforced uniqueness; detect the conflict and refuse to be one of the two writers.
        var conflicts = await DetectConflictingConfigurationsAsync(entity, targetInstances, targetAgs, ns, ct);
        if (conflicts.Count > 0)
        {
            var message =
                $"Refusing to apply: {string.Join("; ", conflicts)}. Two SqlConfigurations setting the same option on the " +
                "same instance would overwrite each other on every reconcile. Narrow the selectors, or merge them into one.";
            await eventPublisher.PublishAsync(entity, "ConfigurationConflict", message, "Warning", ct);
            entity.Status.Phase = Phases.Conflict;
            entity.Status.ObservedGeneration = entity.Metadata.Generation ?? 0;
            ConditionOps.Set(entity.Status.Conditions ??= [], "Applied", "False", "ConfigurationConflict", message);
            entity = await kubernetesClient.UpdateStatusAsync(entity, ct);
            return ReconciliationResult<SqlConfiguration>.Success(entity, TimeSpan.FromMinutes(5));
        }

        // A Secret shared by several targets, or several mail accounts, is read once per pass.
        var secrets = new Dictionary<(string Name, string? Key), string?>();
        async Task<string?> SecretAsync(SecretReference? secretRef)
        {
            if (secretRef is null)
                return null;
            var key = (secretRef.Name, secretRef.Key);
            if (!secrets.TryGetValue(key, out var value))
                secrets[key] = value = await SecretValues.TryGetAsync(kubernetesClient, secretRef, ns, ct);
            return value;
        }

        var ledger = ConfigurationLedger.Load(entity);
        var pass = new PassState();
        var targets = ConfigTarget.Build(targetInstances, targetAgs, ns);
        var everyTarget = ConfigTarget.Build(allInstances, allAgs, ns);
        ledger.AdoptReplicaKeys(everyTarget);

        var smtpPasswords = await ReadSmtpPasswordsAsync(entity, SecretAsync);
        var specFingerprint = TargetProgress.Fingerprint([entity.Metadata.Generation?.ToString(CultureInfo.InvariantCulture),
            .. smtpPasswords.OrderBy(p => p.Key, StringComparer.Ordinal).SelectMany(p => new[] { p.Key, p.Value })]);

        // Availability groups reference a SqlConfiguration through
        // spec.instanceTemplate.configurationRef or are selected by labels like instances, and every
        // replica is configured (sp_configure, trace flags and tempdb are per instance).
        foreach (var group in targets.GroupBy(t => (Kind: t.OwnerKind, Name: t.Owner)).OrderBy(g => progress?.FailedLately(uid, OwnerKey(g.Key)) == true))
        {
            var ownerKey = OwnerKey(group.Key);
            try
            {
                var saPassword = await SecretAsync(group.First().SaPasswordRef);
                if (saPassword == null)
                {
                    errors.Add($"{group.Key.Name} (SA password not found)");
                    progress?.Failed(uid, ownerKey);
                    continue;
                }

                var fingerprint = TargetProgress.Fingerprint([specFingerprint, saPassword,
                    .. group.Select(t => $"{t.Key} {t.HasMemorySpec} {t.HasTempDbVolume} {t.AllowsPrivileged}")]);
                // This pass came back for a target that failed: not a reason to go again through the others.
                if (progress?.IsDone(uid, ownerKey, fingerprint) == true)
                {
                    appliedOwners.Add(group.Key.Name);
                    continue;
                }

                // A slot of the target's DDL sessions, shared with the other kinds.
                await using var slot = await targetLimiter.TryForTargetAsync(group.Key.Kind, ns, group.Key.Name, ct);
                if (slot is null)
                {
                    deferred.Add(group.Key.Name);
                    metrics.TargetDeferred("SqlConfiguration");
                    continue;
                }

                var remarks = pass.PendingRestart.Values.Sum(i => i.Count);
                await ApplyToOwnerAsync(entity, group, saPassword, smtpPasswords, ledger, pass, ct);
                appliedOwners.Add(group.Key.Name);
                if (pass.PendingRestart.Values.Sum(i => i.Count) == remarks)
                    progress?.Converged(uid, ownerKey, fingerprint);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Failed to apply config to {Target}: {Error}", group.Key.Name, ex.Message);
                // The condition lists the target only; the error text goes to the event.
                errors.Add(group.Key.Name);
                progress?.Failed(uid, ownerKey);
                await eventPublisher.PublishAsync(entity, "ConfigurationApplyFailed",
                    $"Could not apply the configuration to {group.Key.Name}: {ex.Message}", "Warning", ct);
            }
        }
        var complete = errors.Count == 0 && deferred.Count == 0;
        progress?.EndPass(uid, complete);

        // An instance that left the selection gets back what this configuration changed.
        var revertDeferred = false;
        var selected = targets.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        var everyInstance = everyTarget.ToDictionary(t => t.Key, StringComparer.Ordinal);
        var deselected = new List<ConfigTarget>();
        foreach (var instance in ledger.Instances.Where(i => !selected.Contains(i)).ToList())
        {
            if (everyInstance.TryGetValue(instance, out var former))
                deselected.Add(former);
            else
                ledger.Forget(instance); // gone with its instance
        }
        foreach (var group in deselected.GroupBy(t => (Kind: t.OwnerKind, Name: t.Owner)))
        {
            if (await SecretAsync(group.First().SaPasswordRef) is not { } saPassword)
                continue;
            await using var slot = await targetLimiter.TryForTargetAsync(group.Key.Kind, ns, group.Key.Name, ct);
            if (slot is null)
            {
                metrics.TargetDeferred("SqlConfiguration");
                revertDeferred = true;
                continue;
            }
            var failures = await ConfigTarget.ForEachAsync(group, connectionFactory, saPassword, async (former, connection) =>
            {
                await LoadOwnedAsync(entity, connection, ledger, former.Key, ct);
                await ledger.RevertAsync(sqlServerManager, connection, former, ct);
                await ForgetOwnedAsync(entity, connection, ct);
                await eventPublisher.PublishAsync(entity, "ConfigurationReverted",
                    $"{former.Instance} is no longer selected: the trace flags and sp_configure values this configuration changed were restored", ct: ct);
            }, ct);
            foreach (var (former, error) in failures)
                logger.LogWarning(error, "Could not revert configuration {Name} on deselected {Instance}; will retry", entity.Metadata.Name, former.Key);
        }

        // Update status (slim): counts + condition only; the per-instance applied list is
        // emitted as Events, not stored in etcd. Availability groups count as matched targets.
        var matched = targetInstances.Count + targetAgs.Count;
        // Capture prior roll-ups before overwriting so we only re-stamp LastAppliedTime on a real change.
        // sp_configure is applied idempotently every reconcile; stamping the time unconditionally would
        // make the status byte-unstable, defeating the dedup and causing a self-reconcile hot loop.
        var appliedChanged = false;
        if (errors.Count == 0 && deferred.Count > 0)
        {
            // Neither applied nor failed: what the last complete pass said stands until the next one.
            if (before.ObservedGeneration == 0)
                ConditionOps.Set(entity.Status.Conditions ??= [], "Applied", "False", "TargetBusy",
                    $"Waiting for {string.Join(", ", deferred)}, busy with other resources");
        }
        else
        {
            entity.Status.ObservedGeneration = entity.Metadata.Generation ?? 0;
            entity.Status.Phase = errors.Count == 0 ? (matched == 0 ? "Pending" : "Applied") : "PartiallyApplied";
            entity.Status.MatchedInstances = matched;
            entity.Status.AppliedInstances = appliedOwners.Count;
            appliedChanged = before.ObservedGeneration != entity.Status.ObservedGeneration
                || before.AppliedInstances != appliedOwners.Count
                || before.MatchedInstances != matched;
            if (appliedOwners.Count > 0 && (appliedChanged || entity.Status.LastAppliedTime is null))
                entity.Status.LastAppliedTime = _clock.GetUtcNow().UtcDateTime;
            ConditionOps.Set(entity.Status.Conditions ??= [], "Applied",
                errors.Count == 0 ? "True" : "False",
                errors.Count == 0 ? "ConfigurationApplied" : "PartiallyApplied",
                errors.Count == 0
                    ? $"Applied to {appliedOwners.Count} target(s)"
                    : $"Applied to {appliedOwners.Count}, failed on {errors.Count}: {string.Join(", ", errors)} (see events)");
        }

        // A condition is raised by any target, and only cleared once all of them were gone through.
        if (pass.ReconfigureBlocked.Count > 0)
            ConditionOps.Set(entity.Status.Conditions ??= [], ReconfigureGuard.Condition, "True", ReconfigureGuard.Condition,
                $"sp_configure values armed by someone else wait for a RECONFIGURE on {string.Join("; ", pass.ReconfigureBlocked)}: " +
                "the operator commits nothing there until they are committed or reverted.");
        else if (complete)
            ReconfigureGuard.Clear(entity.Status.Conditions);

        // An option that only takes effect after a restart is otherwise invisible — the value waits
        // in sys.configurations and the behaviour changes at the next unrelated restart, with nothing
        // linking the two. Said until the restart, not only by the pass that set the option.
        if (pass.PendingRestart.Count > 0)
            ConditionOps.Set(entity.Status.Conditions ??= [], "PendingRestart", "True", "RestartRequiredOptionsApplied",
                "Option(s) waiting for a restart: " +
                string.Join("; ", pass.PendingRestart.Select(o => $"{o.Key} on {string.Join(", ", o.Value)}")));
        else if (complete)
            ConditionOps.Set(entity.Status.Conditions ??= [], "PendingRestart", "False", "NoPendingRestart",
                "No configuration change is waiting for a restart");
        if (pass.RestartRequiredApplied.Count > 0)
            await eventPublisher.PublishAsync(entity, "RestartRequired",
                $"sp_configure option(s) {string.Join(", ", pass.RestartRequiredApplied)} were applied but only take " +
                "effect after a SQL Server restart.", "Warning", ct);

        // Success events only when the applied state actually changed.
        if (appliedChanged && appliedOwners.Count > 0)
            await eventPublisher.PublishAsync(entity, "ConfigurationApplied", $"Applied to {string.Join(", ", appliedOwners)}", ct: ct);
        metrics.SetTargets("SqlConfiguration", ns, entity.Metadata.Name, entity.Status.AppliedInstances, matched, errors.Count);

        // The ownership record lives in the status. The annotations earlier versions wrote on
        // the CR itself are removed once imported.
        ledger.Save(entity.Status);
        if (ledger.ImportedLegacyAnnotations && entity.Metadata.Annotations is { } annotations)
        {
            var legacy = annotations.Keys.Where(k => k.StartsWith(ConfigurationLedger.LegacyTraceFlagsAnnotationPrefix, StringComparison.Ordinal))
                .ToDictionary(k => k, _ => (string?)null);
            try
            {
                // A patch of the annotations only — the PUT wrote the spec back as read.
                await kubernetesClient.PatchMetadataAsync(entity, legacy, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not remove the legacy trace-flag annotations of {Name}", entity.Metadata.Name);
            }
        }

        entity = await kubernetesClient.UpdateStatusAsync(entity, ct);
        logger.LogDebug("SqlConfiguration {Name} reconciled ({Applied} applied, {Errors} errors)",
            entity.Metadata.Name, appliedOwners.Count, errors.Count);
        // Partial application retries instead of staying PartiallyApplied forever.
        return errors.Count > 0
            ? ReconciliationResult<SqlConfiguration>.Success(entity, TimeSpan.FromSeconds(30))
            : deferred.Count > 0 || revertDeferred
                ? ReconciliationResult<SqlConfiguration>.Success(entity, TargetLimiterExtensions.BusyRetryDelay)
                : ReconciliationResult<SqlConfiguration>.Success(entity);
    }

    public Task<ReconciliationResult<SqlConfiguration>> DeletedAsync(SqlConfiguration entity, CancellationToken ct)
    {
        logger.LogInformation("SqlConfiguration {Name} deleted", entity.Metadata.Name);
        metrics.ForgetResource("SqlConfiguration", entity.Metadata.NamespaceProperty, entity.Metadata.Name);
        progress?.Forget(entity.Metadata.Uid);
        return Task.FromResult(ReconciliationResult<SqlConfiguration>.Success(entity));
    }

    private static string OwnerKey((string Kind, string Name) owner) => $"{owner.Kind}/{owner.Name}";

    /// <summary>The SMTP password of each mail account, null for an account without one. An account whose
    /// Secret cannot be read is left out: its password on the servers is kept.</summary>
    private async Task<Dictionary<string, string?>> ReadSmtpPasswordsAsync(SqlConfiguration config, Func<SecretReference?, Task<string?>> secret)
    {
        var passwords = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (config.Spec.DatabaseMail is not { Enabled: true, Accounts: { } accounts })
            return passwords;
        foreach (var account in accounts)
        {
            if (account.Smtp.CredentialsSecretRef is not { } secretRef)
            {
                passwords[account.Name] = null;
                continue;
            }
            if (await secret(secretRef) is { } password)
                passwords[account.Name] = password;
            else
                logger.LogWarning("The SMTP credentials of mail account {Account} cannot be read from Secret {Secret}; those of the servers are kept",
                    account.Name, secretRef.Name);
        }
        return passwords;
    }

    /// <summary>Applies the configuration to an instance, or to every replica of an AG. A replica that fails
    /// does not leave the next ones unconfigured; the target is reported failed (and retried) once the
    /// others are done.</summary>
    private async Task ApplyToOwnerAsync(SqlConfiguration entity, IEnumerable<ConfigTarget> servers, string saPassword,
        Dictionary<string, string?> smtpPasswords, ConfigurationLedger ledger, PassState pass, CancellationToken ct)
    {
        var failures = await ConfigTarget.ForEachAsync(servers, connectionFactory, saPassword,
            (server, connection) => ApplyToInstanceAsync(entity, server, connection, smtpPasswords, ledger, pass, ct), ct);
        foreach (var (server, error) in failures)
            logger.LogWarning(error, "Failed to apply config to {Instance}", server.Instance);
        if (failures.Count > 0)
            throw new InvalidOperationException($"not applied on {string.Join("; ", failures.Select(f => $"{f.Server.Instance}: {f.Error.Message}"))}");
    }

    private async Task ApplyToInstanceAsync(SqlConfiguration config, ConfigTarget target, SqlConnection connection,
        Dictionary<string, string?> smtpPasswords, ConfigurationLedger ledger, PassState pass, CancellationToken ct)
    {
        var instanceName = target.Instance;
        // The records of this server complete the status ledger — a recreated configuration
        // still puts back the values it found and turns off the flags it turned on.
        await LoadOwnedAsync(config, connection, ledger, target.Key, ct);
        var owner = ownership is not null ? OwnerOf(config) : null;

        var current = await sqlServerManager.GetConfigAsync(connection, ct: ct);
        var spec = config.Spec.SpConfigure;
        var desiredOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // What THIS instance has of ours to commit. A controller field carried a failed
        // instance's flag over to the next one, whose RECONFIGURE then committed values a DBA had
        // armed there. Set and committed in one batch, refused while a DBA's value is pending.
        var armed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        async Task Apply(string name, int? desired)
        {
            if (desired == null)
                return;
            desiredOptions.Add(name);
            if (current.TryGetValue(name, out var found))
            {
                if (!SpConfigure.Differs(name, found, desired.Value))
                {
                    if (!found.Dynamic && found.InUse != desired.Value)
                        pass.WaitsForRestart(name, instanceName);
                    return;
                }
                // Remember what was there before the operator first changed it.
                ledger.RecordOriginal(target.Key, name, found.Value);
                if (owner is not null)
                    await ownership!.RecordOriginalSettingAsync(connection, name, found.Value, owner, ct);
            }
            armed[name] = desired.Value;
        }

        Task ApplyBool(string name, bool? desired) => Apply(name, desired is { } d ? (d ? 1 : 0) : null);

        async Task ApplyDangerousBool(string name, bool? desired, bool allowDangerous)
        {
            // Enabling a dangerous typed toggle requires spec.allowDangerous; disabling is
            // always permitted. allowDangerous is declared by the author of the CR; the target
            // must opt in too.
            if (desired == true && !allowDangerous)
            {
                await RejectSpConfigureAsync(config, instanceName, name, "dangerous option requires allowDangerous: true", ct);
                return;
            }
            if (desired == true && !target.AllowsPrivileged)
            {
                await RejectSpConfigureAsync(config, instanceName, name, TargetOptInMissing, ct);
                return;
            }
            await ApplyBool(name, desired);
        }

        if (spec != null)
        {
            // When the instance uses spec.memory, skip memory params from SqlConfiguration
            if (target.HasMemorySpec)
            {
                if (spec.MaxServerMemoryMb.HasValue || spec.MinServerMemoryMb.HasValue)
                {
                    logger.LogWarning("SqlConfiguration {Config} defines memory params but instance {Instance} uses spec.memory — ignoring maxServerMemoryMb/minServerMemoryMb",
                        config.Metadata.Name, instanceName);
                    await eventPublisher.PublishAsync(config, "MemoryConfigConflict",
                        $"maxServerMemoryMb/minServerMemoryMb ignored for instance '{instanceName}' (uses spec.memory)", "Warning", ct);
                }
            }
            else
            {
                await Apply("max server memory (MB)", spec.MaxServerMemoryMb);
                await Apply("min server memory (MB)", spec.MinServerMemoryMb);
            }

            await Apply("max degree of parallelism", spec.MaxDegreeOfParallelism);
            await Apply("cost threshold for parallelism", spec.CostThresholdForParallelism);
            await ApplyBool("optimize for ad hoc workloads", spec.OptimizeForAdHocWorkloads);
            await ApplyBool("backup compression default", spec.BackupCompressionDefault);
            await ApplyBool("backup checksum default", spec.DefaultBackupChecksum);
            await ApplyBool("contained database authentication", spec.ContainedDatabaseAuthentication);

            // These typed toggles map to dangerous sp_configure options. Enabling them
            // requires spec.allowDangerous, just like an advanced[] dangerous entry — otherwise a
            // first-class field would silently bypass the allowlist that governs advanced[].
            await ApplyDangerousBool("remote admin connections", spec.RemoteAdminConnections, spec.AllowDangerous);
            await ApplyDangerousBool("clr enabled", spec.ClrEnabled, spec.AllowDangerous);
            await ApplyDangerousBool("cross db ownership chaining", spec.CrossDbOwnershipChaining, spec.AllowDangerous);

            foreach (var param in spec.Advanced ?? [])
            {
                // The memory guard above only covered the TYPED fields, so the very
                // same options could be pushed through advanced[] and fight the SqlInstance memory
                // alignment — max server memory flip-flopping every few minutes, flushing the plan
                // cache on each flip.
                if (target.IsManagedByTheInstance(param.Name))
                {
                    await RejectSpConfigureAsync(config, instanceName, param.Name,
                        "the instance manages its memory through spec.memory; setting it here would make the two writers " +
                        "overwrite each other on every reconcile", ct);
                    continue;
                }

                // Defense in depth: the dangerous-option allowlist is also enforced
                // at admission (SqlConfigurationValidator), but that webhook can be disabled or
                // bypassed. Re-check here, in the privileged reconciler that actually runs
                // sp_configure, so xp_cmdshell/clr/etc. can never be enabled without the explicit
                // allowDangerous opt-in regardless of admission.
                var tier = SpConfigureAllowlist.Classify(param.Name);
                if (tier == SpConfigureAllowlist.Tier.Unknown ||
                    (tier == SpConfigureAllowlist.Tier.Dangerous && !param.AllowDangerous))
                {
                    await RejectSpConfigureAsync(config, instanceName, param.Name,
                        tier == SpConfigureAllowlist.Tier.Unknown
                            ? "not in the sp_configure allowlist"
                            : "dangerous option requires allowDangerous: true", ct);
                    continue;
                }

                if (tier == SpConfigureAllowlist.Tier.Dangerous && param.Value != 0 && !target.AllowsPrivileged)
                {
                    await RejectSpConfigureAsync(config, instanceName, param.Name, TargetOptInMissing, ct);
                    continue;
                }

                await Apply(param.Name, param.Value);
            }
        }

        // An option that left the spec gets back the value the operator found — unless the
        // instance sets it itself now (spec.memory): putting the old value back overwrote its memory
        // alignment, with a RECONFIGURE that flushed the plan cache, until the instance set it again.
        foreach (var (option, original) in ledger.Originals(target.Key))
        {
            if (desiredOptions.Contains(option))
                continue;
            if (!target.IsManagedByTheInstance(option)
                && (!current.TryGetValue(option, out var found) || found.Value != original))
                armed[option] = original;
        }

        // Database Mail needs its option, whatever else is asked of it.
        if (config.Spec.DatabaseMail?.Enabled == true)
        {
            armed.Remove(SpConfigure.DatabaseMail);
            if (!current.TryGetValue(SpConfigure.DatabaseMail, out var mailOption) || mailOption.InUse != 1)
                armed[SpConfigure.DatabaseMail] = 1;
        }

        // RECONFIGURE used to run unconditionally on every pass. RECONFIGURE commits
        // EVERY pending sp_configure value, including one a DBA armed manually and had not
        // committed yet — the operator silently pulled the trigger for them, every few minutes.
        // And when there was something of ours to commit, it still did; now it refuses.
        try
        {
            if (armed.Count > 0)
                await sqlServerManager.ApplyConfigurationAsync(connection, armed, ct);
        }
        catch (ReconfigureBlockedException ex)
        {
            pass.ReconfigureBlocked.Add($"{instanceName}: {string.Join(", ", ex.Pending)}");
            throw;
        }
        foreach (var (name, value) in armed)
        {
            logger.LogInformation("Applied sp_configure '{Name}' = {Value} on {Instance}", name, value, instanceName);
            if (current.TryGetValue(name, out var found) && !found.Dynamic && found.InUse != value)
            {
                pass.RestartRequiredApplied.Add(name);
                pass.WaitsForRestart(name, instanceName);
            }
        }
        // The originals of options that left the spec are forgotten once put back.
        foreach (var (option, _) in ledger.Originals(target.Key).ToList())
            if (!desiredOptions.Contains(option))
            {
                ledger.ForgetOriginal(target.Key, option);
                if (owner is not null)
                    await ownership!.ForgetSettingAsync(connection, option, owner, ct);
            }

        // TraceFlags. The operator only ever disables flags it enabled itself,
        // and never touches unknown ones.
        var desiredFlags = (config.Spec.TraceFlags?.Global ?? []).ToHashSet();
        var startup = (config.Spec.TraceFlags?.Startup ?? []).ToHashSet();
        var ownedByOperator = ledger.TraceFlags(target.Key);
        if (desiredFlags.Count > 0 || ownedByOperator.Count > 0)
        {
            var activeFlags = await sqlServerManager.GetActiveTraceFlagsAsync(connection, ct);

            foreach (var flag in desiredFlags.Except(activeFlags))
            {
                await sqlServerManager.EnableTraceFlagAsync(connection, flag, ct);
                ownedByOperator.Add(flag);
                if (owner is not null)
                    await ownership!.RecordTraceFlagAsync(connection, flag, owner, ct);
                logger.LogInformation("Enabled traceflag {Flag} on {Instance}", flag, instanceName);
            }

            // Only turn off flags WE turned on, that are no longer wanted, and that are not startup
            // flags of this same configuration.
            foreach (var flag in ownedByOperator.Except(desiredFlags).Except(startup).ToList())
            {
                if (activeFlags.Contains(flag))
                {
                    await sqlServerManager.DisableTraceFlagAsync(connection, flag, ct);
                    logger.LogInformation("Disabled traceflag {Flag} on {Instance}", flag, instanceName);
                }
                ownedByOperator.Remove(flag);
                if (owner is not null)
                    await ownership!.ForgetTraceFlagAsync(connection, flag, owner, ct);
            }

            var foreign = activeFlags.Except(desiredFlags).Except(startup).Except(ownedByOperator).ToList();
            if (foreign.Count > 0)
                await eventPublisher.PublishAsync(config, "UnmanagedTraceFlagDetected",
                    $"Trace flag(s) {string.Join(", ", foreign)} are active on {instanceName} but were not enabled by the operator; " +
                    "leaving them alone. List them in traceFlags.global if the operator should manage them.", ct: ct);
        }

        // TempDB files
        if (config.Spec.TempDb != null)
        {
            var tempDbPath = target.HasTempDbVolume ? "/var/opt/mssql/tempdb" : "/var/opt/mssql/data";

            var files = await sqlServerManager.GetTempDbFilesAsync(connection, ct);

            // Relocate existing tempdb files to dedicated volume if needed
            if (target.HasTempDbVolume)
            {
                foreach (var file in files.Where(f => !f.Path.StartsWith(tempDbPath + "/", StringComparison.Ordinal)))
                {
                    var newFileName = $"{tempDbPath}/{Path.GetFileName(file.Path)}";
                    await sqlServerManager.RelocateTempDbFileAsync(connection, file.Name, newFileName, ct);
                    logger.LogInformation("Relocated TempDB file {Name} from {Old} to {New} on {Instance} (requires restart)",
                        file.Name, file.Path, newFileName, instanceName);
                }
            }

            var missing = config.Spec.TempDb.DataFiles - files.Count(f => f.IsData);
            if (missing > 0)
            {
                // SQL Server names the files it creates tempdev, tempdev2, tempdev3…: the numbers follow
                // theirs, and one that is taken is passed over.
                var taken = files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var names = Enumerable.Range(2, taken.Count + missing).Select(n => $"tempdev{n}").Where(n => !taken.Contains(n)).Take(missing).ToList();
                await sqlServerManager.AddTempDbFilesAsync(connection, names, config.Spec.TempDb.InitialSizeMb, config.Spec.TempDb.AutoGrowthMb, tempDbPath, ct);
                logger.LogInformation("Added TempDB file(s) {Files} on {Instance}", string.Join(", ", names), instanceName);
            }
        }

        // The model database settings were accepted and never applied.
        if (config.Spec.ModelDatabase is { } model
            && await sqlServerManager.GetModelDatabaseSettingsAsync(connection, ct) is { } modelNow)
        {
            if (!modelNow.RecoveryModel.Replace("_", "").Equals(model.RecoveryModel.Replace("_", ""), StringComparison.OrdinalIgnoreCase))
                await sqlServerManager.SetModelRecoveryModelAsync(connection, model.RecoveryModel, ct);
            if (modelNow.GrowthMb != model.AutoGrowthMb)
                await sqlServerManager.SetModelFileGrowthAsync(connection, modelNow.LogicalName, model.AutoGrowthMb, ct);
        }

        // Database Mail and the Agent operators
        var mail = config.Spec.DatabaseMail is { Enabled: true } enabled ? enabled : null;
        if ((mail is not null || config.Spec.AgentOperators is not null)
            && await databaseMailManager.ConfigureAsync(connection, mail, config.Spec.AgentOperators, smtpPasswords, ct))
            logger.LogInformation("Database Mail and Agent operators configured on {Instance}", instanceName);

        logger.LogDebug("Configuration applied to {Instance}", instanceName);
    }

    /// <summary>Availability groups this configuration applies to: by
    /// <c>instanceTemplate.configurationRef</c> or by label selector, exactly like instances.</summary>
    private static List<SqlAvailabilityGroup> SelectAgs(SqlConfiguration config, IEnumerable<SqlAvailabilityGroup> all)
        => all.Where(ag => Selects(config, ag)).ToList();

    private static List<SqlInstance> SelectInstances(SqlConfiguration config, IEnumerable<SqlInstance> all)
        => all.Where(instance => Selects(config, instance)).ToList();

    private static bool Selects(SqlConfiguration config, SqlAvailabilityGroup ag)
        => ag.Spec.InstanceTemplate?.ConfigurationRef?.Name == config.Metadata.Name
           || SqlConfigurationResolver.SelectorMatches(config, ag.Metadata.Labels);

    private static bool Selects(SqlConfiguration config, SqlInstance instance)
        => instance.Spec.ConfigurationRef?.Name == config.Metadata.Name
           || SqlConfigurationResolver.SelectorMatches(config, instance.Metadata.Labels);

    /// <summary>
    /// Finds other SqlConfigurations in the namespace whose targets overlap with ours and that set the
    /// same option to a different value. Returns a human-readable description per
    /// conflict; empty when there is none.
    /// </summary>
    private async Task<List<string>> DetectConflictingConfigurationsAsync(
        SqlConfiguration entity, IReadOnlyCollection<SqlInstance> targets, IReadOnlyCollection<SqlAvailabilityGroup> targetAgs,
        string ns, CancellationToken ct)
    {
        var conflicts = new List<string>();
        if (targets.Count == 0 && targetAgs.Count == 0)
            return conflicts;
        var mine = FlattenOptions(entity);
        if (mine.Count == 0)
            return conflicts;

        List<SqlConfiguration> others;
        try
        {
            others = (await kubernetesClient.ListAsync<SqlConfiguration>(ns, null, ct))
                .Where(c => c.Metadata.Name != entity.Metadata.Name)
                .Where(c => c.Metadata.DeletionTimestamp is null)
                .ToList();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Best effort: a conflict we cannot see is not worse than the previous behaviour.
            logger.LogDebug(ex, "Could not list SqlConfigurations to check for conflicts");
            return conflicts;
        }

        foreach (var other in others)
        {
            // The options first: most configurations agree, and their targets need not be looked at.
            var theirs = FlattenOptions(other);
            var opposed = mine.Where(o => theirs.TryGetValue(o.Key, out var otherValue) && otherValue != o.Value).ToList();
            if (opposed.Count == 0)
                continue;
            var shared = targets.Where(i => Selects(other, i)).Select(i => $"SqlInstance/{i.Metadata.Name}")
                .Concat(targetAgs.Where(a => Selects(other, a)).Select(a => $"SqlAvailabilityGroup/{a.Metadata.Name}"))
                .ToList();
            if (shared.Count == 0)
                continue;
            foreach (var (option, value) in opposed)
                conflicts.Add(
                    $"SqlConfiguration '{other.Metadata.Name}' sets '{option}' to {theirs[option]} while this one sets it to {value}, " +
                    $"and both target {string.Join(", ", shared)}");
        }

        return conflicts;
    }

    /// <summary>Every sp_configure option a configuration sets, typed fields and advanced[] alike.</summary>
    private static Dictionary<string, int> FlattenOptions(SqlConfiguration config)
    {
        var options = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sp = config.Spec.SpConfigure;
        if (sp is null)
            return options;

        void Add(string name, int? value)
        {
            if (value.HasValue) options[name] = value.Value;
        }

        Add("max server memory (MB)", sp.MaxServerMemoryMb);
        Add("min server memory (MB)", sp.MinServerMemoryMb);
        Add("max degree of parallelism", sp.MaxDegreeOfParallelism);
        Add("cost threshold for parallelism", sp.CostThresholdForParallelism);
        Add("optimize for ad hoc workloads", sp.OptimizeForAdHocWorkloads is { } o ? (o ? 1 : 0) : null);
        Add("backup compression default", sp.BackupCompressionDefault is { } b ? (b ? 1 : 0) : null);
        Add("backup checksum default", sp.DefaultBackupChecksum is { } bc ? (bc ? 1 : 0) : null);
        Add("contained database authentication", sp.ContainedDatabaseAuthentication is { } c ? (c ? 1 : 0) : null);
        Add("remote admin connections", sp.RemoteAdminConnections is { } r ? (r ? 1 : 0) : null);
        Add("clr enabled", sp.ClrEnabled is { } cl ? (cl ? 1 : 0) : null);
        Add("cross db ownership chaining", sp.CrossDbOwnershipChaining is { } cd ? (cd ? 1 : 0) : null);

        foreach (var param in sp.Advanced ?? [])
            options[param.Name] = param.Value;

        return options;
    }

    private static readonly string TargetOptInMissing =
        $"dangerous option requires the target to carry the annotation {SqlIdentifierRules.AllowPrivilegedRolesAnnotation}=\"true\"";

    /// <summary>Shared rejection path (log + Warning event) for an sp_configure option the reconciler
    /// declines to apply, keeping the advanced[] and typed-toggle gates consistent.</summary>
    private async Task RejectSpConfigureAsync(SqlConfiguration config, string instanceName, string name, string reason, CancellationToken ct)
    {
        logger.LogWarning("Refusing sp_configure '{Name}' on {Instance}: {Reason}", name, instanceName, reason);
        await eventPublisher.PublishAsync(config, "SpConfigureRejected",
            $"sp_configure '{name}' rejected on instance '{instanceName}': {reason}", "Warning", ct);
    }

    // ── What the configuration owns, recorded in each server's msdb ──

    private static ResourceOwner? OwnerOf(SqlConfiguration config)
        => config.Metadata.Uid is { Length: > 0 } uid
            ? new ResourceOwner("SqlConfiguration", config.Metadata.NamespaceProperty, config.Metadata.Name, uid)
            : null;

    /// <summary>The records of this server added to the ledger (the status may have lost them), and
    /// the entries only the status knows (written by earlier versions) recorded here: the status
    /// becomes a cache of what SQL holds.</summary>
    private async Task LoadOwnedAsync(SqlConfiguration config, SqlConnection connection,
        ConfigurationLedger ledger, string instanceKey, CancellationToken ct)
    {
        if (ownership is null || OwnerOf(config) is not { } owner)
            return;
        var recorded = await ownership.GetOwnedChangesAsync(connection, owner, ct);
        var settings = recorded.Settings.Select(s => s.Setting).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (option, value) in ledger.Originals(instanceKey).Where(o => !settings.Contains(o.Option)).ToList())
            await ownership.RecordOriginalSettingAsync(connection, option, value, owner, ct);
        foreach (var flag in ledger.TraceFlags(instanceKey).Except(recorded.TraceFlags).ToList())
            await ownership.RecordTraceFlagAsync(connection, flag, owner, ct);

        foreach (var setting in recorded.Settings)
            ledger.RecordOriginal(instanceKey, setting.Setting, (int)setting.OriginalValue);
        ledger.TraceFlags(instanceKey).UnionWith(recorded.TraceFlags);
    }

    /// <summary>The records of this server dropped once everything is put back.</summary>
    private async Task ForgetOwnedAsync(SqlConfiguration config, SqlConnection connection, CancellationToken ct)
    {
        if (ownership is null || OwnerOf(config) is not { } owner)
            return;
        await ownership.ForgetOwnedChangesAsync(connection, owner, ct);
    }
}
