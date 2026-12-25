using AzurePipelinesToGitHubActionsConverter.Core.AzurePipelines;
using CasCap.Models;
using CasCap.Utilities;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.VisualStudio.Services.ReleaseManagement.WebApi;
using Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts;
using Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions;
using System.Collections.Concurrent;

namespace CasCap.Api.AzureDevOps.Tests.Unit;

/// <summary>Offline tests for <see cref="YamlPipelineGenerator"/>.</summary>
[Trait("Category", "Generation")]
public class YamlPipelineGeneratorTests
{
    private const string SampleTaskReference = "SampleTask@1";
    private const string ReleaseStartedEvent = "ReleaseStarted";
    private const string DisabledCondition = "eq(1, 0)";
    private const string TriggerNone = "trigger: none";
    private const string PrNone = "pr: none";

    // https://github.com/f2calv/yamlizr/issues/374
    [Fact]
    public void GenPipeline_ApprovalsAndGates_ProduceDeploymentJobsAndActionableWarnings()
    {
        var release = YamlizrTestData.ReleaseDefinitionWithPhases("Prod", "First", "Second");
        var environment = release.Environments[0];
        environment.PreDeployApprovals = new ReleaseDefinitionApprovals
        {
            Approvals =
            [
                new ReleaseDefinitionApprovalStep { IsAutomated = false, Approver = new() { DisplayName = "Private approver" } },
                new ReleaseDefinitionApprovalStep { IsAutomated = false },
                new ReleaseDefinitionApprovalStep { IsAutomated = true },
            ],
        };
        environment.PostDeployApprovals = new ReleaseDefinitionApprovals
        {
            Approvals = [new ReleaseDefinitionApprovalStep { IsAutomated = false }],
        };
        environment.PreDeploymentGates = new ReleaseDefinitionGatesStep
        {
            Gates = [new ReleaseDefinitionGate { Tasks = [new WorkflowTask { TaskId = YamlizrTestData.KnownTaskId, Version = "1.*" }] }],
        };
        environment.PostDeploymentGates = new ReleaseDefinitionGatesStep
        {
            Gates = [new ReleaseDefinitionGate { Tasks = [new WorkflowTask { TaskId = YamlizrTestData.UnknownTaskId, Version = "1.*" }] }],
        };
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        var stage = Assert.Single(pipeline.Stages);
        Assert.NotNull(stage.Jobs);
        Assert.Equal(2, stage.Jobs.Length);
        Assert.All(stage.Jobs, job =>
        {
            Assert.NotNull(job.deployment);
            Assert.Null(job.job);
            Assert.Equal("Prod", job.environment?.name);
            Assert.NotNull(job.strategy?.runOnce?.deploy?.steps);
            Assert.Contains(job.strategy.runOnce.deploy.steps, step => step.download == "none");
            Assert.Contains(job.strategy.runOnce.deploy.steps, step => step.checkout == "self");
            Assert.Contains(job.strategy.runOnce.deploy.steps, step => step.task == SampleTaskReference);
        });
        Assert.Equal([stage.Jobs[0].deployment], stage.Jobs[1].dependsOn);
        var warnings = string.Join("\n", generator.Warnings);
        Assert.Contains("pre-deployment", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("post-deployment", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2 approver", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1 approver", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SampleTask", warnings);
        Assert.Contains("unknown", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no direct equivalent", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("next stage", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("without approval", warnings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Private approver", warnings);
        var yaml = pipeline.ToString();
        Assert.Contains("deployment:", yaml);
        Assert.Contains("runOnce:", yaml);
    }

    // https://github.com/f2calv/yamlizr/issues/374
    [Fact]
    public void GenPipeline_AutomatedApprovalsOnly_KeepOrdinaryJobs()
    {
        var release = YamlizrTestData.ReleaseDefinition("Dev");
        release.Environments[0].PreDeployApprovals = new ReleaseDefinitionApprovals
        {
            Approvals = [new ReleaseDefinitionApprovalStep { IsAutomated = true }],
        };

        var pipeline = YamlizrTestData.Generator(release).GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        var job = Assert.Single(JobsOf(Assert.Single(pipeline.Stages)));
        Assert.Null(job.deployment);
        Assert.NotNull(job.job);
    }

    // https://github.com/f2calv/yamlizr/issues/374
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenPipeline_GateWithoutApprovers_StillUsesDeploymentJob(bool postDeployment)
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        var gates = new ReleaseDefinitionGatesStep { Gates = [new ReleaseDefinitionGate { Tasks = [] }] };
        if (postDeployment) release.Environments[0].PostDeploymentGates = gates;
        else release.Environments[0].PreDeploymentGates = gates;
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.NotNull(Assert.Single(JobsOf(Assert.Single(pipeline.Stages))).deployment);
        Assert.Contains(generator.Warnings, warning => warning.Contains("unknown gate type", StringComparison.OrdinalIgnoreCase));
        if (postDeployment)
            Assert.Contains(generator.Warnings, warning => warning.Contains("next stage", StringComparison.OrdinalIgnoreCase));
    }

    // https://github.com/f2calv/yamlizr/issues/374
    [Fact]
    public void GenPipeline_ReservedDeploymentJobName_IsRenamedWithoutBreakingDependencies()
    {
        var release = YamlizrTestData.ReleaseDefinitionWithPhases("Prod", "deploy", "DeploymentJob");
        release.Environments[0].PreDeployApprovals = new ReleaseDefinitionApprovals
        {
            Approvals = [new ReleaseDefinitionApprovalStep { IsAutomated = false }],
        };
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        var jobs = JobsOf(Assert.Single(pipeline.Stages));
        Assert.False(string.Equals("deploy", jobs[0].deployment, StringComparison.OrdinalIgnoreCase));
        Assert.False(string.Equals(jobs[0].deployment, jobs[1].deployment, StringComparison.OrdinalIgnoreCase));
        Assert.Equal([jobs[0].deployment], jobs[1].dependsOn);
        Assert.Contains(generator.Warnings, warning => warning.Contains("renamed", StringComparison.OrdinalIgnoreCase));
    }

    // https://github.com/f2calv/yamlizr/issues/374
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenPipeline_DeploymentJob_PreservesTaskGroupMode(bool inlineTaskGroups)
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        release.Environments[0].PreDeployApprovals = new ReleaseDefinitionApprovals
        {
            Approvals = [new ReleaseDefinitionApprovalStep { IsAutomated = false }],
        };
        var generator = YamlizrTestData.GeneratorWithTaskGroup(inlineTaskGroups, release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        var yaml = pipeline.ToString();
        Assert.Contains("deployment:", yaml);
        Assert.Contains(inlineTaskGroups ? SampleTaskReference : "SampleGroup-v1.yml", yaml);
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenPipeline_ReleaseStartRules_KeepParallelSequentialAndFanInDependencies(bool inlineTaskGroups)
    {
        var release = YamlizrTestData.ReleaseDefinition("Dev", "Test", "Staging", "Prod");
        release.Environments[0].Conditions = [new Condition { ConditionType = ConditionType.Event, Name = ReleaseStartedEvent, Value = "" }];
        release.Environments[1].Conditions = [new Condition { ConditionType = ConditionType.Event, Name = ReleaseStartedEvent, Value = "" }];
        release.Environments[2].Conditions = [new Condition { ConditionType = ConditionType.EnvironmentState, Name = "Dev", Value = "4" }];
        release.Environments[3].Conditions =
        [
            new Condition { ConditionType = ConditionType.EnvironmentState, Name = "Test", Value = "4" },
            new Condition { ConditionType = ConditionType.EnvironmentState, Name = "Staging", Value = "4" },
        ];
        var generator = YamlizrTestData.Generator(release, inlineTaskGroups: inlineTaskGroups);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.Equal(4, pipeline.Stages.Length);
        Assert.Empty(DependenciesOf(pipeline.Stages[0]));
        Assert.Empty(DependenciesOf(pipeline.Stages[1]));
        Assert.Equal(["Dev"], DependenciesOf(pipeline.Stages[2]));
        Assert.Equal(["Test", "Staging"], DependenciesOf(pipeline.Stages[3]));
        Assert.DoesNotContain(generator.Warnings, warning => warning.Contains("concurrently"));
        Assert.Contains("dependsOn: []", pipeline.ToString());
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenPipeline_ManualOnlyStage_DoesNotStartAutomatically(bool server)
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        release.Environments[0].Conditions = [];
        var generator = YamlizrTestData.Generator(release, targetServer: server);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.Single(pipeline.Stages);
        var yaml = pipeline.ToString();
        Assert.Contains(server ? "condition: eq(1, 0)" : "trigger: manual", yaml);
        if (server) Assert.Contains(generator.Warnings, warning => warning.Contains("edit", StringComparison.OrdinalIgnoreCase));
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Fact]
    public void GenPipeline_UnsupportedArtifactCondition_FailsClosed()
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        release.Environments[0].Conditions =
        [
            new Condition { ConditionType = ConditionType.Event, Name = ReleaseStartedEvent, Value = "" },
            new Condition { ConditionType = ConditionType.Artifact, Name = "sample", Value = "main" },
        ];
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.Equal(DisabledCondition, Assert.Single(pipeline.Stages).Condition);
        Assert.Contains(generator.Warnings, warning => warning.Contains("Artifact", StringComparison.OrdinalIgnoreCase));
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Theory]
    [InlineData("missing", "4")]
    [InlineData("Dev", "8")]
    public void GenPipeline_UnconvertibleStageDependency_FailsClosed(string dependency, string status)
    {
        var release = YamlizrTestData.ReleaseDefinition("Dev", "Prod");
        release.Environments[0].Conditions = [new Condition { ConditionType = ConditionType.Event, Name = ReleaseStartedEvent, Value = "" }];
        release.Environments[1].Conditions = [new Condition { ConditionType = ConditionType.EnvironmentState, Name = dependency, Value = status }];
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.Equal(DisabledCondition, pipeline.Stages[1].Condition);
        Assert.NotEmpty(generator.Warnings);
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Fact]
    public void GenPipeline_CyclicStageDependencies_FailClosed()
    {
        var release = YamlizrTestData.ReleaseDefinition("Dev", "Prod");
        release.Environments[0].Conditions = [new Condition { ConditionType = ConditionType.EnvironmentState, Name = "Prod", Value = "4" }];
        release.Environments[1].Conditions = [new Condition { ConditionType = ConditionType.EnvironmentState, Name = "Dev", Value = "4" }];
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.All(pipeline.Stages, stage => Assert.Equal(DisabledCondition, stage.Condition));
        Assert.Contains(generator.Warnings, warning => warning.Contains("cycl", StringComparison.OrdinalIgnoreCase));
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GenPipeline_AdditionalEnvironmentStartRules_FailClosed(bool schedule)
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        if (schedule)
            release.Environments[0].Schedules = [new ReleaseSchedule()];
        else
            release.Environments[0].EnvironmentTriggers = [new EnvironmentTrigger()];
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.Equal(DisabledCondition, Assert.Single(pipeline.Stages).Condition);
        Assert.Contains(generator.Warnings, warning =>
            warning.Contains(schedule ? "schedule" : "trigger", StringComparison.OrdinalIgnoreCase));
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Fact]
    public void GenPipeline_MissingStageStartRules_FailsClosed()
    {
        var release = YamlizrTestData.ReleaseDefinition("Prod");
        release.Environments[0].Conditions = null;
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.Equal(DisabledCondition, Assert.Single(pipeline.Stages).Condition);
        Assert.Contains(generator.Warnings, warning => warning.Contains("missing", StringComparison.OrdinalIgnoreCase));
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Fact]
    public void GenPipeline_StageIdentifiersAfterSanitization_RemainUniqueAndReferenced()
    {
        var release = YamlizrTestData.ReleaseDefinition("Test env", "Test-env", "Prod");
        release.Environments[2].Conditions =
        [
            new Condition { ConditionType = ConditionType.EnvironmentState, Name = "Test env", Value = "4" },
            new Condition { ConditionType = ConditionType.EnvironmentState, Name = "Test-env", Value = "4" },
        ];
        var pipeline = YamlizrTestData.Generator(release).GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        var ids = pipeline.Stages.Take(2).Select(stage => stage.Stage).ToArray();
        Assert.Equal(2, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(ids, pipeline.Stages[2].DependsOn);
    }

    // https://github.com/f2calv/yamlizr/issues/427, reported by @adamency.
    [Fact]
    public void GenPipeline_AmbiguousStageDependency_FailsClosed()
    {
        var release = YamlizrTestData.ReleaseDefinition("Dev", "DEV", "Prod");
        release.Environments[2].Conditions = [new Condition { ConditionType = ConditionType.EnvironmentState, Name = "Dev", Value = "4" }];
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.Equal(DisabledCondition, pipeline.Stages[2].Condition);
        Assert.Contains(generator.Warnings, warning => warning.Contains("unresolved", StringComparison.OrdinalIgnoreCase));
    }

    // https://github.com/f2calv/yamlizr/issues/376, reported by @dipaklazycoder in #211.
    [Theory]
    [InlineData(false, "always()", 0, 0)]
    [InlineData(false, "succeeded()", 30, 0)]
    [InlineData(false, "succeeded()", 0, 5)]
    [InlineData(true, "always()", 0, 0)]
    [InlineData(true, "succeeded()", 30, 0)]
    [InlineData(true, "succeeded()", 0, 1)]
    [InlineData(true, "succeeded()", 0, 5)]
    public void GenPipeline_SingleJob_KeepsNonDefaultSettings(bool release, string condition, int timeout, int cancelTimeout)
    {
        YamlPipelineGenerator generator;
        if (release)
        {
            var definition = YamlizrTestData.ReleaseDefinition("Dev");
            var input = ((AgentBasedDeployPhase)definition.Environments[0].DeployPhases[0]).DeploymentInput;
            input.Condition = condition;
            input.TimeoutInMinutes = timeout;
            input.JobCancelTimeoutInMinutes = cancelTimeout;
            generator = YamlizrTestData.Generator(definition);
        }
        else
        {
            var definition = YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId));
            var phase = ((DesignerProcess)definition.Process).Phases[0];
            phase.Condition = condition;
            phase.JobTimeoutInMinutes = timeout;
            phase.JobCancelTimeoutInMinutes = cancelTimeout;
            generator = YamlizrTestData.Generator(definition);
        }

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        var jobs = release ? Assert.Single(Assert.IsType<StageAzDO[]>(pipeline.Stages)).Jobs : pipeline.Jobs;
        Assert.NotNull(jobs);
        var job = Assert.Single(jobs);
        Assert.Equal(condition, job.condition);
        Assert.Equal(timeout, job.timeoutInMinutes);
        Assert.Equal(cancelTimeout, job.cancelTimeoutInMinutes);
        Assert.DoesNotContain(generator.Warnings, warning => warning.Contains("flattened"));
    }

