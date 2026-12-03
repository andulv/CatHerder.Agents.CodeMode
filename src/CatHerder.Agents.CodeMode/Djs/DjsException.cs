namespace CatHerder.Agents.CodeMode.Djs;

public enum DjsErrorKind { Script, Fuel, Timeout, Limit, Sandbox }

public sealed class DjsException(DjsErrorKind kind, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public DjsErrorKind Kind { get; } = kind;
}

/// <summary>An error whose message is safe to disclose to the script.</summary>
public sealed class DjsHostException(string message) : Exception(message);
