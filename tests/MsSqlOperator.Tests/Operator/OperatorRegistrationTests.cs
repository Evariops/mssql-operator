using k8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Client;
using MsSqlOperator.Operator.Registration;
using MsSqlOperator.Operator.Runtime;
using MsSqlOperator.Services.Metrics;

namespace MsSqlOperator.Tests.Operator;

/// <summary>What the registration gives, with the container the process uses.</summary>
public sealed class OperatorRegistrationTests
{
    [Fact]
    public async Task TheCacheOfTheWatches_ServesTheClientAndTheServices()
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<OperatorMetrics>()
            .AddOperator(o => o.Assemblies = [typeof(OperatorOptions).Assembly])
            .AddSingleton<IKubernetes>(new FakeApiServer().Client)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var cache = Assert.IsType<ResourceCache>(services.GetRequiredService<IResourceCache>());
        Assert.IsType<KubernetesClientAdapter>(services.GetRequiredService<IKubernetesClient>());
        Assert.Equal(services.GetServices<IEntityRuntime>().Count(), services.GetServices<IEntityRuntime>().Select(r => r.EntityKind).Distinct().Count());
        // Not the leader: no watch runs, and the answer is "unknown", not "none".
        Assert.Null(cache.List<SqlInstance>());
    }

    [Fact]
    public async Task AProcessWithoutControllers_HasAClientAndNoCache()
    {
        await using var services = new ServiceCollection()
            .AddKubernetesClient()
            .AddSingleton<IKubernetes>(new FakeApiServer().Client)
            .BuildServiceProvider();

        Assert.IsType<KubernetesClientAdapter>(services.GetRequiredService<IKubernetesClient>());
        Assert.Null(services.GetService<IResourceCache>());
    }

    // ── Workers ──

    private static OperatorOptions Configured(params (string Key, string Value)[] settings)
    {
        var options = new OperatorOptions();
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => KeyValuePair.Create<string, string?>("Operator:" + s.Key, s.Value)))
            .Build().GetSection("Operator").Bind(options);
        return options;
    }

    [Theory]
    [InlineData("SqlAvailabilityGroup", 16)]
    [InlineData("SqlAvailabilityGroupDatabase", 8)]
    [InlineData("SqlInstance", 2)]
    public void Workers_ByDefault(string kind, int workers)
        => Assert.Equal(workers, new OperatorOptions().WorkerCountFor(kind));

    [Fact]
    public void Workers_AsConfigured()
    {
        // A count above the default of a kind serves that kind too; one of its own wins over both.
        var options = Configured(("WorkerCount", "12"), ("WorkerCountPerKind:SqlInstance", "3"), ("WorkerCountPerKind:SqlDatabase", "0"));

        Assert.Equal(16, options.WorkerCountFor("SqlAvailabilityGroup"));
        Assert.Equal(12, options.WorkerCountFor("SqlAvailabilityGroupDatabase"));
        Assert.Equal(12, options.WorkerCountFor("SqlUser"));
        Assert.Equal(3, options.WorkerCountFor("SqlInstance"));
        Assert.Equal(1, options.WorkerCountFor("SqlDatabase")); // none would never reconcile
        Assert.Equal(4, Configured(("WorkerCountPerKind:SqlAvailabilityGroup", "4")).WorkerCountFor("SqlAvailabilityGroup"));
    }

    [Fact]
    public void Backoff_OfAnAvailabilityGroup_NeverOutlastsItsHealthCheckInterval()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), OperatorOptions.MaxBackoffFor("SqlAvailabilityGroup"));
        Assert.Equal(TimeSpan.FromMinutes(2), OperatorOptions.MaxBackoffFor("SqlInstance"));
    }
}
