namespace LiveViewEngine.Core.Runtime.WorkEvents;

internal sealed class RemoveSubscriptionRuntimeWork(
    CollectionRuntime runtime,
    SubscriptionKey key
) : RuntimeWorkItem<IReadOnlyList<ViewDelta>>
{
    protected override IReadOnlyList<ViewDelta> ExecuteCore() => runtime.RemoveSubscription(key);
}
