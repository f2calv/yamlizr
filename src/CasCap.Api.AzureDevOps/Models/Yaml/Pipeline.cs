using AzurePipelinesToGitHubActionsConverter.Core;
using CasCap.Utilities;
using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace CasCap.Models;

/// <summary>Root of a generated Azure Pipelines YAML document.</summary>
/// <remarks>
/// Property order is the serialised order, so members are declared in the order the Azure Pipelines
/// schema conventionally presents them rather than alphabetically. Only one of <see cref="Stages"/>,
/// <see cref="Jobs"/> and <see cref="Steps"/> is populated, because a document that mixes them is
/// rejected.
/// <para>See <see href="https://learn.microsoft.com/azure/devops/pipelines/yaml-schema" />.</para>
/// </remarks>
public class Pipeline
{
    /// <summary>Build number format, emitted as the pipeline <c>name</c>.</summary>
    [YamlMember(Alias = "name")]
    public string? Name { get; set; }

    /// <summary>Parameters this document declares when it is used as a template.</summary>
    /// <remarks>A sequence, not a mapping; see <see cref="TemplateParameter"/>.</remarks>
    [YamlMember(Alias = "parameters")]
    public List<TemplateParameter>? Parameters { get; set; }

    /// <summary>Container image every job runs in.</summary>
    [YamlMember(Alias = "container")]
    public string? Container { get; set; }

    /// <summary>Repositories, containers and pipelines the run consumes.</summary>
    [YamlMember(Alias = "resources")]
    public Resources? Resources { get; set; }

    /// <summary>Continuous integration trigger.</summary>
    [YamlIgnore]
    public TriggerAzDO? Trigger { get; set; }

    /// <summary>Pull request trigger.</summary>
    [YamlIgnore]
    public TriggerAzDO? Pr { get; set; }

    /// <summary>Emit <c>trigger: none</c> when no continuous integration trigger is supplied.</summary>
    [YamlIgnore]
    public bool DisableImpliedTrigger { get; set; }

    /// <summary>Emit <c>pr: none</c> when no pull request trigger is supplied.</summary>
    [YamlIgnore]
    public bool DisableImpliedPr { get; set; }

    /// <summary>Continuous integration trigger in its Azure Pipelines scalar-or-mapping form.</summary>
    [YamlMember(Alias = "trigger")]
    public object? SerializedTrigger => Trigger is not null ? Trigger : DisableImpliedTrigger ? "none" : null;

    /// <summary>Pull request trigger in its Azure Pipelines scalar-or-mapping form.</summary>
    [YamlMember(Alias = "pr")]
    public object? SerializedPr => Pr is not null ? Pr : DisableImpliedPr ? "none" : null;

    /// <summary>Scheduled triggers.</summary>
    [YamlMember(Alias = "schedules")]
    public Schedule[]? Schedules { get; set; }

    /// <summary>Agent pool every job runs on unless it overrides this.</summary>
    [YamlMember(Alias = "pool")]
    public Pool? Pool { get; set; }

    /// <summary>Matrix or parallel execution strategy.</summary>
    [YamlMember(Alias = "strategy")]
    public Strategy? Strategy { get; set; }

    /// <summary>Pipeline-scoped variables, including linked variable groups.</summary>
    /// <remarks>Omitted entirely when empty, because <c>variables: []</c> is rejected by the schema.</remarks>
    [YamlMember(Alias = "variables")]
    public List<Variable>? Variables { get; set; }

    /// <summary>Stages, used when the definition produced more than one.</summary>
    [YamlMember(Alias = "stages")]
    public StageAzDO[]? Stages { get; set; }

    /// <summary>Jobs, used when the definition produced a single stage with more than one job.</summary>
    [YamlMember(Alias = "jobs")]
    public Job[]? Jobs { get; set; }

    /// <summary>Steps, used when the definition produced a single job.</summary>
    [YamlMember(Alias = "steps")]
    public Step[]? Steps { get; set; }

    /// <summary>Service containers available to the run.</summary>
    [YamlMember(Alias = "services")]
    public Dictionary<string, string>? Services { get; set; }

