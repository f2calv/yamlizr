# yamlizr

The `yamlizr` .NET global tool converts Azure DevOps Classic Designer Build and
Release Definitions, and any Task Groups they reference, into Azure Pipelines YAML or GitHub Actions
workflows.

Generated YAML is **not production ready**. Review unsupported constructs, missing approvals/gates
and generated files before putting them into use.

## Quick Start

Install with a .NET SDK and the .NET and ASP.NET Core runtimes required by the selected package version.
This checkout targets .NET 10 and 11 and uses a stable .NET 11 SDK. The
[NuGet tool](https://www.nuget.org/packages/yamlizr) exposes the `yamlizr` command.

```powershell
dotnet tool install --global yamlizr
$env:CasCap__AzureDevOpsOptions__PAT = Read-Host 'Azure DevOps token' -MaskInput
yamlizr generate `
  --organisation https://dev.azure.com/example-org `
  --project ExampleProject `
  --outputpath "$PWD\out" `
  --create-directory
```

The PowerShell 7 example writes under `out/ExampleProject/`. Clear the environment token afterward.
The [Linux container alternative](https://github.com/f2calv/yamlizr/blob/main/README.md#container)
needs no local .NET installation; verified image platforms are `linux/amd64`, `linux/arm64` and
`linux/arm/v7`.

## Commands

[`Program`](https://github.com/f2calv/yamlizr/blob/main/src/CasCap.DevOpsYamlizrCli/Program.cs)
defines `--help`, `--version` and the required `generate` subcommand.

```shell
yamlizr --help
yamlizr generate --help
```

The [`generate` contract](https://github.com/f2calv/yamlizr/blob/main/src/CasCap.DevOpsYamlizrCli/Commands/GenerateCommand.cs):

| Option | Contract |
| --- | --- |
| `-pat`, `--token` | PAT or pipeline access token; prefer configuration over secret arguments. |
| `-org`, `--organisation` | Absolute organization URI. |
| `-proj`, `--project` | Existing team project name. |
| `-out`, `--outputpath` | Output base directory. Pass explicitly: source uses the application base directory although help says current directory. |
| `--create-directory` | Creates missing output directory without an interactive prompt. |
| `--filter` | Case-insensitive name substring, not a wildcard. |
| `--phasetype` | Release phase type, default `AgentBasedDeployment`; other enum choices are not a fidelity guarantee. |
| `--inline` | Expands task groups into the calling job instead of separate template files. |
| `--githubactions` | Also converts to GitHub Actions; forces task groups inline. |
| `--target-server` | Targets Azure DevOps Server; manual-only stages are disabled until their YAML is edited. |
| `--parallelism` | Parallel conversion; definition retrieval and output already use parallel loops. |

## Behavior and Limits

- Reads Azure DevOps definitions; it does not update them or queue pipelines.
- Appends the project name unless the output directory's final segment already matches it.
  Writes `AzureDevOpsBuilds`, `AzureDevOpsReleases`, and non-inlined `AzureDevOpsTaskGroups`;
  GitHub conversion adds `GitHubBuilds` and `GitHubReleases`.
- Definition filenames contain a sanitized name and ID. Matching files are overwritten; stale files
  from earlier runs are not removed. Treat generated YAML and logs as potentially sensitive.
- Missing credentials, invalid organization URI, project lookup and connection failures return `1`.
  Collected conversion errors and warnings can still end with `0`: inspect the final summary.
- Unsupported triggers, artifacts, approvals and gates need manual review. GitHub Actions variable
  groups and job cancellation timeouts also require manual recreation.
- For each reported deployment environment, create or inspect it and configure checks before running.
  Azure DevOps can create a missing environment without checks; deployment jobs do not themselves
  enforce approvals. Post-deployment checks have no direct equivalent; consider a check before the
  next stage.
- GitHub Actions conversion fails explicitly for deployment jobs, manual or conditional stage start
  rules, and conditional jobs within stages. An older workflow from a previous run can remain in the
  output directory.
  See the detailed [conversion coverage](https://github.com/f2calv/yamlizr/blob/main/README.md#conversion-coverage).
- There is no automatic generated-YAML preview validation in this command and no CLI-level retry or
  rate limiter. A successful conversion is not proof that a pipeline will deploy correctly.
- Progress is reported as periodic plain-text lines suitable for terminals and redirected logs.

## Configuration

[`AppHost`](https://github.com/f2calv/yamlizr/blob/main/src/CasCap.DevOpsYamlizrCli/AppHost.cs)
layers these sources, later sources winning:

1. `appsettings.json` next to the tool
2. `appsettings.json` in the current working directory
3. optional `appsettings.Local.json` in the current working directory
4. .NET User Secrets
5. environment variables

The local overlay uses CasCap.Common.Configuration 5.3.0. It is gitignored and excluded from
tool packages and publish output; the installed tool directory is not searched for local overrides.
JSON reload is disabled. User Secrets and environment variables still override the local file,
so existing configurations need no migration.

The bindable
[`AzureDevOpsOptions`](https://github.com/f2calv/yamlizr/blob/main/src/CasCap.Api.AzureDevOps/Models/AzureDevOpsOptions.cs)
section is `CasCap:AzureDevOpsOptions`. Explicit command options win over these sources.
When both are empty, `SYSTEM_ACCESSTOKEN`, `SYSTEM_COLLECTIONURI` and `SYSTEM_TEAMPROJECT`
are fallbacks, not overrides. User Secrets are loaded explicitly in every environment.

## Configuration Examples

Minimal working-directory `appsettings.json`, with the token supplied separately:

```json
{
  "CasCap": {
    "AzureDevOpsOptions": {
      "OrganisationUri": "https://dev.azure.com/example-org",
      "Project": "ExampleProject"
    }
  }
}
```

An unattended run can instead supply all connection fields via environment:

```powershell
$env:CasCap__AzureDevOpsOptions__PAT = Read-Host 'Azure DevOps token' -MaskInput
$env:CasCap__AzureDevOpsOptions__OrganisationUri = 'https://dev.azure.com/example-org'
$env:CasCap__AzureDevOpsOptions__Project = 'ExampleProject'
yamlizr generate --outputpath "$PWD\out" --create-directory
```

Use a valid unexpired token with Project and Team, Build, Release, Task Groups and Variable Groups read permissions,
plus the project's required access. See the full
[permission guidance](https://github.com/f2calv/yamlizr/blob/main/README.md#personal-access-token)
and [pipeline token mapping](https://github.com/f2calv/yamlizr/blob/main/README.md#running-inside-a-pipeline).
Never commit a token; container environment values remain inspectable.

## Dependency Graph

The CLI references the conversion library in this repository and these six runtime packages.
Release consumes the published CasCap.Common.Configuration 5.3.0 package; Debug substitutes its
sibling source project.
See the [conversion flow](https://github.com/f2calv/yamlizr/blob/main/README.md#data-flow)
and the library's own dependency graph for its transitive dependencies.

```mermaid
graph TD
  cli([yamlizr]) --> library[CasCap.Api.AzureDevOps]
  cli --> configuration[CasCap.Common.Configuration]
  cli --> fonts[Figgle.Fonts]
  cli --> command[McMaster.Extensions.CommandLineUtils]
  cli --> hostingcommand[McMaster.Extensions.Hosting.CommandLine]
  cli --> secrets[Microsoft.Extensions.Configuration.UserSecrets]
  cli --> hosting[Microsoft.Extensions.Hosting]
  classDef owned fill:#dbeafe,stroke:#1d4ed8,color:#1e3a8a
  classDef published fill:#dcfce7,stroke:#15803d,color:#14532d
  class cli owned
  class library,configuration,fonts,command,hostingcommand,secrets,hosting published
```

The diagram is supplemental; registry renderers may not render Mermaid. See the
[library README](https://github.com/f2calv/yamlizr/blob/main/src/CasCap.Api.AzureDevOps/README.md)
for embedding conversion in a .NET host.

## License

[MIT License](https://github.com/f2calv/yamlizr/blob/main/LICENSE).
