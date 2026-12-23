using k8s;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MsSqlOperator.Operator.Runtime;

namespace MsSqlOperator.Operator.ViewApi;

/// <summary>
/// The <c>extension-apiserver-authentication</c> ConfigMap is watched — a rotation of the
/// front-proxy CA or of the allowed names takes effect at once, instead of within the 10 min the
/// authenticator's TTL allowed. The TTL stays as a fallback; a lost watch relists (ResourceWatcher).
/// </summary>
public sealed class FrontProxyConfigWatcher(IKubernetes client, FrontProxyAuthenticator authenticator, ILogger<FrontProxyConfigWatcher> logger)
    : BackgroundService
{
    private const string Name = "extension-apiserver-authentication";
    private const string Namespace = "kube-system";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Its change is all that matters here: the authenticator reads the content.
        var configMap = new ResourceStream(client, "ConfigMap (front-proxy)", $"api/v1/namespaces/{Namespace}/configmaps", logger,
            fieldSelector: $"metadata.name={Name}", metadataOnly: true);
        var watcher = new ResourceWatcher("ConfigMap (front-proxy)", logger, configMap.ListAsync, configMap.WatchAsync,
            _ => authenticator.Invalidate(),
            (_, _) =>
            {
                logger.LogInformation("Front-proxy configuration changed; reloading it on the next request");
                authenticator.Invalidate();
            },
            stopIfResourceAbsent: true);
        await watcher.RunAsync(stoppingToken).ConfigureAwait(false);
    }
}