    /// <summary>Reports settings the GitHub Actions converter cannot preserve.</summary>
    /// <returns>Warnings to include in the conversion summary.</returns>
    public IReadOnlyList<string> GetGitHubActionsWarnings()
    {
        var warnings = new List<string>();
        var jobs = (Jobs ?? []).Concat((Stages ?? []).SelectMany(stage => stage.Jobs ?? []));
        if (Variables?.Any(variable => variable.group is not null) == true
            || Stages?.Any(stage => stage.Variables?.Any(variable => variable.group is not null) == true) == true)
            warnings.Add("GitHub Actions conversion does not import Azure DevOps variable groups; generated group entries are not usable. Recreate their values manually.");

        if (jobs.Any(job => job.cancelTimeoutInMinutes != 0))
            warnings.Add("GitHub Actions conversion does not preserve the Azure DevOps job cancellation timeout.");
        return warnings;
    }

    /// <summary>Converts this pipeline to a GitHub Actions workflow.</summary>
    /// <remarks>
    /// The external converter treats <c>none</c> as a branch name. Remove disabled triggers before
    /// conversion and provide a manual entry point when the generated pipeline has no push trigger.
    /// </remarks>
    /// <returns>The converted YAML, or null when the converter produces no result.</returns>
    /// <exception cref="NotSupportedException">Thrown when deployment checks or stage/job conditions cannot be preserved safely.</exception>
    public string? ToGitHubActions()
    {
        if (Jobs?.Any(job => job.deployment is not null) == true
            || Stages?.Any(stage => stage.Jobs?.Any(job => job.deployment is not null) == true) == true)
            throw new NotSupportedException("GitHub Actions conversion cannot safely preserve deployment environment checks; convert them manually.");
        if (Stages?.Any(stage => stage.Trigger is not null || stage.Condition is not null) == true)
            throw new NotSupportedException("GitHub Actions conversion cannot safely preserve manual or conditional stage start rules; convert them manually.");
        if (Stages?.Any(stage => stage.Jobs?.Any(job => job.condition is not null
            && !job.condition.Equals("succeeded()", StringComparison.OrdinalIgnoreCase)) == true) == true)
            throw new NotSupportedException("GitHub Actions conversion cannot safely preserve conditional jobs within stages; convert them manually.");

        var yaml = new YamlStream();
        using (var reader = new StringReader(ToString()))
            yaml.Load(reader);

        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        if (DisableImpliedTrigger && Trigger is null)
            root.Children.Remove(new YamlScalarNode("trigger"));
        if (DisableImpliedPr && Pr is null)
            root.Children.Remove(new YamlScalarNode("pr"));

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        yaml.Save(writer, assignAnchors: false);
        var result = new Conversion(false).ConvertAzurePipelineToGitHubAction(
            writer.ToString(), addWorkFlowDispatch: DisableImpliedTrigger && Trigger is null)?.actionsYaml;
        if (string.IsNullOrWhiteSpace(result)) return result;
        var warnings = GetGitHubActionsWarnings();
        return string.Concat(warnings.Select(warning => $"# WARNING: {warning}{System.Environment.NewLine}")) + result;
    }

    /// <summary>Serialises this pipeline to Azure Pipelines YAML.</summary>
    /// <remarks>
    /// Unset properties are omitted, aliases are disabled so a repeated object is written out in full
    /// rather than referenced, and <see cref="LiteralMultilineEventEmitter"/> keeps a multi-line
    /// script readable as a literal block scalar. The final replacement restores the trailing newline
    /// that the clip indicator would otherwise strip from such a block.
    /// </remarks>
    /// <returns>The YAML document.</returns>
    public override string ToString()
    {
        var serializer = new SerializerBuilder()
            .WithAttributeOverride<Job>(job => job.deployment, new YamlMemberAttribute { Order = -1 })
            .WithEventEmitter(e => new LiteralMultilineEventEmitter(e))
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitDefaults)
            .DisableAliases()
            .Build();
        var str = serializer.Serialize(this);
        return str.Replace(": |-\r\n", ": |\r\n");
    }
}
