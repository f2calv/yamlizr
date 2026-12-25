using CasCap.Api.AzureDevOps.Tests.Integration;
using CasCap.Models;
using Xunit.Sdk;

namespace CasCap.Api.AzureDevOps.Tests.Unit;

/// <summary>Tests privacy-safe diagnostics for live preview failures.</summary>
[Trait("Category", "PreviewDiagnostics")]
public class PreviewAssertionsTests
{
    private const string SensitiveContent = "synthetic-sensitive-content";

    [Fact]
    public void Accepted_RejectedResponse_DoesNotIncludeServerContent()
    {
        var result = new PipelineValidationResult { IsValid = false, Message = SensitiveContent };

        var exception = Assert.ThrowsAny<XunitException>(() => PreviewAssertions.Accepted(result));

        Assert.DoesNotContain(SensitiveContent, exception.Message);
        Assert.Contains("rejected", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectedForReason_UnexpectedResponse_DoesNotIncludeServerContent()
    {
        var result = new PipelineValidationResult { IsValid = false, Message = SensitiveContent };

        var exception = Assert.ThrowsAny<XunitException>(() => PreviewAssertions.RejectedForReason(result, "expected reason"));

        Assert.DoesNotContain(SensitiveContent, exception.Message);
        Assert.Contains("expected reason", exception.Message);
    }
}
