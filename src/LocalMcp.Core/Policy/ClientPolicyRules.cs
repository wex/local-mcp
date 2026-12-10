using LocalMcp.Core.Contracts;

namespace LocalMcp.Core.Policy;

/// <summary>Validation of a <see cref="ClientPolicy"/>, shared by the store and the Clients page.</summary>
public static class ClientPolicyRules
{
    /// <summary>The longest per-call time cap a policy may set.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(1);

    /// <summary>Problems with the policy, one sentence each; empty when it is valid.</summary>
    public static IReadOnlyList<string> Check(ClientPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var errors = new List<string>();
        if (policy.AllowedProfiles is null || policy.AllowedProfiles.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add("Each allowed profile must have a name.");
        }

        if (policy.MaxRows is <= 0)
        {
            errors.Add("The row cap must be a positive number.");
        }

        if (policy.MaxBytes is <= 0)
        {
            errors.Add("The size cap must be a positive number of bytes.");
        }

        if (policy.Timeout is { } timeout && (timeout < TimeSpan.FromSeconds(1) || timeout > MaxTimeout))
        {
            errors.Add("The time cap must be between 1 second and 1 hour.");
        }

        return errors;
    }
}
