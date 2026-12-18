using RouterBalancing.Contracts.Updates;

namespace router_balancing_test.Update;

public sealed class ComponentUpdatePlannerTests
{
    [Fact]
    public void Build_AppOnly_DoesNotRestartBackend()
    {
        var manifest = CreateManifest(appChanged: true);

        var plan = ComponentUpdatePlanner.Build(manifest);

        Assert.Equal([ComponentUpdateActionKind.ApplyApp], plan.Actions.Select(action => action.Kind));
        Assert.Equal([ComponentKind.App], plan.Actions.Select(action => action.Component));
    }

    [Fact]
    public void Build_KeeperOnly_UsesOwnerControlledHandoff()
    {
        var manifest = CreateManifest(keeperChanged: true);

        var plan = ComponentUpdatePlanner.Build(manifest);

        Assert.Equal([ComponentUpdateActionKind.KeeperHandoff], plan.Actions.Select(action => action.Kind));
        Assert.Equal([ComponentKind.Keeper], plan.Actions.Select(action => action.Component));
    }

    [Fact]
    public void Build_OwnerOnly_PlansDisconnectAndReconnect()
    {
        var manifest = CreateManifest(ownerChanged: true);

        var plan = ComponentUpdatePlanner.Build(manifest);

        Assert.Equal([ComponentUpdateActionKind.OwnerReconnect], plan.Actions.Select(action => action.Kind));
        Assert.Equal([ComponentKind.Owner], plan.Actions.Select(action => action.Component));
    }

    [Fact]
    public void Build_Combined_OrdersBackendBeforeApp()
    {
        var manifest = CreateManifest(appChanged: true, keeperChanged: true, ownerChanged: true);

        var plan = ComponentUpdatePlanner.Build(manifest);

        Assert.Equal(
            [ComponentUpdateActionKind.KeeperHandoff, ComponentUpdateActionKind.OwnerReconnect,
                ComponentUpdateActionKind.ApplyApp],
            plan.Actions.Select(action => action.Kind));
    }

    [Fact]
    public void Build_UnchangedComponents_AreNotTouched()
    {
        var manifest = CreateManifest();

        var plan = ComponentUpdatePlanner.Build(manifest);

        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void Build_DuplicateComponent_IsRejected()
    {
        var manifest = CreateManifest(appChanged: true);
        manifest.Components.Add(new ComponentPayload(ComponentKind.App, true, "1.0.0",
            [new ComponentFile("App/router-balancing.exe", new string('a', 64))]));

        Assert.Throws<InvalidDataException>(() => ComponentUpdatePlanner.Build(manifest));
    }

    [Fact]
    public void Build_ChangedComponentWithoutFiles_IsRejected()
    {
        var manifest = CreateManifest();
        manifest.Components.Add(new ComponentPayload(ComponentKind.Keeper, true, "1.0.0", []));

        Assert.Throws<InvalidDataException>(() => ComponentUpdatePlanner.Build(manifest));
    }

    [Fact]
    public void Build_InvalidFileHash_IsRejected()
    {
        var manifest = CreateManifest(appChanged: true);
        manifest.Components[0].Files[0] = new ComponentFile("App/router-balancing.exe", "not-a-sha256");

        Assert.Throws<InvalidDataException>(() => ComponentUpdatePlanner.Build(manifest));
    }

    private static ComponentUpdateManifest CreateManifest(bool appChanged = false,
        bool keeperChanged = false, bool ownerChanged = false)
    {
        var manifest = new ComponentUpdateManifest
        {
            ReleaseId = "component-a",
            ProtocolMajor = 1,
            ProtocolMinorMinimum = 0,
            ProtocolMinorMaximum = 0,
        };
        if (appChanged)
            manifest.Components.Add(new ComponentPayload(ComponentKind.App, true, "1.0.0",
                [new ComponentFile("App/router-balancing.exe", new string('a', 64))]));
        if (keeperChanged)
            manifest.Components.Add(new ComponentPayload(ComponentKind.Keeper, true, "1.0.0",
                [new ComponentFile("Keeper/RouterBalancing.Keeper.exe", new string('b', 64))]));
        if (ownerChanged)
            manifest.Components.Add(new ComponentPayload(ComponentKind.Owner, true, "1.0.0",
                [new ComponentFile("Owner/RouterBalancing.SocketOwner.exe", new string('c', 64))]));
        return manifest;
    }
}
