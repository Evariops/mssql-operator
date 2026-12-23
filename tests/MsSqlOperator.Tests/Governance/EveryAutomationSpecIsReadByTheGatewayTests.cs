using k8s;
using k8s.Models;
using MsSqlOperator.Entities.Common;
using MsSqlOperator.Services.Actuation;
using MsSqlOperator.Tests.Fakes;

namespace MsSqlOperator.Tests.Governance;

/// <summary>
/// A resource declaring spec.automation must be read by the gateway: one it does not know runs under
/// the operator's ceiling (Apply) whatever its mode. SqlDatabase was missing — its DROP DATABASE ran
/// in Plan mode in the unit tests.
/// </summary>
public class EveryAutomationSpecIsReadByTheGatewayTests
{
    public static TheoryData<string> Kinds()
    {
        var data = new TheoryData<string>();
        foreach (var type in KindsWithAutomation())
            data.Add(type.Name);
        return data;
    }

    private static IEnumerable<Type> KindsWithAutomation()
        => typeof(AutomationSpec).Assembly.GetTypes()
            .Where(t => t.Namespace == "MsSqlOperator.Entities.V1Alpha1" && t.GetProperty("Spec")?.PropertyType.GetProperty("Automation") is not null);

    [Theory]
    [MemberData(nameof(Kinds))]
    public void TheModeOfTheResource_IsTheOneTheGatewayApplies(string kind)
    {
        var type = KindsWithAutomation().Single(t => t.Name == kind);
        var entity = Activator.CreateInstance(type)!;
        var spec = Activator.CreateInstance(type.GetProperty("Spec")!.PropertyType)!;
        spec.GetType().GetProperty("Automation")!.SetValue(spec, new AutomationSpec { Mode = "Plan" });
        type.GetProperty("Spec")!.SetValue(entity, spec);

        Assert.Equal("Plan", ActuationGateway.AutomationOf(entity)?.Mode);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task TheApprovalUsed_IsRemovedFromTheResource(string kind)
    {
        // An approval left behind would allow the same action again.
        var owner = (IKubernetesObject<V1ObjectMeta>)Activator.CreateInstance(KindsWithAutomation().Single(t => t.Name == kind))!;
        var action = new ActionRequest(ActionType.DropLogin, "server", "1", "drop a login", "login");
        owner.Metadata = new V1ObjectMeta
        {
            Name = "resource",
            NamespaceProperty = "db",
            Annotations = new Dictionary<string, string> { [ActuationGateway.ApproveAnnotation] = action.Id },
        };
        var client = new FakeKubernetesClient();
        var gateway = new ActuationGateway(new ActuationPolicy(new AutomationOptions(), TimeProvider.System), new PlanStore(), client);

        await gateway.RunAsync(owner, action, _ => Task.CompletedTask, CancellationToken.None);

        Assert.Same(owner, Assert.Single(client.PatchMetadataCalls).Entity);
        Assert.False(owner.Metadata.Annotations.ContainsKey(ActuationGateway.ApproveAnnotation));
    }
}
