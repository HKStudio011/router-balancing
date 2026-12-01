using RouterBalancing.Core.Engine;

namespace RouterBalancing.Keeper.Generations;

/// <summary>Fence dispatch của new Holding mà không đóng băng queue của old DrainingIngress.</summary>
public sealed class KeeperDispatchGate(DrainGate drainGate)
{
    /// <summary>Có cho phép tạo execution mới hay không.</summary>
    public bool DispatchAllowed => !drainGate.IsDraining;

    /// <summary>Giữ request trong queue nhưng chặn resolve/slot/upstream side effect.</summary>
    public void Hold() => drainGate.BeginDrain();

    /// <summary>Mở dispatch sau standalone activation, activation commit hoặc old reactivation.</summary>
    public void Allow() => drainGate.CancelDrain();
}
