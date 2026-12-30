namespace NsgHomeControl.Connectors;

public enum CloudFailure
{
    /// <summary>User name or password are wrong: trying again does not help and may lock the account.</summary>
    BadCredentials,

    /// <summary>The stored sign-in ran out: sign in again with the password.</summary>
    SignedOut,

    /// <summary>The cloud turned the request away (rate limit, firewall): wait, then try less often.</summary>
    Rejected,

    /// <summary>Not reachable, maintenance or a server error: try again later.</summary>
    Unavailable,

    /// <summary>An answer nobody expected: the interface may have changed.</summary>
    Unexpected,
}

/// <summary>What went wrong in a vendor's cloud. The message never carries a password, a token or a whole answer.</summary>
public sealed class CloudException(CloudFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public CloudFailure Failure { get; } = failure;

    /// <summary>A name for the few cases a connector tells apart from the rest of its kind.</summary>
    public string? Code { get; init; }
}