    // https://github.com/f2calv/yamlizr/issues/376, reported by @dipaklazycoder in #211.
    [Fact]
    public void GenPipeline_SingleReleaseStage_KeepsVariablesAndGroups()
    {
        var definition = YamlizrTestData.ReleaseDefinition("Dev");
        definition.Environments[0].Variables["sample"] = new ConfigurationVariableValue { Value = "value" };
        definition.Environments[0].VariableGroups.Add(42);
        ((AgentBasedDeployPhase)definition.Environments[0].DeployPhases[0]).DeploymentInput.Condition = "always()";
        var groups = new Dictionary<int, Microsoft.TeamFoundation.DistributedTask.WebApi.VariableGroup>
        {
            [42] = new() { Id = 42, Name = "sample-group" },
        };
        var generator = YamlizrTestData.Generator(definition, variableGroupMap: groups);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        var stage = Assert.Single(pipeline.Stages);
        Assert.NotNull(stage.Variables);
        Assert.Contains(stage.Variables, variable => variable.name == "sample" && variable.value == "value");
        Assert.Contains(stage.Variables, variable => variable.group == "sample-group");
        Assert.NotNull(stage.Jobs);
        Assert.Equal("always()", Assert.Single(stage.Jobs).condition);
        Assert.DoesNotContain(generator.Warnings, warning => warning.Contains("flattened"));
    }

