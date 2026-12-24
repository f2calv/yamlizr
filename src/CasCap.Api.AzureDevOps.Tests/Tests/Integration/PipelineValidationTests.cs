using CasCap.Models;

namespace CasCap.Api.AzureDevOps.Tests.Integration;

/// <summary>
/// Submits YAML to the Azure DevOps pipeline preview endpoint, which parses it and expands its
/// templates without queueing anything.
/// </summary>
/// <remarks>
/// A schema check proves a document is well formed; this proves Azure DevOps will accept it, which
/// is the only claim that matters for generated output. See issue #366.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Category", "Live")]
public class PipelineValidationTests(ITestOutputHelper output) : TestBase(output)
{
    private const string NoValidationPipeline =
        "No validation pipeline configured, set CasCap:AzureDevOpsOptions:ValidationPipelineId to the id of yamlizr.test.validation.";

    private bool CanValidate => IsConfigured
        && Options.ValidationPipelineId.HasValue
        && !string.IsNullOrWhiteSpace(Options.OrganisationUri)
        && !string.IsNullOrWhiteSpace(Options.Project);

    [Fact]
    public async Task WellFormedYaml_IsAccepted()
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);

        var result = await Validate("""
            pool:
              vmImage: ubuntu-latest
            steps:
            - script: echo hello
              displayName: Say hello
            """);

        Assert.True(result.IsValid, result.Message);
        Assert.NotNull(result.FinalYaml);
        Assert.NotEmpty(result.FinalYaml);
    }

    //the generator emitted exactly this until the identifier sanitiser was added
    [Fact]
    public async Task JobNameWithAnIllegalCharacter_IsRejected()
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);

        var result = await Validate("""
            pool:
              vmImage: ubuntu-latest
            jobs:
            - job: Phase three, fan-in
              steps:
              - script: echo hello
            """);

        Assert.False(result.IsValid);
        Assert.Contains("invalid name", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    //the generator emitted exactly this until template parameters became a sequence
    [Fact]
    public async Task TemplateParametersAsAMapping_AreRejected()
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);

        var result = await Validate("""
            parameters:
              greeting: hello
            steps:
            - script: echo ${{ parameters.greeting }}
            """);

        Assert.False(result.IsValid);
        Assert.Contains("mapping was not expected", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GeneratedIdentifiers_AreAccepted()
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);

        //mirrors the shape yamlizr now emits for a multi-phase build, including a fan-in
        var result = await Validate("""
            pool:
              vmImage: ubuntu-latest
            jobs:
            - job: Phase_one_0
              displayName: Phase one
              steps:
              - script: echo one
            - job: Phase_two_1
              displayName: Phase two
              dependsOn:
              - Phase_one_0
              steps:
              - script: echo two
            - job: Phase_three_fan_in_2
              displayName: Phase three, fan-in
              dependsOn:
              - Phase_one_0
              - Phase_two_1
              condition: succeededOrFailed()
              steps:
              - script: echo three
            """);

        Assert.True(result.IsValid, result.Message);
    }

    /// <summary>
    /// Converts a definition whose phase names contain characters that are illegal in a YAML
    /// identifier, then asks Azure DevOps to parse the result.
    /// </summary>
    /// <remarks>
    /// The only test that runs the generator and validates what it actually produced. The samples
    /// above would still pass if the generator regressed, because they are hand written; this one
    /// fails, which is what makes it a regression test rather than a demonstration.
    /// </remarks>
    [Fact]
    public async Task GeneratedYaml_ForPhaseNamesNeedingSanitising_IsAccepted()
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);

        await AssertGeneratedYamlIsAccepted("Phase one", "Phase two", "Phase three, fan-in");
    }

    //https://github.com/f2calv/yamlizr/issues/368
    [Fact]
    public async Task GeneratedYaml_ForPhasesSharingOneName_IsAccepted()
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);

        await AssertGeneratedYamlIsAccepted("Agent job", "Agent job", "Agent job");
    }

    // https://github.com/f2calv/yamlizr/issues/428
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedYaml_WithoutAutomaticTriggers_IsAccepted(bool release)
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);
        var taskMap = YamlizrTestData.TaskMap("CmdLine", 2, "script");
        Pipeline? pipeline;
        if (release)
        {
            var definition = YamlizrTestData.ReleaseDefinition("Dev");
            var task = definition.Environments[0].DeployPhases[0].WorkflowTasks[0];
            task.Version = "2.*";
            task.Inputs["script"] = "echo hello";
            pipeline = YamlizrTestData.Generator(definition, taskMap).GenPipeline();
        }
        else
        {
            var step = YamlizrTestData.Step(
                YamlizrTestData.KnownTaskId,
                versionSpec: "2.*",
                inputs: new Dictionary<string, string> { ["script"] = "echo hello" });
            pipeline = YamlizrTestData.Generator(YamlizrTestData.BuildDefinition(step), taskMap).GenPipeline();
        }
        Assert.NotNull(pipeline);

        var result = await Validate(pipeline.ToString());

        Assert.True(result.IsValid, result.Message);
    }

    // https://github.com/f2calv/yamlizr/issues/374
    [Fact]
    public async Task GeneratedYaml_WithDeploymentEnvironment_IsAccepted()
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);
        var release = YamlizrTestData.ReleaseDefinitionWithPhases("Prod", "deploy", "Second");
        var environment = release.Environments[0];
        environment.PreDeployApprovals = new Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.ReleaseDefinitionApprovals
        {
            Approvals = [new() { IsAutomated = false }],
        };
        foreach (var phase in environment.DeployPhases)
        {
            phase.WorkflowTasks[0].Version = "2.*";
            phase.WorkflowTasks[0].Inputs["script"] = "echo hello";
        }
        var taskMap = YamlizrTestData.TaskMap("CmdLine", 2, "script");
        var pipeline = YamlizrTestData.Generator(release, taskMap).GenPipeline();
        Assert.NotNull(pipeline);

        var result = await Validate(pipeline.ToString());

        Assert.True(result.IsValid, result.Message);
    }

    // https://github.com/f2calv/yamlizr/issues/427
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedYaml_WithReleaseStartRules_IsAccepted(bool targetServer)
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);
        var release = YamlizrTestData.ReleaseDefinition("Dev", "Test", "FanIn", "Manual", "Blocked");
        var conditionType = Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions.ConditionType.EnvironmentState;
        release.Environments[2].Conditions =
        [
            new() { ConditionType = conditionType, Name = "Dev", Value = "4" },
            new() { ConditionType = conditionType, Name = "Test", Value = "4" },
        ];
        release.Environments[3].Conditions = [];
        release.Environments[4].Conditions =
        [
            new()
            {
                ConditionType = Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions.ConditionType.Artifact,
                Name = "sample",
                Value = "main",
            },
        ];
        foreach (var environment in release.Environments)
        {
            var phase = (Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.AgentBasedDeployPhase)environment.DeployPhases[0];
            phase.WorkflowTasks[0].Version = "2.*";
            phase.WorkflowTasks[0].Inputs["script"] = "echo hello";
        }
        var taskMap = YamlizrTestData.TaskMap("CmdLine", 2, "script");
        var pipeline = YamlizrTestData.Generator(release, taskMap, targetServer: targetServer).GenPipeline();
        Assert.NotNull(pipeline);

        var result = await Validate(pipeline.ToString());

        Assert.True(result.IsValid, result.Message);
    }

    // https://github.com/f2calv/yamlizr/issues/376
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedYaml_WithSingleJobSettings_IsAccepted(bool release)
    {
        Assert.SkipUnless(CanValidate, NoValidationPipeline);
        var taskMap = YamlizrTestData.TaskMap("CmdLine", 2, "script");
        Pipeline? pipeline;
        if (release)
        {
            var definition = YamlizrTestData.ReleaseDefinition("Dev");
            var environment = definition.Environments[0];
            environment.Variables["sample"] = new Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.ConfigurationVariableValue { Value = "value" };
            var phase = (Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.AgentBasedDeployPhase)environment.DeployPhases[0];
            phase.DeploymentInput.Condition = "always()";
            phase.DeploymentInput.TimeoutInMinutes = 30;
            phase.DeploymentInput.JobCancelTimeoutInMinutes = 5;
            phase.WorkflowTasks[0].Version = "2.*";
            phase.WorkflowTasks[0].Inputs["script"] = "echo hello";
            pipeline = YamlizrTestData.Generator(definition, taskMap).GenPipeline();
        }
        else
        {
            var step = YamlizrTestData.Step(
                YamlizrTestData.KnownTaskId,
                versionSpec: "2.*",
                inputs: new Dictionary<string, string> { ["script"] = "echo hello" });
            var definition = YamlizrTestData.BuildDefinition(step);
            var phase = ((Microsoft.TeamFoundation.Build.WebApi.DesignerProcess)definition.Process).Phases[0];
            phase.Condition = "always()";
            phase.JobTimeoutInMinutes = 30;
            phase.JobCancelTimeoutInMinutes = 5;
            pipeline = YamlizrTestData.Generator(definition, taskMap).GenPipeline();
        }
        Assert.NotNull(pipeline);

        var result = await Validate(pipeline.ToString());

        Assert.True(result.IsValid, result.Message);
    }

    private async Task AssertGeneratedYamlIsAccepted(params string[] phaseNames)
    {
        //CmdLine really exists, because Azure DevOps rejects a reference to a task it cannot resolve
        var taskMap = YamlizrTestData.TaskMap("CmdLine", 2, "script");
        var step = YamlizrTestData.Step(
            YamlizrTestData.KnownTaskId,
            versionSpec: "2.*",
            inputs: new Dictionary<string, string> { ["script"] = "echo hello" });

        var definition = YamlizrTestData.BuildDefinitionWithPhases("Azure Pipelines", step, phaseNames);
        var pipeline = YamlizrTestData.Generator(definition, taskMap).GenPipeline();
        Assert.NotNull(pipeline);

        var yaml = pipeline.ToString();

        var result = await Validate(yaml);

        Assert.True(result.IsValid, $"{result.Message}{Environment.NewLine}{yaml}");
    }

    private Task<PipelineValidationResult> Validate(string yaml)
        => ApiSvc.Validate(OrganisationUri, ProjectName, ValidationPipelineId, yaml, TestContext.Current.CancellationToken);
}
