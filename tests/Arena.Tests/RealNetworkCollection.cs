namespace Arena.Tests;

/// <summary>
/// Tests that use real sockets and measure real time. xUnit normally runs
/// test classes in parallel; these share one collection so they run one at
/// a time and don't slow each other down and skew the timings.
/// </summary>
[CollectionDefinition(Name)]
public sealed class RealNetworkCollection
{
    public const string Name = "Real network";
}