    // https://github.com/f2calv/yamlizr/issues/376, reported by @dipaklazycoder in #211.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenPipeline_SingleJobWithoutSettings_KeepsRequiredStructure(bool release)
    {
        var generator = release
            ? YamlizrTestData.Generator(YamlizrTestData.ReleaseDefinition("Dev"))
            : YamlizrTestData.Generator(YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId)));

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        if (release)
        {
            var stage = Assert.Single(Assert.IsType<StageAzDO[]>(pipeline.Stages));
            Assert.Empty(DependenciesOf(stage));
            Assert.Single(Assert.Single(JobsOf(stage)).steps);
        }
        else
        {
            Assert.Null(pipeline.Stages);
            Assert.Null(pipeline.Jobs);
            Assert.NotNull(pipeline.Steps);
            Assert.Single(pipeline.Steps);
        }
    }

    // https://github.com/f2calv/yamlizr/issues/428
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void GenPipeline_WithoutPushTrigger_DisablesImpliedTriggers(bool release, bool inlineTaskGroups)
    {
        var generator = release
            ? YamlizrTestData.Generator(YamlizrTestData.ReleaseDefinition("Dev"), inlineTaskGroups: inlineTaskGroups)
            : YamlizrTestData.Generator(YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId)), inlineTaskGroups: inlineTaskGroups);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        var yaml = pipeline.ToString();
        Assert.Contains(TriggerNone, yaml);
        Assert.Contains(PrNone, yaml);
    }

    // https://github.com/f2calv/yamlizr/issues/428
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenPipeline_TaskGroup_PreservesDisabledTriggers(bool inlineTaskGroups)
    {
        var pipeline = YamlizrTestData.GeneratorWithTaskGroup(inlineTaskGroups).GenPipeline();

        Assert.NotNull(pipeline);
        var yaml = pipeline.ToString();
        Assert.Contains(TriggerNone, yaml);
        Assert.Contains(PrNone, yaml);
        Assert.Contains(inlineTaskGroups ? SampleTaskReference : "SampleGroup-v1.yml", yaml);
    }

    // https://github.com/f2calv/yamlizr/issues/428
    [Fact]
    public void GenPipeline_BuildWithUnconvertedTriggers_WarnsAndDisablesImpliedTriggers()
    {
        var build = YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId));
        build.Triggers.Add(new ScheduleTrigger());
        build.Triggers.Add(new Microsoft.TeamFoundation.Build.WebApi.PullRequestTrigger());
        var generator = YamlizrTestData.Generator(build);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.Contains(generator.Warnings, warning => warning.Contains("Schedule") && warning.Contains("PullRequest"));
        Assert.Contains(TriggerNone, pipeline.ToString());
        Assert.Contains(PrNone, pipeline.ToString());
    }

    // https://github.com/f2calv/yamlizr/issues/428
    [Fact]
    public void GenPipeline_ReleaseWithUnconvertedTriggers_ReportsTheirTypes()
    {
        var release = YamlizrTestData.ReleaseDefinition("Dev");
        release.Triggers =
        [
            new ArtifactSourceTrigger(),
            new ScheduledReleaseTrigger(),
        ];
        var generator = YamlizrTestData.Generator(release);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.Contains(generator.Warnings, warning => warning.Contains("ArtifactSource") && warning.Contains("Schedule"));
        Assert.Contains(TriggerNone, pipeline.ToString());
        Assert.Contains(PrNone, pipeline.ToString());
    }

    // https://github.com/f2calv/yamlizr/issues/428
    [Fact]
    public void GenPipeline_AdditionalPushTriggers_AreReported()
    {
        var build = YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId));
        build.Triggers.Add(new ContinuousIntegrationTrigger());
        build.Triggers.Add(new ContinuousIntegrationTrigger());
        var generator = YamlizrTestData.Generator(build);

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.Contains(generator.Warnings, warning => warning.Contains("1 trigger(s)") && warning.Contains("ContinuousIntegration"));
    }

    [Fact]
    public void GenPipeline_TriggerFilters_PreserveWireValues()
    {
        var build = YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId));
        build.Triggers.Add(new ContinuousIntegrationTrigger
        {
            BatchChanges = true,
            BranchFilters = { "+refs/heads/main", "-refs/heads/archive/*" },
            PathFilters = { "+/", "-/", "+/src/*", "-/docs/*", "+tests/*" },
        });

        var pipeline = YamlizrTestData.Generator(build).GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Trigger);
        Assert.Contains(PrNone, pipeline.ToString());
        Assert.DoesNotContain(TriggerNone, pipeline.ToString());
        Assert.Contains("branches:", pipeline.ToString());
        Assert.Contains("archive/*", pipeline.ToString());
        Assert.Contains("paths:", pipeline.ToString());
        Assert.Contains("docs/*", pipeline.ToString());
        Assert.True(pipeline.Trigger.batch);
        Assert.NotNull(pipeline.Trigger.branches);
        Assert.Equal(["main"], pipeline.Trigger.branches.include);
        Assert.Equal(["archive/*"], pipeline.Trigger.branches.exclude);
        Assert.NotNull(pipeline.Trigger.paths);
        Assert.Equal(["src/*", "tests/*"], pipeline.Trigger.paths.include);
        Assert.Equal(["docs/*"], pipeline.Trigger.paths.exclude);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenPipeline_EmptyTriggerFilters_PreserveOmission(bool rootPathsOnly)
    {
        var build = YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId));
        var trigger = new ContinuousIntegrationTrigger();
        if (rootPathsOnly)
        {
            trigger.PathFilters.Add("+/");
            trigger.PathFilters.Add("-/");
        }
        build.Triggers.Add(trigger);

        var pipeline = YamlizrTestData.Generator(build).GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Trigger);
        Assert.Null(pipeline.Trigger.branches);
        if (rootPathsOnly)
        {
            Assert.NotNull(pipeline.Trigger.paths);
            Assert.Null(pipeline.Trigger.paths.include);
            Assert.Null(pipeline.Trigger.paths.exclude);
        }
        else
            Assert.Null(pipeline.Trigger.paths);
    }

    [Fact]
    public void GenPipeline_InstalledTask_EmitsStep()
    {
        var generator = YamlizrTestData.Generator(
            YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId)));

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Steps);
        var step = Assert.Single(pipeline.Steps);
        Assert.Equal(SampleTaskReference, step.task);
        Assert.Equal("sample step", step.displayName);
        Assert.Empty(generator.Warnings);
    }

    //regression test for https://github.com/f2calv/yamlizr/issues/177
    [Fact]
    public void GenPipeline_TaskNeitherInstalledNorATaskGroup_WarnsInsteadOfThrowing()
    {
        var generator = YamlizrTestData.Generator(
            YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.UnknownTaskId, displayName: "removed extension")));

        var pipeline = generator.GenPipeline();

        Assert.Null(pipeline);
        var warning = Assert.Single(generator.Warnings);
        Assert.Contains("removed extension", warning);
        Assert.Contains(YamlizrTestData.UnknownTaskId.ToString(), warning);
    }

    //regression test for https://github.com/f2calv/yamlizr/issues/177
    [Fact]
    public void GenPipeline_MixOfResolvableAndUnresolvableTasks_KeepsTheResolvableStep()
    {
        var generator = YamlizrTestData.Generator(
            YamlizrTestData.BuildDefinition(
                YamlizrTestData.Step(YamlizrTestData.KnownTaskId, displayName: "kept"),
                YamlizrTestData.Step(YamlizrTestData.UnknownTaskId, displayName: "dropped")));

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Steps);
        var step = Assert.Single(pipeline.Steps);
        Assert.Equal("kept", step.displayName);
        Assert.Single(generator.Warnings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-version")]
    public void GenPipeline_UnusableVersionSpec_WarnsInsteadOfThrowing(string? versionSpec)
    {
        var generator = YamlizrTestData.Generator(
            YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId, versionSpec)));

        var pipeline = generator.GenPipeline();

        Assert.Null(pipeline);
        Assert.Contains(generator.Warnings, w => w.Contains("unusable version"));
    }

    [Theory]
    [InlineData("1.*", SampleTaskReference)]
    [InlineData("1.2.3", SampleTaskReference)]
    [InlineData("1.0", SampleTaskReference)]
    public void GenPipeline_VersionSpecForms_ResolveToTheMajorVersion(string versionSpec, string expected)
    {
        var generator = YamlizrTestData.Generator(
            YamlizrTestData.BuildDefinition(YamlizrTestData.Step(YamlizrTestData.KnownTaskId, versionSpec)));

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Steps);
        Assert.Equal(expected, Assert.Single(pipeline.Steps).task);
    }

    [Fact]
    public void GenPipeline_DisabledStep_IsNotEmitted()
    {
        var step = YamlizrTestData.Step(YamlizrTestData.KnownTaskId);
        step.Enabled = false;

        var pipeline = YamlizrTestData.Generator(YamlizrTestData.BuildDefinition(step)).GenPipeline();

        Assert.Null(pipeline);
    }

    //regression test for https://github.com/f2calv/yamlizr/issues/177, reported in PR #260
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GenPipeline_PhaseWithoutAName_IsGivenAGeneratedName(string? phaseName)
    {
        var generator = YamlizrTestData.Generator(
            YamlizrTestData.BuildDefinition(phaseName, YamlizrTestData.Step(YamlizrTestData.KnownTaskId)));

        var pipeline = generator.GenPipeline();

        //a single job is flattened to steps, so the generated name is only observable as no throw
        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Steps);
        Assert.Single(pipeline.Steps);
    }

    [Fact]
    public void GenPipeline_MultipleEnvironments_NamesEachStageAfterItsEnvironment()
    {
        var generator = YamlizrTestData.Generator(YamlizrTestData.ReleaseDefinition("Dev", "Test", "Prod"));

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        Assert.Equal(["Dev", "Test", "Prod"], pipeline.Stages.Select(p => p.Stage));
        //the release definition names the document, so repeating it on every stage loses the environment
        Assert.Equal(["Dev", "Test", "Prod"], pipeline.Stages.Select(p => p.DisplayName));
    }

    [Fact]
    public void GenPipeline_EnvironmentWithoutAName_FallsBackToTheStageIdentifier()
    {
        var generator = YamlizrTestData.Generator(YamlizrTestData.ReleaseDefinition("Dev", "   "));

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Stages);
        var unnamed = Assert.Single(pipeline.Stages, p => p.Stage == "Stage_2");
        Assert.Equal("Stage_2", unnamed.DisplayName);
    }

    //a job identifier must match [A-Za-z_][A-Za-z0-9_]*, and Azure DevOps rejects the pipeline otherwise
    [Theory]
    [InlineData("Phase three, fan-in")]
    [InlineData("build & test")]
    [InlineData("  leading and trailing  ")]
    [InlineData("1st phase")]
    public void GenPipeline_PhaseNameNeedingSanitising_ProducesAValidJobIdentifier(string phaseName)
    {
        var jobs = GenerateJobsWithPhases("Phase one", phaseName);

        //asserts the contract rather than exact names, which the sanitising cases below already cover
        Assert.All(jobs, p => Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", p.job));
    }

    //https://github.com/f2calv/yamlizr/issues/368
    [Fact]
    public void GenPipeline_DistinctPhaseNames_AreNotSuffixed()
    {
        var jobs = GenerateJobsWithPhases("Alpha", "Beta");

        Assert.Equal(["Alpha", "Beta"], jobs.Select(p => p.job));
    }

    [Fact]
    public void GenPipeline_PhasesSharingOneName_ProduceUniqueJobIdentifiers()
    {
        //a classic definition names every phase "Agent job" until someone renames them
        var jobs = GenerateJobsWithPhases("Agent job", "Agent job", "Agent job");

        Assert.Equal(["Agent_job", "Agent_job_1", "Agent_job_2"], jobs.Select(p => p.job));
        //dependsOn has to name the identifier actually emitted, not the shared phase name
        Assert.Null(jobs[0].dependsOn);
        Assert.Equal(["Agent_job"], jobs[1].dependsOn);
        Assert.Equal(["Agent_job_1"], jobs[2].dependsOn);
    }

    [Fact]
    public void GenPipeline_PhaseNamesCollidingOnlyAfterSanitising_ProduceUniqueJobIdentifiers()
    {
        var jobs = GenerateJobsWithPhases("Build (x86)", "Build [x86]");

        Assert.Equal(["Build_x86", "Build_x86_1"], jobs.Select(p => p.job));
    }

    [Fact]
    public void GenPipeline_UnnamedPhases_AreGivenUniqueGeneratedNames()
    {
        var jobs = GenerateJobsWithPhases("   ", null);

        Assert.Equal(["Phase_1", "Phase_2"], jobs.Select(p => p.job));
    }

    private static Job[] GenerateJobsWithPhases(params string?[] phaseNames)
    {
        var pipeline = YamlizrTestData.Generator(
            YamlizrTestData.BuildDefinitionWithPhases(
                "Azure Pipelines", YamlizrTestData.Step(YamlizrTestData.KnownTaskId), phaseNames))
            .GenPipeline();

        //every caller assumes jobs were produced, so prove it once here
        Assert.NotNull(pipeline);
        Assert.NotNull(pipeline.Jobs);
        return pipeline.Jobs;
    }

    [Fact]
    public void GenPipeline_DeployPhasesSharingOneName_ProduceUniqueJobIdentifiers()
    {
        var definition = YamlizrTestData.ReleaseDefinitionWithPhases("Dev", "Agent job", "Agent job");

        var pipeline = YamlizrTestData.Generator(definition).GenPipeline();

        Assert.NotNull(pipeline);
        var jobs = Assert.Single(Assert.IsType<StageAzDO[]>(pipeline.Stages)).Jobs;
        Assert.NotNull(jobs);
        Assert.Equal(["Agent_job", "Agent_job_1"], jobs.Select(p => p.job));
        Assert.Equal(["Agent_job"], jobs[1].dependsOn);
    }

    //the README claims a deploy phase of another type is reported, and nothing asserted the warning
    [Fact]
    public void GenPipeline_DeployPhaseOfAnotherType_IsSkippedAndReported()
    {
        var generator = YamlizrTestData.Generator(
            YamlizrTestData.ReleaseDefinitionWithADeploymentGroupPhase("Prod"));

        var pipeline = generator.GenPipeline();

        Assert.NotNull(pipeline);
        var stage = Assert.Single(Assert.IsType<StageAzDO[]>(pipeline.Stages));
        Assert.Single(Assert.Single(JobsOf(stage)).steps);
        Assert.Contains(generator.Warnings, p =>
            p.Contains("deploy phase(s) that are not") && p.Contains("AgentBasedDeployment"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenPipeline_InvalidDefinitionCombination_IsRejected(bool includeBoth)
    {
        var generator = new YamlPipelineGenerator(
            includeBoth ? YamlizrTestData.BuildDefinition() : null,
            includeBoth ? YamlizrTestData.ReleaseDefinition() : null,
            [],
            [],
            new ConcurrentDictionary<TaskGroupVersion, Template>(),
            [],
            inlineTaskGroups: false,
            DeployPhaseTypes.AgentBasedDeployment);

        Assert.Throws<InvalidOperationException>(generator.GenPipeline);
    }

    private static Job[] JobsOf(StageAzDO stage)
    {
        Assert.NotNull(stage.Jobs);
        return stage.Jobs;
    }

    private static string[] DependenciesOf(StageAzDO stage)
    {
        Assert.NotNull(stage.DependsOn);
        return stage.DependsOn;
    }
}
