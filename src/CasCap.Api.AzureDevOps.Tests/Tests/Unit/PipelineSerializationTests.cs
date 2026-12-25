using AzurePipelinesToGitHubActionsConverter.Core.AzurePipelines;
using CasCap.Models;
using YamlDotNet.RepresentationModel;

namespace CasCap.Api.AzureDevOps.Tests.Unit;

/// <summary>Tests for the YAML rendering of a generated <see cref="Pipeline"/>.</summary>
[Trait("Category", "Serialization")]
public class PipelineSerializationTests
{
    private const string AlwaysCondition = "always()";

    // https://github.com/f2calv/yamlizr/issues/374
    [Fact]
    public void GitHubActionsConversion_DeploymentJob_DoesNotDropEnvironmentChecks()
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        release.Environments[0].PreDeployApprovals = new Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.ReleaseDefinitionApprovals
        {
            Approvals = [new() { IsAutomated = false }],
        };
        var pipeline = YamlizrTestData.Generator(release, inlineTaskGroups: true).GenPipeline();
        Assert.NotNull(pipeline);

        Assert.Throws<NotSupportedException>(pipeline.ToGitHubActions);
    }

    // https://github.com/f2calv/yamlizr/issues/374
    [Fact]
    public void ToString_DeploymentJob_EmitsDeploymentAsFirstProperty()
    {
        var pipeline = new Pipeline
        {
            Stages =
            [
                new StageAzDO
                {
                    Stage = "Prod",
                    Jobs = [new Job { deployment = "ReleaseJob", displayName = "Release", environment = new() { name = "Prod" } }],
                },
            ],
        };
        var yaml = new YamlStream();
        yaml.Load(new StringReader(pipeline.ToString()));

        var root = Assert.IsType<YamlMappingNode>(yaml.Documents[0].RootNode);
        var stages = Assert.IsType<YamlSequenceNode>(root.Children[new YamlScalarNode("stages")]);
        var stage = Assert.IsType<YamlMappingNode>(Assert.Single(stages.Children));
        var jobs = Assert.IsType<YamlSequenceNode>(stage.Children[new YamlScalarNode("jobs")]);
        var job = Assert.IsType<YamlMappingNode>(Assert.Single(jobs.Children));
        Assert.Equal("deployment", Assert.IsType<YamlScalarNode>(job.Children.Keys.First()).Value);
    }

    // https://github.com/f2calv/yamlizr/issues/427
    [Fact]
    public void ToString_EmptyStageDependencies_AreWritten()
    {
        var pipeline = new Pipeline { Stages = [new StageAzDO { Stage = "Dev", DependsOn = [], Jobs = [] }] };

        Assert.Contains("dependsOn: []", pipeline.ToString());
    }

    // https://github.com/f2calv/yamlizr/issues/427
    [Fact]
    public void GitHubActionsConversion_ManualStage_IsNotSilentlyEnabled()
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        release.Environments[0].Conditions = [];
        var pipeline = YamlizrTestData.Generator(release, inlineTaskGroups: true).GenPipeline();
        Assert.NotNull(pipeline);

        var error = Assert.Throws<NotSupportedException>(pipeline.ToGitHubActions);

        Assert.Contains("manual", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    // https://github.com/f2calv/yamlizr/issues/427
    [Fact]
    public void GitHubActionsConversion_DisabledStageWithUnconditionalJob_IsRejected()
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        release.Environments[0].Conditions = null;
        var phase = (Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.AgentBasedDeployPhase)release.Environments[0].DeployPhases[0];
        phase.DeploymentInput.Condition = AlwaysCondition;
        var pipeline = YamlizrTestData.Generator(release, inlineTaskGroups: true).GenPipeline();
        Assert.NotNull(pipeline);

        Assert.Throws<NotSupportedException>(pipeline.ToGitHubActions);
    }

    // https://github.com/f2calv/yamlizr/issues/427
    [Fact]
    public void GitHubActionsConversion_UnconditionalJobCannotBypassStageDependency()
    {
        var release = YamlizrTestData.ReleaseDefinition("Dev", "Prod");
        release.Environments[1].Conditions =
        [
            new Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions.Condition
            {
                ConditionType = Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions.ConditionType.EnvironmentState,
                Name = "Dev",
                Value = "4",
            },
        ];
        var phase = (Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.AgentBasedDeployPhase)release.Environments[1].DeployPhases[0];
        phase.DeploymentInput.Condition = AlwaysCondition;
        var pipeline = YamlizrTestData.Generator(release, inlineTaskGroups: true).GenPipeline();
        Assert.NotNull(pipeline);

        Assert.Throws<NotSupportedException>(pipeline.ToGitHubActions);
    }

    // https://github.com/f2calv/yamlizr/issues/427
    [Fact]
    public void GitHubActionsConversion_StageDependency_IsNotLost()
    {
        var release = YamlizrTestData.ReleaseDefinition("Dev", "Test", "Prod");
        release.Environments[0] = YamlizrTestData.ReleaseDefinitionWithPhases("Dev", "Agent job", "Second job").Environments[0];
        release.Environments[2].Conditions =
        [
            new Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions.Condition
            {
                ConditionType = Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions.ConditionType.EnvironmentState,
                Name = "Dev",
                Value = "4",
            },
            new Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions.Condition
            {
                ConditionType = Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions.ConditionType.EnvironmentState,
                Name = "Test",
                Value = "4",
            },
        ];
        var pipeline = YamlizrTestData.Generator(release, inlineTaskGroups: true).GenPipeline();
        Assert.NotNull(pipeline);

        var result = pipeline.ToGitHubActions();

        Assert.NotNull(result);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(result));
        var root = Assert.IsType<YamlMappingNode>(yaml.Documents[0].RootNode);
        var jobs = Assert.IsType<YamlMappingNode>(root.Children[new YamlScalarNode("jobs")]);
        var prod = Assert.IsType<YamlMappingNode>(jobs.Children[new YamlScalarNode("Prod_Stage_Agent_job")]);
        var needs = Assert.IsType<YamlSequenceNode>(prod.Children[new YamlScalarNode("needs")]);
        Assert.Equal(
            ["Dev_Stage_Agent_job", "Dev_Stage_Second_job", "Test_Stage_Agent_job"],
            needs.Children.Cast<YamlScalarNode>().Select(node => node.Value).Order());
    }

    // https://github.com/f2calv/yamlizr/issues/376
    [Fact]
    public void GitHubActionsConversion_UnsupportedJobAndStageSettings_AreReported()
    {
        var pipeline = new Pipeline
        {
            DisableImpliedTrigger = true,
            DisableImpliedPr = true,
            Stages =
            [
                new StageAzDO
                {
                    Stage = "Dev",
                    Variables = [new Variable { name = "sample", value = "value" }, new Variable { group = "sample-group" }],
                    Jobs = [new Job { job = "Deploy", cancelTimeoutInMinutes = 5, steps = [new Step { task = "SampleTask@1" }] }],
                },
            ],
        };

        var result = pipeline.ToGitHubActions();

        Assert.NotNull(result);
        Assert.Contains("sample: value", result);
        Assert.Contains("variable groups", result);
        Assert.Contains("cancellation timeout", result);
    }

    // https://github.com/f2calv/yamlizr/issues/376
    [Fact]
    public void GitHubActionsConversion_SingleJob_KeepsConditionAndTimeout()
    {
        var build = YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId));
        var phase = ((Microsoft.TeamFoundation.Build.WebApi.DesignerProcess)build.Process).Phases[0];
        phase.Condition = AlwaysCondition;
        phase.JobTimeoutInMinutes = 30;
        var pipeline = YamlizrTestData.Generator(build, inlineTaskGroups: true).GenPipeline();
        Assert.NotNull(pipeline);

        var result = pipeline.ToGitHubActions();

        Assert.NotNull(result);
        Assert.Contains(AlwaysCondition, result);
        Assert.Contains("timeout-minutes: 30", result);
    }

    // https://github.com/f2calv/yamlizr/issues/428
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GitHubActionsConversion_DisabledTriggers_DoNotEnablePushOrPullRequests(bool release)
    {
        var generator = release
            ? YamlizrTestData.Generator(YamlizrTestData.ReleaseDefinition("Dev"), inlineTaskGroups: true)
            : YamlizrTestData.Generator(
                YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId)),
                inlineTaskGroups: true);
        var pipeline = generator.GenPipeline();
        Assert.NotNull(pipeline);

        var result = pipeline.ToGitHubActions();

        Assert.NotNull(result);
        Assert.False(string.IsNullOrWhiteSpace(result));
        Assert.Contains("workflow_dispatch", result);
        Assert.DoesNotContain("push:", result);
        Assert.DoesNotContain("pull_request:", result);
    }

    // https://github.com/f2calv/yamlizr/issues/428
    [Fact]
    public void GitHubActionsConversion_PushTrigger_DoesNotEnablePullRequests()
    {
        var build = YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId));
        var trigger = new Microsoft.TeamFoundation.Build.WebApi.ContinuousIntegrationTrigger();
        trigger.BranchFilters.Add("+refs/heads/main");
        build.Triggers.Add(trigger);
        var pipeline = YamlizrTestData.Generator(build, inlineTaskGroups: true).GenPipeline();
        Assert.NotNull(pipeline);

        var result = pipeline.ToGitHubActions();

        Assert.NotNull(result);
        Assert.Contains("push:", result);
        Assert.Contains("main", result);
        Assert.DoesNotContain("pull_request:", result);
    }

    [Fact]
    public void ToString_MultilineInput_UsesALiteralBlockScalar()
    {
        var pipeline = new Pipeline
        {
            Steps =
            [
                new Step
                {
                    displayName = "sample step",
                    task = "SampleTask@1",
                    inputs = new Dictionary<string, string> { ["script"] = "echo one\necho two" },
                }
            ]
        };

        var yaml = pipeline.ToString();

        Assert.Contains("script: |", yaml);
        Assert.Contains("echo one", yaml);
        Assert.Contains("echo two", yaml);
        //a literal block must not be quoted or escaped back into a single line
        Assert.DoesNotContain(@"echo one\necho two", yaml);
    }

    [Fact]
    public void ToString_UnsetProperties_AreOmitted()
    {
        var pipeline = new Pipeline
        {
            Steps = [new Step { displayName = "sample step", task = "SampleTask@1" }]
        };

        var yaml = pipeline.ToString();

        Assert.Contains("displayName: sample step", yaml);
        Assert.DoesNotContain("stages:", yaml);
        Assert.DoesNotContain("jobs:", yaml);
        Assert.DoesNotContain("condition:", yaml);
    }

    [Fact]
    public void ToString_RenamedProperties_PreserveAzurePipelinesKeyCasing()
    {
        var pipeline = new Pipeline
        {
            Name = "sample",
            Parameters = [new TemplateParameter { Name = "message", @default = "hello" }],
            Stages =
            [
                new StageAzDO
                {
                    Stage = "Build",
                    DisplayName = "Build stage",
                    DependsOn = ["Prepare"],
                    Jobs = [],
                }
            ],
        };

        var yaml = pipeline.ToString();

        Assert.Contains("name: sample", yaml);
        Assert.Contains("parameters:", yaml);
        Assert.Contains("- name: message", yaml);
        Assert.Contains("default: hello", yaml);
        Assert.Contains("stages:", yaml);
        Assert.Contains("stage: Build", yaml);
        Assert.Contains("displayName: Build stage", yaml);
        Assert.Contains("dependsOn:", yaml);
        Assert.False(yaml.StartsWith("Name:", StringComparison.Ordinal));
        Assert.DoesNotContain("Parameters:", yaml);
        Assert.DoesNotContain("Stages:", yaml);
        Assert.DoesNotContain("DisplayName:", yaml);
        Assert.DoesNotContain("DependsOn:", yaml);
    }
}
