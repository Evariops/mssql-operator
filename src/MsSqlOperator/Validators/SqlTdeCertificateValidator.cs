using System.Text.RegularExpressions;
using MsSqlOperator.Operator.Webhooks;
using MsSqlOperator.Entities.V1Alpha1;

namespace MsSqlOperator.Validators;

[ValidationWebhook(typeof(SqlTdeCertificate))]
public partial class SqlTdeCertificateValidator : ValidationWebhook<SqlTdeCertificate>
{
    private static readonly string[] MissingPolicies = ["Ignore", "Warn", "Fail"];
    // No TRIPLE_DES_3KEY (deprecated, 64-bit blocks).
    private static readonly string[] Algorithms = ["AES_128", "AES_192", "AES_256"];
    private static readonly string[] NonEncryptedPolicies = ["Encrypt", "Skip", "Warn", "Fail"];
    private static readonly string[] Triggers = ["ManualOnly", "ManualOrInterval", "OnSourceCandidate"];
    private static readonly string[] ApprovalModes = ["Manual", "AutomaticWhenSafe"];

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?\z")]
    private static partial Regex DnsLabel();

    public override ValidationResult Create(SqlTdeCertificate entity, bool dryRun) => Validate(entity, null);
    public override ValidationResult Update(SqlTdeCertificate oldEntity, SqlTdeCertificate entity, bool dryRun)
    {
        // logicalName is the identity of the version/secret chain.
        if (!string.Equals(oldEntity.Spec.Certificate.LogicalName, entity.Spec.Certificate.LogicalName, StringComparison.Ordinal))
            return Fail("certificate.logicalName is immutable. Delete and recreate the resource.", 422);
        return Validate(entity, oldEntity);
    }

