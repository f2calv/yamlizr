using CasCap.Common.Extensions;
using CasCap.Models;
using Microsoft.TeamFoundation.Build.WebApi;
using Microsoft.TeamFoundation.DistributedTask.WebApi;
using Microsoft.VisualStudio.Services.ReleaseManagement.WebApi;
using Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts;
using Microsoft.VisualStudio.Services.ReleaseManagement.WebApi.Contracts.Conditions;
using Semver;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace CasCap.Utilities;

/// <summary>Converts one classic Build or Release definition into an Azure Pipelines YAML document.</summary>
/// <remarks>
/// An instance handles a single definition, and <see cref="Warnings"/> is only complete once
/// <see cref="GenPipeline"/> has returned.
/// <para>
/// The conversion is deliberately incomplete: several classic constructs have no YAML equivalent.
/// Anything that cannot be represented is recorded in <see cref="Warnings"/> rather than dropped
/// silently, so the caller can report it.
/// </para>
/// </remarks>
public class YamlPipelineGenerator(
    BuildDefinition? build,
    ReleaseDefinition? release,
    Dictionary<Guid, Dictionary<int, TaskObj>> taskMap,
    Dictionary<TaskGroupVersion, TaskGroup> taskGroupMap,
    ConcurrentDictionary<TaskGroupVersion, Template> taskGroupTemplateMap,
    Dictionary<int, Microsoft.TeamFoundation.DistributedTask.WebApi.VariableGroup> variableGroupMap,
    bool inlineTaskGroups,
    DeployPhaseTypes phaseType,
    bool targetServer = false)
{
    private readonly BuildDefinition? _build = build;
    private readonly ReleaseDefinition? _release = release;

    //exactly one of the two is supplied, so each path reads its own through an accessor rather than
    //re-testing a field the surrounding branch has already established
    private BuildDefinition Build => _build ?? throw new InvalidOperationException($"{nameof(YamlPipelineGenerator)} was not given a build definition.");
    private ReleaseDefinition Release => _release ?? throw new InvalidOperationException($"{nameof(YamlPipelineGenerator)} was not given a release definition.");

    private readonly Dictionary<Guid, Dictionary<int, TaskObj>> _taskMap = taskMap;
    private readonly Dictionary<TaskGroupVersion, TaskGroup> _taskGroupMap = taskGroupMap;
    private ConcurrentDictionary<TaskGroupVersion, Template> _taskGroupTemplateMap = taskGroupTemplateMap;//this collection is appended-to as the app iterates over the definitions
    private readonly Dictionary<int, Microsoft.TeamFoundation.DistributedTask.WebApi.VariableGroup> _variableGroupMap = variableGroupMap;
    private readonly bool _inlineTaskGroups = inlineTaskGroups;
    private readonly DeployPhaseTypes _phaseType = phaseType;
    private readonly bool _targetServer = targetServer;

    private readonly string _templatesFolder = "AzureDevOpsTaskGroups";

    private readonly List<string> _warnings = [];

    /// <summary>
    /// Classic constructs encountered during generation that could not be represented in YAML.
    /// </summary>
    /// <remarks>The caller is expected to surface these in its run summary.</remarks>
    public IReadOnlyList<string> Warnings => _warnings;

    private enum VariableType
    {
        Build,
        Release
    }

    /// <summary>Converts the definition supplied to the constructor.</summary>
    /// <remarks>
    /// The result is flattened only when doing so preserves its stage and job settings. A document
    /// uses exactly one of <see cref="Pipeline.Stages"/>, <see cref="Pipeline.Jobs"/> and
    /// <see cref="Pipeline.Steps"/>.
    /// </remarks>
    /// <returns>The generated pipeline, or null when the definition produced nothing convertible.</returns>
    /// <exception cref="InvalidOperationException">Thrown when neither or both of a build and a release were supplied.</exception>
    public Pipeline? GenPipeline()
    {
        var pipeline = new Pipeline { DisableImpliedTrigger = true, DisableImpliedPr = true };
        var stages = new List<StageAzDO>();
        var jobs = new List<Job>();
        var steps = new List<Step>();
        if (_build is not null && _release is null)//create build pipeline
        {
            pipeline.Name = Build.BuildNumberFormat;
            pipeline.Trigger = GenTrigger();
            if (Build.Queue is not null)
                pipeline.Pool = new Pool { name = Build.Queue.Name };
            var buildVariables = GenVariables(VariableType.Build);
            pipeline.Variables = buildVariables.IsNullOrEmpty() ? null : buildVariables;
            var buildStage = GenBuildStage();
            if (buildStage?.Jobs is { Length: > 0 } buildJobs)
                if (buildJobs.Length == 1 && CanFlattenJob(buildJobs[0]))
                    steps.AddRange(buildJobs[0].steps ?? []);
                else
                    jobs.AddRange(buildJobs);
        }
        else if (_build is null && _release is not null)//create release pipeline
        {
            if (!Release.Triggers.IsNullOrEmpty())
                _warnings.Add($"{Release.Triggers.Count} release trigger(s) of type {string.Join(", ", Release.Triggers.Select(p => p.TriggerType))} are not converted; add them manually, see https://github.com/f2calv/yamlizr/issues/182");
            var releaseVariables = GenVariables(VariableType.Release);
            pipeline.Variables = releaseVariables.IsNullOrEmpty() ? null : releaseVariables;
            var releaseStages = GenReleaseStages();
            if (releaseStages is not null)
            {
                if (releaseStages.Length == 1 && CanFlattenStage(releaseStages[0]))
                {
                    var stage = releaseStages[0];
                    if (stage.Jobs is { Length: 1 } && CanFlattenJob(stage.Jobs[0]))
                        steps.AddRange(stage.Jobs[0].steps ?? []);
                    else
                        jobs.AddRange(stage.Jobs ?? []);
                }
                else
                    stages.AddRange(releaseStages);
            }
        }
        else
            throw new InvalidOperationException($"{nameof(YamlPipelineGenerator)} expects only either a build OR a release!");
        if (stages.Count > 0) pipeline.Stages = [.. stages];
        else if (jobs.Count > 0) pipeline.Jobs = [.. jobs];
        else pipeline.Steps = [.. steps];
        return pipeline.Stages.IsNullOrEmpty() && pipeline.Jobs.IsNullOrEmpty() && pipeline.Steps.IsNullOrEmpty() ? null : pipeline;
    }

    private const string SucceededCondition = "succeeded()";

    private static bool CanFlattenStage(StageAzDO stage)
        => stage.DependsOn is null
            && stage.Condition is null
            && stage.Trigger is null
            && stage.Variables.IsNullOrEmpty()
            && stage.Pool is null;

    private static bool CanFlattenJob(Job job)
        => (job.condition is null || job.condition.Equals(SucceededCondition, StringComparison.OrdinalIgnoreCase))
            && job.dependsOn is null
            && job.strategy is null
            && !job.continueOnError
            && job.pool is null
            && job.workspace is null
            && job.container is null
            && job.timeoutInMinutes == 0
            && job.cancelTimeoutInMinutes == 0
            && job.variables.IsNullOrEmpty()
            && job.services.IsNullOrEmpty()
            && job.deployment is null
            && job.environment is null
            && job.template is null
            && job.parameters.IsNullOrEmpty()
            && job.stageName is null;

    private StageAzDO? GenBuildStage()
    {
        var allPhases = ((DesignerProcess)Build.Process).Phases;
        var phases = allPhases.Where(p => p.Target is not null && p.Target.Type == 1).ToList();
        //TODO(#182): only agent phases (Target.Type 1) are converted; server and deployment-group
        //phases are skipped. https://github.com/f2calv/yamlizr/issues/182
        if (allPhases.Count > phases.Count)
            _warnings.Add($"{allPhases.Count - phases.Count} non-agent build phase(s) are not converted, see https://github.com/f2calv/yamlizr/issues/182");
        if (phases.IsNullOrEmpty()) return null;

        // Identifiers are assigned up front, because a phase may depend on one declared after it.
        var usedJobIds = new HashSet<string>(phases.Count, StringComparer.OrdinalIgnoreCase);
        var converted = new List<(Phase phase, string jobId, List<Step> steps)>(phases.Count);
        var j = 0;
        foreach (var phase in phases)
        {
            var steps = phase.Steps.Where(step => step.Enabled).SelectMany(step => GenSteps(step)).ToList();
            if (steps.IsNullOrEmpty()) continue;
            //a classic phase can have no name, which used to throw from Sanitize().Replace()
            var phaseName = string.IsNullOrWhiteSpace(phase.Name) ? $"Phase {j + 1}" : phase.Name;
            converted.Add((phase, ToUniqueIdentifier(phaseName, $"Phase_{j + 1}", usedJobIds), steps));
            j++;
        }
        if (converted.IsNullOrEmpty()) return null;

        var jobIdByRefName = new Dictionary<string, string>(converted.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (phase, jobId, _) in converted)
            if (!string.IsNullOrWhiteSpace(phase.RefName)) jobIdByRefName[phase.RefName] = jobId;

        var jobs = new List<Job>(converted.Count);
        foreach (var (phase, jobId, steps) in converted)
        {
            var job = new Job
            {
                cancelTimeoutInMinutes = phase.JobCancelTimeoutInMinutes,
                condition = GenCondition(phase.Condition),
                dependsOn = GenDependsOn(phase, jobIdByRefName),
                displayName = string.IsNullOrWhiteSpace(phase.Name) ? jobId : phase.Name,
                job = jobId,
                steps = [.. steps],
                timeoutInMinutes = phase.JobTimeoutInMinutes,
            };
            jobs.Add(job);
        }

        var stageVariables = GenVariables(VariableType.Build);
        return new StageAzDO
        {
            DisplayName = Build.Name,
            Stage = ToIdentifier(Build.Name, "Build"),
            Variables = stageVariables.IsNullOrEmpty() ? null : stageVariables,
            Jobs = [.. jobs],
        };
    }

    /// <summary>
    /// Maps a classic phase's declared dependencies onto the identifiers of the generated jobs.
    /// </summary>
    /// <remarks>
    /// A classic phase names its dependencies explicitly by refName, and may name more than one. This
    /// previously emitted the preceding job in iteration order instead, which serialised phases that
    /// were meant to run in parallel and silently dropped every dependency of a fan-in but the last.
    /// </remarks>
    private string[]? GenDependsOn(Phase phase, Dictionary<string, string> jobIdByRefName)
    {
        if (phase.Dependencies.IsNullOrEmpty()) return null;

        var dependsOn = new List<string>(phase.Dependencies.Count);
        foreach (var dependency in phase.Dependencies)
        {
            if (jobIdByRefName.TryGetValue(dependency.Scope ?? string.Empty, out var jobId))
            {
                if (!dependsOn.Contains(jobId)) dependsOn.Add(jobId);
            }
            else
                _warnings.Add($"phase '{phase.Name}' depends on '{dependency.Scope}', which was not converted, so the dependency is missing from the generated YAML");
        }

        return dependsOn.Count == 0 ? null : [.. dependsOn];
    }

    private TriggerAzDO? GenTrigger()
    {
        if (Build.Triggers.IsNullOrEmpty()) return null;
        //TODO(#182): only continuous integration triggers are converted; pull request, scheduled and
        //build-completion triggers are skipped. https://github.com/f2calv/yamlizr/issues/182
        var trig = Build.Triggers.OfType<ContinuousIntegrationTrigger>().FirstOrDefault();
        var unconverted = Build.Triggers.Where(p => !ReferenceEquals(p, trig)).ToList();
        if (!unconverted.IsNullOrEmpty())
            _warnings.Add($"{unconverted.Count} trigger(s) of type {string.Join(", ", unconverted.Select(p => p.TriggerType))} are not converted; add them manually, see https://github.com/f2calv/yamlizr/issues/182");
        if (trig is null) return null;

        var trigger = new TriggerAzDO { batch = trig.BatchChanges };
        if (!trig.BranchFilters.IsNullOrEmpty())
            trigger.branches = GenBranchFilters(trig.BranchFilters);
        if (!trig.PathFilters.IsNullOrEmpty())
            trigger.paths = GenPathFilters(trig.PathFilters);
        return trigger;
    }

    private static IncludeExclude GenBranchFilters(List<string> branchFilters)
    {
        var include = new List<string>(branchFilters.Count);
        var exclude = new List<string>(branchFilters.Count);
        foreach (var branch in branchFilters)
        {
            var value = branch.Substring(1).Replace("refs/heads/", string.Empty);
            if (branch.StartsWith('+')) include.Add(value); else exclude.Add(value);
        }
        return new IncludeExclude
        {
            include = include.IsNullOrEmpty() ? null : [.. include],
            exclude = exclude.IsNullOrEmpty() ? null : [.. exclude],
        };
    }

    private static IncludeExclude GenPathFilters(List<string> pathFilters)
    {
        var include = new List<string>(pathFilters.Count);
        var exclude = new List<string>(pathFilters.Count);
        foreach (var path in pathFilters)
        {
            var value = path;
            if (value.Length == 2 && path[1] == '/') continue;
            if (value.StartsWith("+/")) value = "+" + value.Substring(2);
            if (value.StartsWith("-/")) value = "-" + value.Substring(2);
            if (value.StartsWith('+'))
                include.Add(value.Substring(1));
            else
                exclude.Add(value.Substring(1));
        }
        return new IncludeExclude
        {
            include = include.IsNullOrEmpty() ? null : [.. include],
            exclude = exclude.IsNullOrEmpty() ? null : [.. exclude],
        };
    }

    private List<Variable> GenVariables(VariableType type, ReleaseDefinitionEnvironment? environment = null)
    {
        List<Variable> variables;
        if (type == VariableType.Build)
        {
            variables = [with(Build.VariableGroups.Count + Build.Variables.Count)];
            foreach (var vg in Build.VariableGroups)
                variables.Add(new Variable { group = vg.Name });
            foreach (var kvp in Build.Variables)
                variables.Add(new Variable { name = kvp.Key, value = kvp.Value.Value });
        }
        else
        {
            if (environment is not null)
            {
                variables = [with(environment.VariableGroups.Count + environment.Variables.Count)];
                foreach (var id in environment.VariableGroups)
                    if (_variableGroupMap.TryGetValue(id, out var vg))
                        variables.Add(new Variable { group = vg.Name });
                foreach (var variable in environment.Variables)
                    variables.Add(new Variable { name = variable.Key, value = variable.Value.Value });
            }
            else
            {
                variables = [];
                if (!Release.VariableGroups.IsNullOrEmpty())
                    foreach (var id in Release.VariableGroups)
                        if (_variableGroupMap.TryGetValue(id, out var vg))
                            variables.Add(new Variable { group = vg.Name });
                foreach (var variable in Release.Variables)
                    variables.Add(new Variable { name = variable.Key, value = variable.Value.Value });
            }
        }
        return variables;
    }

    private static string GenCondition(string? condition) => string.IsNullOrWhiteSpace(condition) || condition.Equals(SucceededCondition, StringComparison.OrdinalIgnoreCase) ? SucceededCondition : condition;

    /// <summary>
    /// Converts a classic phase or environment name into a YAML job or stage identifier.
    /// </summary>
    /// <remarks>
    /// Azure DevOps accepts almost anything as a classic phase name, but a YAML identifier must match
    /// <c>[A-Za-z_][A-Za-z0-9_]*</c>. Sanitize() is not enough on its own: it only strips characters
    /// that are illegal in a file name, so a comma or a full stop survives into the identifier and the
    /// pipeline is rejected on upload.
    /// </remarks>
    internal static string ToIdentifier(string name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;

        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            var mapped = char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_';
            //collapse runs, and drop leading ones, so "Phase three, fan-in" does not become Phase_three__fan_in
            if (mapped == '_' && (builder.Length == 0 || builder[^1] == '_')) continue;
            builder.Append(mapped);
        }

        while (builder.Length > 0 && builder[^1] == '_') builder.Length--;

        if (builder.Length == 0) return fallback;

        // An identifier may not start with a digit.
        var identifier = builder.ToString();
        return char.IsAsciiDigit(identifier[0]) ? $"_{identifier}" : identifier;
    }

    /// <summary>
    /// Returns the identifier for <paramref name="name"/>, suffixed only as far as needed to be unique
    /// within <paramref name="used"/>, to which the result is added.
    /// </summary>
    /// <remarks>
    /// Azure Pipelines requires job identifiers to be unique within a stage, and resolves dependsOn
    /// case-insensitively, so uniqueness is tracked that way. Collisions are tested for rather than
    /// predicted from the phase names, because two distinct names can sanitise to one identifier.
    /// </remarks>
    private static string ToUniqueIdentifier(string name, string fallback, HashSet<string> used)
    {
        var identifier = ToIdentifier(name, fallback);
        if (used.Add(identifier)) return identifier;

        var suffix = 1;
        string candidate;
        do candidate = $"{identifier}_{suffix++}";
        while (!used.Add(candidate));
        return candidate;
    }

    private StageAzDO[]? GenReleaseStages()
    {
        if (Release.Environments.IsNullOrEmpty()) return null;

        //TODO(#182): release artifacts are not converted. Each artifact should become a resource or a
        //download step; until then a generated release pipeline has no inputs.
        //https://github.com/f2calv/yamlizr/issues/182
        if (!Release.Artifacts.IsNullOrEmpty())
            _warnings.Add($"{Release.Artifacts.Count} release artifact(s) are not converted, see https://github.com/f2calv/yamlizr/issues/182");

        var stages = new List<(ReleaseDefinitionEnvironment environment, string stageId, StageAzDO stage)>();
        var usedStageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var environment in Release.Environments)
        {
            var jobs = GenReleaseJobs(environment);
            if (jobs.IsNullOrEmpty()) continue;

            var variables = GenVariables(VariableType.Release, environment);
            var stageName = ToUniqueIdentifier(environment.Name, $"Stage_{stages.Count + 1}", usedStageIds);
            if (HasApprovals(environment))
                ConvertToDeploymentJobs(environment, stageName, jobs);
            var stage = new StageAzDO
            {
                // The release definition names the document, not each stage within it.
                DisplayName = string.IsNullOrWhiteSpace(environment.Name) ? stageName : environment.Name,
                Jobs = [.. jobs],
                Stage = stageName,
                Variables = variables.IsNullOrEmpty() ? null : variables,
            };
            stages.Add((environment, stageName, stage));
        }
        var stageNames = stages
            .Where(item => !string.IsNullOrWhiteSpace(item.environment.Name))
            .GroupBy(item => item.environment.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().stageId, StringComparer.OrdinalIgnoreCase);
        foreach (var (environment, _, stage) in stages)
            ApplyReleaseStartRule(environment, stage, stageNames);

        var stageById = stages.ToDictionary(item => item.stageId, item => item.stage, StringComparer.OrdinalIgnoreCase);
        var cyclicStages = stages
            .Where(item => DependsOnStage(item.stage, item.stageId, stageById, []))
            .Select(item => item.stage)
            .ToArray();
        foreach (var stage in cyclicStages)
            DisableStage(stage, "cyclic stage dependencies");

        return stages.IsNullOrEmpty() ? null : [.. stages.Select(item => item.stage)];
    }

    private void ApplyReleaseStartRule(
        ReleaseDefinitionEnvironment environment,
        StageAzDO stage,
        Dictionary<string, string> stageNames)
    {
        if (environment.Schedules?.Count > 0 || environment.EnvironmentTriggers?.Count > 0)
        {
            DisableStage(stage, "unsupported stage schedule or environment trigger");
            return;
        }

        var conditions = environment.Conditions;
        if (conditions is null)
        {
            DisableStage(stage, "missing stage start rules");
            return;
        }
        if (conditions.Count == 0)
        {
            stage.DependsOn = [];
            if (_targetServer)
                DisableStage(stage, "manual-only stages are not supported on Azure DevOps Server");
            else
                stage.Trigger = "manual";
            return;
        }

        if (conditions.Count == 1
            && conditions[0].ConditionType == ConditionType.Event
            && string.Equals(conditions[0].Name, "ReleaseStarted", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(conditions[0].Value))
        {
            stage.DependsOn = [];
            return;
        }

        var nonDependency = conditions.FirstOrDefault(condition => condition.ConditionType is not (ConditionType.EnvironmentState or ConditionType.Event))
            ?? conditions.FirstOrDefault(condition => condition.ConditionType != ConditionType.EnvironmentState);
        if (nonDependency is not null)
        {
            DisableStage(stage, $"unsupported or mixed {nonDependency.ConditionType} stage start rule");
            return;
        }

        ApplyStageDependencies(conditions, stage, stageNames);
    }

    private void ApplyStageDependencies(
        IList<Condition> conditions,
        StageAzDO stage,
        Dictionary<string, string> stageNames)
    {
        var dependencies = new List<string>();
        foreach (var condition in conditions)
        {
            if (condition.ConditionType != ConditionType.EnvironmentState
                || condition.Value != "4"
                || string.IsNullOrWhiteSpace(condition.Name)
                || !stageNames.TryGetValue(condition.Name, out var dependency))
            {
                DisableStage(stage, $"unsupported or unresolved {condition.ConditionType} stage start rule");
                return;
            }
            if (!dependencies.Contains(dependency, StringComparer.OrdinalIgnoreCase))
                dependencies.Add(dependency);
        }
        stage.DependsOn = [.. dependencies];
    }

    private void DisableStage(StageAzDO stage, string reason)
    {
        stage.DependsOn = [];
        stage.Condition = "eq(1, 0)";
        stage.Trigger = null;
        _warnings.Add($"stage '{stage.DisplayName}' is disabled because of {reason}; edit its YAML start rule before enabling it, see https://github.com/f2calv/yamlizr/issues/427");
    }

    private static bool DependsOnStage(
        StageAzDO stage,
        string target,
        Dictionary<string, StageAzDO> stages,
        HashSet<string> visited)
    {
        foreach (var dependency in stage.DependsOn ?? [])
            if (string.Equals(dependency, target, StringComparison.OrdinalIgnoreCase)
                || visited.Add(dependency) && stages.TryGetValue(dependency, out var next)
                    && DependsOnStage(next, target, stages, visited))
                return true;
        return false;
    }

    private static bool HasApprovals(ReleaseDefinitionEnvironment environment)
        //classic environments always carry an automated approval, only a real gate is worth reporting
        => environment.PreDeployApprovals?.Approvals?.Any(p => !p.IsAutomated) == true
            || environment.PostDeployApprovals?.Approvals?.Any(p => !p.IsAutomated) == true
            || environment.PreDeploymentGates?.Gates?.Count > 0
            || environment.PostDeploymentGates?.Gates?.Count > 0;

    private void ConvertToDeploymentJobs(ReleaseDefinitionEnvironment environment, string environmentName, List<Job> jobs)
    {
        var preApprovers = environment.PreDeployApprovals?.Approvals?.Count(approval => !approval.IsAutomated) ?? 0;
        var postApprovers = environment.PostDeployApprovals?.Approvals?.Count(approval => !approval.IsAutomated) ?? 0;
        var preGates = DescribeGates(environment.PreDeploymentGates);
        var postGates = DescribeGates(environment.PostDeploymentGates);
        _warnings.Add($"environment '{environmentName}': pre-deployment {preApprovers} approver(s), gates: {preGates}; post-deployment {postApprovers} approver(s), gates: {postGates}.");
        _warnings.Add($"environment '{environmentName}': the pipeline deploys without approval until checks are configured; Azure DevOps may create the environment without checks. Create and verify the environment and its checks before running.");
        if (postApprovers > 0 || environment.PostDeploymentGates?.Gates?.Count > 0)
            _warnings.Add($"environment '{environmentName}': post-deployment approvals and gates have no direct equivalent; consider a check before the next stage.");

        var usedJobIds = new HashSet<string>(jobs.Select(job => job.job), StringComparer.OrdinalIgnoreCase);
        var renamedJobIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            var jobId = job.job ?? throw new InvalidOperationException("A generated release job has no identifier.");
            // Azure Pipelines reserves "deploy" as a deployment-job identifier.
            if (string.Equals(jobId, "deploy", StringComparison.OrdinalIgnoreCase))
            {
                var replacement = ToUniqueIdentifier("DeploymentJob", "DeploymentJob", usedJobIds);
                renamedJobIds.Add(jobId, replacement);
                jobId = replacement;
                _warnings.Add($"deployment job '{job.job}' was renamed to '{replacement}'; review job conditions and output references.");
            }
            job.deployment = jobId;
            job.job = null;
            job.environment = new AzurePipelinesToGitHubActionsConverter.Core.AzurePipelines.Environment { name = environmentName };
            job.strategy = new Strategy
            {
                runOnce = new RunOnce
                {
                    deploy = new Deploy
                    {
                        steps = [new Step { checkout = "self" }, new Step { download = "none" }, .. job.steps ?? []],
                    },
                },
            };
            job.steps = null;
        }
        foreach (var job in jobs.Where(item => item.dependsOn is not null))
            job.dependsOn = [.. job.dependsOn.Select(id => renamedJobIds.TryGetValue(id, out var replacement) ? replacement : id)];
    }

    private string DescribeGates(ReleaseDefinitionGatesStep? gateStep)
    {
        if (gateStep?.Gates is not { Count: > 0 } gates) return "none";
        return string.Join("; ", gates.Select((gate, index) =>
        {
            var types = gate.Tasks?.Select(task =>
                TryParseMajorVersion(task.Version, out var version)
                && _taskMap.TryGetValue(task.TaskId, out var versions)
                && versions.TryGetValue(version, out var taskInfo)
                && !string.IsNullOrWhiteSpace(taskInfo.Name)
                    ? taskInfo.Name
                    : $"unknown task type ({task.TaskId})").ToArray();
            return $"gate {index + 1}: {(types is { Length: > 0 } ? string.Join(", ", types) : "unknown gate type")}";
        }));
    }

    private List<Job> GenReleaseJobs(ReleaseDefinitionEnvironment environment)
    {
        var jobName = string.Empty;
        var jobs = new List<Job>();
        var usedJobIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        //TODO(#182): --phasetype selects a single deploy phase type, the rest are skipped.
        //https://github.com/f2calv/yamlizr/issues/182
        var skipped = environment.DeployPhases.Count(p => p.PhaseType != _phaseType);
        if (skipped > 0)
            _warnings.Add($"stage '{environment.Name}' has {skipped} deploy phase(s) that are not {_phaseType} and are not converted, see https://github.com/f2calv/yamlizr/issues/182");
        var j = 0;
        foreach (var phase in environment.DeployPhases.Where(p => p.PhaseType == _phaseType).OrderBy(p => p.Rank))
        {
            var steps = new List<Step>(phase.WorkflowTasks.Count);
            foreach (var task in phase.WorkflowTasks)
                if (task.Enabled)
                    steps.AddRange(GenSteps(task));
            if (steps.IsNullOrEmpty()) continue;
            var deploymentInput = phase.GetDeploymentInput();
            //a classic deploy phase can have no name, which used to throw from Sanitize().Replace()
            var phaseName = string.IsNullOrWhiteSpace(phase.Name) ? $"Phase {j + 1}" : phase.Name;
            var job = new Job
            {
                cancelTimeoutInMinutes = deploymentInput.JobCancelTimeoutInMinutes,
                condition = GenCondition(deploymentInput.Condition),
                dependsOn = string.IsNullOrWhiteSpace(jobName) ? null : [jobName],
                displayName = phaseName,
                job = ToUniqueIdentifier(phaseName, $"Phase_{j + 1}", usedJobIds),
                steps = [.. steps],
                timeoutInMinutes = deploymentInput.TimeoutInMinutes,
            };
            jobs.Add(job);
            jobName = job.job;
            j++;
        }
        return jobs;
    }

    private List<Step> GenSteps(BuildDefinitionStep task)
        => GenSteps(task.TaskDefinition.Id, task.DisplayName, task.TaskDefinition.VersionSpec, task.Inputs, task.Environment, task.Condition, task.ContinueOnError, task.TimeoutInMinutes);

    private List<Step> GenSteps(WorkflowTask task)
        => GenSteps(task.TaskId, task.Name, task.Version, task.Inputs, task.Environment, task.Condition, task.ContinueOnError, task.TimeoutInMinutes);

    private List<Step> GenSteps(TaskGroupStep task, Dictionary<string, string?>? parameters)
        => GenSteps(task.Task.Id, task.DisplayName, task.Task.VersionSpec, task.Inputs, task.Environment, task.Condition, task.ContinueOnError, task.TimeoutInMinutes, parameters);

    private List<Step> GenSteps(Guid Id, string displayName, string semver, IDictionary<string, string>? inputs, IDictionary<string, string>? env,
        string? condition, bool continueOnError, int timeoutInMinutes, Dictionary<string, string?>? parameters = null)
    {
        if (!TryParseMajorVersion(semver, out var version))
        {
            _warnings.Add($"step '{displayName}' (task {Id}) has an unusable version '{semver}' and was not converted");
            return [];
        }
        if (_taskMap.TryGetValue(Id, out var taskObjs) && taskObjs.TryGetValue(version, out var taskObj))
            return
            [
                new Step
                {
                    condition = GenCondition(condition) == SucceededCondition ? null : GenCondition(condition),//todo: add "succeeded()" as default in Sam's lib
                    continueOnError = continueOnError,
                    displayName = displayName,
                    env = env is { Count: > 0 } ? [with(env)] : null,
                    inputs = inputs is { Count: > 0 } ? ProcessTaskInputs([with(inputs)]) : null,
                    task = string.IsNullOrWhiteSpace(taskObj.ContributionIdentifier) ? $"{taskObj.Name}@{version}"
                        : $"{taskObj.ContributionIdentifier}.{taskObj.Name}@{version}",
                    timeoutInMinutes = timeoutInMinutes,
                }
            ];
        var template = GetOrCreateTaskGroupTemplate();
        if (template is null)
        {
            //Neither an installed task nor a known task group, e.g. the extension has since been
            //uninstalled. Previously this fell through to a Template with a null taskGroup and threw
            //an NRE, see https://github.com/f2calv/yamlizr/issues/177
            _warnings.Add($"step '{displayName}' references task or task group {Id} v{version}, which is not installed in this organisation, and was not converted");
            return [];
        }
        var inlinedSteps = template.Steps ?? [];
        return _inlineTaskGroups ? [.. inlinedSteps] : GetSteps(template, inputs);

        Template? GetOrCreateTaskGroupTemplate()
        {
            var key = new TaskGroupVersion(Id, version);
            if (_taskGroupTemplateMap.TryGetValue(key, out var template))
                return template;
            else
            {
                if (!_taskGroupMap.TryGetValue(key, out var taskGroup))
                    return null;
                template = new Template { TaskGroup = taskGroup };
                // Declared as a sequence for the schema, but substitution below needs a lookup.
                Dictionary<string, string?>? parameterDefaults = null;
                if (!taskGroup.Inputs.IsNullOrEmpty())
                {
                    template.Parameters = [with(taskGroup.Inputs.Count)];
                    parameterDefaults = [with(taskGroup.Inputs.Count)];
                    foreach (var input in taskGroup.Inputs)
                    {
                        var defaultValue = string.IsNullOrWhiteSpace(input.DefaultValue) ? null : input.DefaultValue;
                        template.Parameters.Add(new TemplateParameter { Name = input.Name, @default = defaultValue });
                        parameterDefaults[input.Name] = defaultValue;
                    }
                }
                var taskGroupSteps = taskGroup.Tasks.Where(p => p.Enabled).ToList();
                if (!taskGroupSteps.IsNullOrEmpty())
                {
                    var steps = new List<Step>(taskGroupSteps.Count);
                    foreach (var taskGroupStep in taskGroupSteps)
                        steps.AddRange(GenSteps(taskGroupStep, parameterDefaults));
                    template.Steps = [.. steps];
                }
                template.Steps ??= [];//handle when all tasks within taskgroup are disabled
                _taskGroupTemplateMap.TryAdd(key, template);
                return template;
            }
        }

        Dictionary<string, string>? ProcessTaskInputs(Dictionary<string, string> inputs)
        {
            if (inputs.IsNullOrEmpty()) return null;

            var newInputs = new Dictionary<string, string>();//create a new dictionary to preserve the key order from the incoming
            foreach (var key in inputs.Keys.ToList())
            {
                var inputValue = inputs[key];

                //check for existance of the input key in the actual task keys (99.9% of times this is fine, however the task version in the definition could go stale...)
                if (taskObj.InputMap is null || !taskObj.InputMap.TryGetValue(key, out var sourceInput))
                    continue;

                //strip inputs where the default value matches
                if (inputValue == sourceInput.DefaultValue)
                    continue;

                //strip leading/trailing whitespace from multi-line strings
                inputValue = MultiLineTrim(inputValue);

                //replace task group variables with parameters only if taskgroup templates are required
                if (!_inlineTaskGroups && parameters is not null)
                    inputValue = ConvertVarsTo2Params(inputValue);

                //replace task inputs with the primary/top-most task alias (if one exists)
                newInputs.Add(sourceInput.Aliases is { Count: > 0 } aliases ? aliases[0] : key, inputValue);
            }

            return newInputs.IsNullOrEmpty() ? null : newInputs;

            static string MultiLineTrim(string input)
            {
                var sb = new StringBuilder();
                if (string.IsNullOrWhiteSpace(input)) return sb.ToString();
                var lines = input.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    var str = i == 0 || i == lines.Length - 1 ? lines[i].Trim() : lines[i].TrimEnd();
                    sb.Append(str);
                    if (i != lines.Length - 1) sb.Append('\n');
                }
                return sb.ToString();
            }

            string ConvertVarsTo2Params(string val)
            {
                if (string.IsNullOrWhiteSpace(val)) return val;
                foreach (var param in parameters)
                {
                    var replacement = $"${{{{ parameters.{param.Key} }}}}";
                    foreach (var pattern in new[] { $@"\$\({param.Key}\)", $@"variables\['{param.Key}'\]" })
                    {
                        var match = new Regex(pattern, RegexOptions.IgnoreCase);
                        val = match.Replace(val, replacement);
                    }
                }
                return val;
            }
        }
    }

    private List<Step> GetSteps(Template template, IDictionary<string, string>? inputs) => GenSteps(template, inputs is null ? [] : [with(inputs)]);

    private List<Step> GenSteps(Template template, Dictionary<string, string> inputs)
    {
        //a template is only ever built with its task group set, and a null one is what issue #177 was
        var taskGroup = template.TaskGroup ?? throw new GenericException($"{nameof(Template)} has no task group, see https://github.com/f2calv/yamlizr/issues/177");
        var filename = $"{taskGroup.Name.Sanitize()}-v{taskGroup.Version.Major}.yml";
        foreach (var key in inputs.Keys.ToList())
        {
            var input = taskGroup.Inputs.FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (input is not null && string.IsNullOrWhiteSpace(inputs[key]))
                inputs[key] = input.DefaultValue;
        }
        return [new Step { template = $"../{_templatesFolder}/{filename}", parameters = inputs.IsNullOrEmpty() ? null : inputs }];
    }

    /// <summary>Reads the major version from a classic task version spec such as <c>2.*</c>.</summary>
    private static bool TryParseMajorVersion(string semver, out int major)
    {
        major = 0;
        if (string.IsNullOrWhiteSpace(semver)) return false;
        if (!SemVersion.TryParse(semver.Replace(".*", ".0"), SemVersionStyles.OptionalPatch, out var version)) return false;
        if (!long.TryParse(version.Major.ToString(), out var majorLong)) return false;
        if (majorLong is < 0 or > int.MaxValue) return false;
        major = (int)majorLong;
        return true;
    }
}
