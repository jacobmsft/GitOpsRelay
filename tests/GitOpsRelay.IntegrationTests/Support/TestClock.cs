namespace GitOpsRelay.IntegrationTests;

/// <summary>A clock tests can move forward; timers still run in real time.</summary>
internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}
