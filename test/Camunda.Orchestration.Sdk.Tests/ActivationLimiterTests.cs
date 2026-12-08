using Camunda.Orchestration.Sdk.Contract;

namespace Camunda.Orchestration.Sdk.Tests;

/// <summary>
/// The worker's activation limit must hold a useful level under Camunda 8's routine backpressure
/// rate, never fall below capacity/4, and never gate under LEGACY.
/// </summary>
public class ActivationLimiterTests
{
    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 10)]
    [InlineData(3, 10)]
    [InlineData(4, 10)]
    [InlineData(5, 10)]
    [InlineData(7, 10)]
    [InlineData(32, 10)]
    [InlineData(32, 8)]
    [InlineData(100, 10)]
    [InlineData(1000, 16)]
    public void Steady_one_in_n_backpressure_keeps_limit_near_capacity(int capacity, int every)
    {
        var l = ActivationLimiter.Make(capacity, observeOnly: false);
        long sum = 0;
        const int calls = 10_000;
        for (var i = 1; i <= calls; i++)
        {
            sum += l.CurrentLimit;
            if (i % every == 0)
                l.OnBackpressure();
            else
                l.OnHealthy();
            Assert.True(l.CurrentLimit >= Math.Max(1, capacity / 2));
        }
        Assert.True(sum >= 0.9 * capacity * calls, $"average limit {(double)sum / calls:F1} < 90% of {capacity}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(100)]
    public void Sustained_backpressure_floors_at_a_quarter_of_capacity(int capacity)
    {
        var l = ActivationLimiter.Make(capacity, observeOnly: false);
        for (var i = 0; i < 1000; i++)
            l.OnBackpressure();
        Assert.Equal(Math.Max(1, capacity / 4), l.CurrentLimit);
        Assert.True(l.Admits(l.CurrentLimit - 1));
        Assert.False(l.Admits(l.CurrentLimit));
    }

    [Theory]
    [InlineData(10_001)]
    [InlineData(40_000)]
    [InlineData(int.MaxValue)]
    public void Capacity_is_clamped_to_the_slot_maximum(int capacity)
    {
        var l = ActivationLimiter.Make(capacity, observeOnly: false);
        Assert.Equal(KernelLimits.MaxSlots, l.MaxLimit);
        Assert.Equal(WorkerSlotState.Make(capacity).Capacity, l.MaxLimit);
        Assert.Equal(KernelLimits.MaxSlots / 4, l.MinLimit);
    }

    [Fact]
    public void Observe_only_never_gates_below_capacity()
    {
        var l = ActivationLimiter.Make(8, observeOnly: true);
        for (var i = 0; i < 100; i++)
            l.OnBackpressure();
        Assert.Equal(8, l.CurrentLimit);
        Assert.Equal(8, l.EffectiveLimit);
        Assert.True(l.Admits(7));
        Assert.False(l.Admits(8));
    }
}
