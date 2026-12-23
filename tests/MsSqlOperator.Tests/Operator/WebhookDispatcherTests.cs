using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MsSqlOperator.Entities.V1Alpha1;
using MsSqlOperator.Operator.Registration;
using MsSqlOperator.Operator.Webhooks;
using MsSqlOperator.Validators;

namespace MsSqlOperator.Tests.Operator;

public class WebhookDispatcherTests
{
    private static WebhookDispatcher BuildDispatcher()
    {
        var services = new ServiceCollection();
        services.AddScoped<SqlInstanceValidator>();
        var provider = services.BuildServiceProvider();
        var options = new OperatorOptions { Assemblies = [typeof(SqlInstance).Assembly] };
        return new WebhookDispatcher(provider, options, NullLogger<WebhookDispatcher>.Instance);
    }

    private static JsonElement ToJsonElement(object obj)
        => JsonSerializer.Deserialize<JsonElement>(KubernetesJson.Serialize(obj));

    [Fact]
    public async Task ValidateAsync_CreateValidInstance_DeserializesAndAllows()
    {
        // Regression: the dispatcher resolved KubernetesJson.Deserialize<T> by reflection and
        // matched on a single string parameter. KubernetesClient's overload is
        // (string, JsonSerializerOptions?), so .First() threw "Sequence contains no matching
        // element" and every admission request was denied with HTTP 500.
        var dispatcher = BuildDispatcher();

        var instance = new SqlInstance
        {
            ApiVersion = "mssql-operator.evariops.com/v1alpha1",
            Kind = "SqlInstance",
            Metadata = new V1ObjectMeta { Name = "t", NamespaceProperty = "default" },
            Spec = new SqlInstanceSpec { Mode = "SingleNode", Version = "2022", Edition = "Developer", Memory = new MsSqlOperator.Entities.Common.MemorySpec { Total = "4Gi" } }
        };

        var review = new AdmissionReview
        {
            Request = new AdmissionRequest
            {
                Uid = "req-1",
                Operation = "CREATE",
                Object = ToJsonElement(instance)
            }
        };

        var result = await dispatcher.ValidateAsync("sqlinstance", review, CancellationToken.None);

        Assert.NotNull(result.Response);
        Assert.Equal("req-1", result.Response!.Uid);
        Assert.True(result.Response.Allowed);
        Assert.NotEqual(500, (result.Response.Status?.Code));
    }

    [Fact]
    public async Task ValidateAsync_CreateInvalidInstance_DeniesWithoutServerError()
    {
        // An invalid spec must be a clean validation denial, not a 500 dispatcher error.
        var dispatcher = BuildDispatcher();

        var instance = new SqlInstance
        {
            ApiVersion = "mssql-operator.evariops.com/v1alpha1",
            Kind = "SqlInstance",
            Metadata = new V1ObjectMeta { Name = "t", NamespaceProperty = "default" },
            Spec = new SqlInstanceSpec { Mode = "NotAMode", Version = "2022", Edition = "Developer" }
        };

        var review = new AdmissionReview
        {
            Request = new AdmissionRequest
            {
                Uid = "req-2",
                Operation = "CREATE",
                Object = ToJsonElement(instance)
            }
        };

        var result = await dispatcher.ValidateAsync("sqlinstance", review, CancellationToken.None);

        Assert.NotNull(result.Response);
        Assert.False(result.Response!.Allowed);
        Assert.NotEqual(500, (result.Response.Status?.Code));
    }

    private static SqlInstance Instance(string mode, string? annotation = null, bool deleting = false) => new()
    {
        ApiVersion = "mssql-operator.evariops.com/v1alpha1",
        Kind = "SqlInstance",
        Metadata = new V1ObjectMeta
        {
            Name = "t",
            NamespaceProperty = "default",
            Annotations = annotation is null ? null : new Dictionary<string, string> { [annotation] = "x" },
            DeletionTimestamp = deleting ? DateTime.UnixEpoch : null,
        },
        Spec = new SqlInstanceSpec { Mode = mode, Version = "2022", Edition = "Developer" },
    };

