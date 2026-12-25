using CasCap.Models;

namespace CasCap.Api.AzureDevOps.Tests.Integration;

/// <summary>Asserts preview outcomes without printing server responses or submitted YAML.</summary>
internal static class PreviewAssertions
{
    /// <summary>Checks that Azure DevOps accepted the submitted document.</summary>
    public static void Accepted(PipelineValidationResult result)
        => Assert.True(result.IsValid, "Azure DevOps rejected the submitted YAML; check validation resources and permissions.");

    /// <summary>Checks for the expected rejection without exposing the response.</summary>
    public static void RejectedForReason(PipelineValidationResult result, string reason)
    {
        Assert.False(result.IsValid);
        Assert.True(result.Message?.Contains(reason, StringComparison.OrdinalIgnoreCase) == true,
            $"Azure DevOps rejected the YAML without the expected reason: {reason}.");
    }
}
