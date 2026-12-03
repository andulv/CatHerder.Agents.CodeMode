namespace CatHerder.Agents.CodeMode.Tests;

// xUnit v2 compatibility for cancellation tokens used by the xUnit v3 suite.
internal static class TestContext
{
    public static TestContextState Current { get; } = new();

    internal sealed class TestContextState
    {
        public CancellationToken CancellationToken => CancellationToken.None;
    }
}