    private ValidationResult Validate(SqlTdeCertificate entity, SqlTdeCertificate? old)
    {
        var warnings = new List<string>();

        var targetError = TargetSelectorValidator.Validate(entity.Spec.Target);
        if (targetError != null) return Fail(targetError, 422);

        // Certificate
        var cert = entity.Spec.Certificate;
        if (string.IsNullOrWhiteSpace(cert.LogicalName))
            return Fail("certificate.logicalName is required", 422);

        // logicalName is injected into Secret name templates — enforce DNS-1123 so
        // the generated Secret names are valid instead of failing at runtime.
        if (!DnsLabel().IsMatch(cert.LogicalName) || cert.LogicalName.Length > 63)
            return Fail("certificate.logicalName must be a DNS-1123 label (lowercase alphanumerics and '-', max 63 chars): it becomes part of Secret names", 422);

        // SQL-side certificate names reach DDL — restrict them upfront.
        foreach (var nameRef in cert.Source.KubernetesSecret?.Discovery?.Names ?? [])
            if (Services.SqlServer.SqlIdentifierRules.CheckOptional(nameRef.SqlCertificateName, "discovery.names.sqlCertificateName") is { } certNameErr)
                return Fail(certNameErr, 422);

        var source = cert.Source;
        if (source.Type != "OperatorManaged" && source.Type != "KubernetesSecret")
            return Fail("certificate.source.type must be 'OperatorManaged' or 'KubernetesSecret'", 422);

        if (source.Type == "OperatorManaged")
        {
            if (source.OperatorManaged == null)
                return Fail("certificate.source.operatorManaged is required when type is OperatorManaged", 422);
            if (string.IsNullOrWhiteSpace(source.OperatorManaged.ExpiryDate))
                return Fail("certificate.source.operatorManaged.expiryDate is required", 422);

            // Strict date parsing — "banana" used to pass admission and explode
            // mid-generation; and only standard RSA key lengths are accepted.
            if (!DateTimeOffset.TryParseExact(source.OperatorManaged.ExpiryDate,
                    Services.SqlServer.SqlQuoting.AcceptedDateFormats,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out _))
                return Fail($"certificate.source.operatorManaged.expiryDate '{source.OperatorManaged.ExpiryDate}' is not a valid ISO 8601 date (yyyy-MM-dd)", 422);

            if (source.OperatorManaged.KeyLength is not (2048 or 3072 or 4096))
                return Fail("certificate.source.operatorManaged.keyLength must be 2048, 3072 or 4096", 422);

            // The certificate is created by CREATE CERTIFICATE, which has no key-length option.
            var keyLengths = new UnimplementedFields(warnings);
            keyLengths.Check("certificate.source.operatorManaged.keyLength", source.OperatorManaged.KeyLength,
                old?.Spec.Certificate.Source.OperatorManaged is not null, old?.Spec.Certificate.Source.OperatorManaged?.KeyLength ?? 0,
                v => v == 2048, "CREATE CERTIFICATE has no key-length option: SQL Server generates a 2048-bit key.");
            if (keyLengths.Error is { } keyLengthErr)
                return Fail(keyLengthErr, 422);
        }

        if (source.Type == "KubernetesSecret" && source.KubernetesSecret != null
            && source.KubernetesSecret.ActivationPolicy is not ("SecretRole" or "NewestReadyCandidate"))
            return Fail("certificate.source.kubernetesSecret.activationPolicy must be SecretRole or NewestReadyCandidate", 422);

        if (source.Type == "KubernetesSecret")
        {
            if (source.KubernetesSecret == null)
                return Fail("certificate.source.kubernetesSecret is required when type is KubernetesSecret", 422);

            var discovery = source.KubernetesSecret.Discovery;
            var hasNames = discovery.Names is { Count: > 0 };
            var hasLabels = discovery.MatchLabels is { Count: > 0 };
            if (!hasNames && !hasLabels)
                return Fail("certificate.source.kubernetesSecret.discovery must specify names or matchLabels", 422);
            // names and matchLabels are mutually exclusive
            if (hasNames && hasLabels)
                return Fail("certificate.source.kubernetesSecret.discovery: names and matchLabels are mutually exclusive", 422);
        }

        // S3 backup validation
        var s3 = cert.BackupToS3;
        if (s3 != null)
        {
            if (string.IsNullOrWhiteSpace(s3.Connection.Endpoint))
                return Fail("certificate.backupToS3.connection.endpoint is required", 422);
            if (string.IsNullOrWhiteSpace(s3.Connection.Bucket))
                return Fail("certificate.backupToS3.connection.bucket is required", 422);
            //
            if (string.IsNullOrWhiteSpace(s3.Connection.ClusterName))
                return Fail("certificate.backupToS3.connection.clusterName is required", 422);
            if (string.IsNullOrWhiteSpace(s3.Connection.CredentialsSecretRef.Name))
                return Fail("certificate.backupToS3.connection.credentialsSecretRef.name is required", 422);

            var enc = s3.Encryption;
            if (enc.Type != "AesKey" && enc.Type != "EnvelopeEncryption")
                return Fail("certificate.backupToS3.encryption.type must be 'AesKey' or 'EnvelopeEncryption'", 422);

            if (enc.Type == "AesKey" && (enc.AesKey == null || string.IsNullOrWhiteSpace(enc.AesKey.KeySecretRef.Name)))
                return Fail("certificate.backupToS3.encryption.aesKey.keySecretRef.name is required", 422);

            if (enc.Type == "EnvelopeEncryption" && (enc.EnvelopeEncryption == null || string.IsNullOrWhiteSpace(enc.EnvelopeEncryption.PublicKeySecretRef.Name)))
                return Fail("certificate.backupToS3.encryption.envelopeEncryption.publicKeySecretRef.name is required", 422);
        }

        // Database scope validation
        var selector = entity.Spec.Databases.Selector;
        if (!selector.AllUserDatabases && selector.Names is not { Count: > 0 } && selector.NamePatterns is not { Count: > 0 })
            return Fail("databases.selector must specify allUserDatabases, names, or namePatterns", 422);

        if (!MissingPolicies.Contains(selector.MissingDatabasePolicy))
            return Fail($"databases.selector.missingDatabasePolicy must be one of: {string.Join(", ", MissingPolicies)}", 422);

        var policy = entity.Spec.Databases.Policy;
        if (!Algorithms.Contains(policy.EncryptionAlgorithm))
            return Fail($"databases.policy.encryptionAlgorithm must be one of: {string.Join(", ", Algorithms)}", 422);

        if (!NonEncryptedPolicies.Contains(policy.NonEncryptedDatabasePolicy))
            return Fail($"databases.policy.nonEncryptedDatabasePolicy must be one of: {string.Join(", ", NonEncryptedPolicies)}", 422);

        // Rotation validation
        var rotation = entity.Spec.Rotation;
        if (rotation != null)
        {
            //
            if (rotation.Mode != "ProtectorOnly" && rotation.Mode != "ProtectorAndDekRegenerate")
                return Fail("rotation.mode must be 'ProtectorOnly' or 'ProtectorAndDekRegenerate'", 422);

            if (!Triggers.Contains(rotation.Trigger))
                return Fail($"rotation.trigger must be one of: {string.Join(", ", Triggers)}", 422);

            //
            if (rotation.MaxParallelTargets < 1)
                return Fail("rotation.maxParallelTargets must be >= 1", 422);

            //
            if (rotation.Trigger == "ManualOrInterval" && rotation.IntervalDays < 1)
                return Fail("rotation.intervalDays must be >= 1 when trigger is ManualOrInterval", 422);

            //
            if (rotation.Mode == "ProtectorAndDekRegenerate" && rotation.DekRegeneration == null)
                return Fail("rotation.dekRegeneration is required when mode is ProtectorAndDekRegenerate", 422);

            //
            if (rotation.DekRegeneration != null && rotation.DekRegeneration.MaxParallelDatabasesPerTarget < 1)
                return Fail("rotation.dekRegeneration.maxParallelDatabasesPerTarget must be >= 1", 422);

            if (!ApprovalModes.Contains(rotation.Retirement.ApprovalMode))
                return Fail($"rotation.retirement.approvalMode must be one of: {string.Join(", ", ApprovalModes)}", 422);

            // The operator never drops a superseded certificate (status condition
            // CertificateRetirement=NotImplemented) — the retirement knobs that promise otherwise are refused.
            var retirement = rotation.Retirement;
            var oldRetirement = old?.Spec.Rotation?.Retirement;
            var hasOld = oldRetirement is not null;
            var fields = new UnimplementedFields(warnings);
            fields.Check("rotation.retirement.approvalMode", retirement.ApprovalMode, hasOld, oldRetirement?.ApprovalMode ?? "",
                m => m == "Manual", "AutomaticWhenSafe is not implemented: the operator never drops a superseded certificate.");
            fields.Check("rotation.retirement.requireFreshFullBackupAfterRotation", retirement.RequireFreshFullBackupAfterRotation,
                hasOld, oldRetirement?.RequireFreshFullBackupAfterRotation ?? true, v => v,
                "false is not implemented: certificates are never retired, with or without a backup.");
            fields.Check("rotation.retirement.requireLogBackupAfterDekRegeneration", retirement.RequireLogBackupAfterDekRegeneration,
                hasOld, oldRetirement?.RequireLogBackupAfterDekRegeneration ?? true, v => v,
                "false is not implemented: certificates are never retired, with or without a backup.");
            if (fields.Error is { } retirementErr)
                return Fail(retirementErr, 422);
        }

        return Success(warnings.ToArray());
    }
}