    private static async Task<AdmissionResponse> UpdateAsync(SqlInstance old, SqlInstance next)
        => (await BuildDispatcher().ValidateAsync("sqlinstance", new AdmissionReview
        {
            Request = new AdmissionRequest { Uid = "u", Operation = "UPDATE", OldObject = ToJsonElement(old), Object = ToJsonElement(next) },
        }, CancellationToken.None)).Response!;

    [Fact]
    public async Task UpdateThatLeavesAnInvalidSpecAsItIs_IsAllowed_AndSaid()
    {
        // The operator could neither add nor remove its finalizer on such an object: it stayed in Terminating.
        var response = await UpdateAsync(Instance("NotAMode"), Instance("NotAMode", annotation: "note", deleting: true));

        Assert.True(response.Allowed);
        Assert.Contains("spec is not valid", Assert.Single(response.Warnings!));
    }

    [Theory]
    [InlineData("NotAMode", "NorThisOne", false)]
    [InlineData("SingleNode", "NotAMode", false)]
    [InlineData("SingleNode", "NotAMode", true)]
    public async Task UpdateThatChangesTheSpec_IsJudged_EvenDuringADeletion(string before, string after, bool deleting)
        => Assert.False((await UpdateAsync(Instance(before), Instance(after, deleting: deleting))).Allowed);

    [ValidationWebhook(typeof(V1ConfigMap))]
    private sealed class ThrowingValidator : ValidationWebhook<V1ConfigMap>
    {
        public override ValidationResult Create(V1ConfigMap entity, bool dryRun) => throw entity.Metadata.Name switch
        {
            "invalid" => new ArgumentException("not a name"),
            _ => new InvalidOperationException("a detail of the operator"),
        };
    }

    [Theory]
    [InlineData("invalid", 422, "not a name")]
    [InlineData("broken", 500, "internal validation error; see operator logs")]
    public async Task ValidatorThatThrows_Refuses(string name, int code, string message)
    {
        var services = new ServiceCollection().AddScoped<ThrowingValidator>().BuildServiceProvider();
        var dispatcher = new WebhookDispatcher(services, new OperatorOptions { Assemblies = [typeof(ThrowingValidator).Assembly] },
            NullLogger<WebhookDispatcher>.Instance);

        var response = (await dispatcher.ValidateAsync("configmap", new AdmissionReview
        {
            Request = new AdmissionRequest { Operation = "CREATE", Object = ToJsonElement(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = name } }) },
        }, CancellationToken.None)).Response!;

        Assert.False(response.Allowed);
        Assert.Equal((code, message), (response.Status!.Code, response.Status.Message));
    }

    [Fact]
    public async Task Endpoint_ReadsTheReviewFromTheBody()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(BuildDispatcher());
        builder.Services.AddSingleton<EvictionWebhook>(_ => throw new InvalidOperationException("not called here"));
        await using var app = builder.Build();
        app.MapValidationWebhooks();
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        async Task<(System.Net.HttpStatusCode, string)> PostAsync(string body)
        {
            using var response = await http.PostAsync("/validate/sqlinstance", new StringContent(body), TestContext.Current.CancellationToken);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }

        var review = new AdmissionReview
        {
            Request = new AdmissionRequest { Uid = "é-1", Operation = "CREATE", Object = ToJsonElement(Instance("NotAMode")) },
        };
        var (status, answer) = await PostAsync(KubernetesJson.Serialize(review));
        Assert.Equal(System.Net.HttpStatusCode.OK, status);
        var parsed = KubernetesJson.Deserialize<AdmissionReview>(answer).Response!;
        Assert.Equal(("é-1", false), (parsed.Uid, parsed.Allowed));

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await PostAsync("{ not json")).Item1);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await PostAsync("null")).Item1);
    }
}
