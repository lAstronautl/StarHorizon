namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// Takes the items the Mindustry uplink sends and drops them where its arrow points.
/// It accepts a shipment only while it has room in its queue, so nothing is lost when the floor is full.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryBridgeReceiverComponent : Component
{
    /// <summary>
    /// Most units waiting to be dropped.
    /// </summary>
    [DataField]
    public int MaxQueued = 500;

    /// <summary>
    /// The receiver waits while this many items lie on its output tile.
    /// </summary>
    [DataField]
    public int MaxOutputPile = 8;

    /// <summary>
    /// Stack type and units waiting to be dropped, oldest first.
    /// </summary>
    [ViewVariables]
    public List<(string StackType, int Amount)> Queue = new();

    [ViewVariables]
    public float DropProgress;

    public int QueuedUnits
    {
        get
        {
            var total = 0;
            foreach (var (_, amount) in Queue)
                total += amount;
            return total;
        }
    }
}
