# CasCap.Api.AzureDevOps.Tests

xUnit v3 tests for the Azure DevOps client and YAML generator, running on Microsoft.Testing.Platform.
Use the offline suites without credentials; live suites read an explicitly configured Azure DevOps project.

## Layout

```text
Tests/
|-- YamlizrTestData.cs        # Offline builders for Azure DevOps definitions
|-- Unit/                     # Self-contained, no external services
|   |-- YamlPipelineGeneratorTests.cs
|   |-- PipelineSerializationTests.cs
|   |-- PreviewAssertionsTests.cs
|   |-- ProgressReporterTests.cs
|   `-- TaskCatalogSerializationTests.cs
`-- Integration/              # Requires a live Azure DevOps organisation
    |-- TestBase.cs                 # Shared configuration, logging and service setup
    |-- ApiServiceTests.cs          # Task catalogue retrieval
    |-- PipelineValidationTests.cs  # Hand-written YAML submitted to the preview endpoint
    `-- FixtureConversionTests.cs   # Every fixture definition converted, then validated
```

## Test Counts

| Suite | Test methods | Expanded cases |
| --- | --- | --- |
| Unit | 60 | 89 |
| Integration | 12 | 15 |
| **Total** | **72** | **104** |

Counts are source-declared cases per target framework, not observed execution results. The project
targets `net10.0` and `net11.0`; use a stable .NET 11 SDK and the selected
runtime. There are no MemberData providers or untagged test classes.

## Trait Categories

| Trait | Applied to | Prerequisites |
| --- | --- | --- |
| `Category=Generation` | `YamlPipelineGeneratorTests` | Offline; synthetic definitions and task catalogues |
| `Category=Serialization` | `PipelineSerializationTests`, `TaskCatalogSerializationTests` | Offline; in-memory models and JSON |
| `Category=Progress` | `ProgressReporterTests` | Offline; in-memory console output |
| `Category=PreviewDiagnostics` | `PreviewAssertionsTests` | Offline; synthetic preview responses |
| `Category=Integration`, `Category=Live` | `ApiServiceTests`, `PipelineValidationTests`, `FixtureConversionTests` | Live opt-in and credentials plus organization/project and enabled validation pipeline where needed |

## Skipped Tests

The following are conditional skip guards, not permanently skipped tests. Counts are methods that
can report each reason; guards overlap, so do not sum them as an execution result.

| Reason | Methods | Required configuration |
| --- | --- | --- |
| Live execution not explicitly enabled | 12 | `YAMLIZR_RUN_LIVE_TESTS=true`, checked before loading connection settings |
| No Azure DevOps token configured | 1 | `PAT` for task-catalogue retrieval |
| No organisation configured | 1 | `OrganisationUri` after the token guard passes |
| No validation pipeline configured | 10 | All of `PAT`, `OrganisationUri`, `Project`, `ValidationPipelineId`, despite the shorter message |
| No fixture organisation configured | 1 | All four fields above, plus accessible fixture definitions to make the test useful |

[`TestBase`](Tests/Integration/TestBase.cs) uses the shared Tests-environment loader: required
`appsettings.json`, optional `appsettings.Tests.json`, optional `appsettings.Local.json`,
`appsettings.Local.Tests.json` and `appsettings.Tests.Local.json`, then User Secrets and environment
variables. The Tests file may be absent when other providers supply the values. It binds
[`AzureDevOpsOptions`](../CasCap.Api.AzureDevOps/Models/AzureDevOpsOptions.cs).
[`PipelineValidationTests`](Tests/Integration/PipelineValidationTests.cs) and
[`FixtureConversionTests`](Tests/Integration/FixtureConversionTests.cs) each require all four connection
fields; supplying a token alone is not sufficient. All live cases also require `YAMLIZR_RUN_LIVE_TESTS=true`.

Integration tests are read-only. They never create, update or delete a definition, task group or
variable group, and a preview run parses YAML without queueing anything.

## Validating Generated YAML

`FixtureConversionTests` retrieves classic definitions whose names start with `yamlizr.test.`,
converts them with task groups inlined and submits non-null results to the preview endpoint.
It asserts at least one conversion and no preview rejections; a null conversion is skipped within
the loop, so it does not prove every matching definition converted. Preview acceptance proves parsing,
not semantic equivalence, runtime success or preservation of approvals and gates.

Deployment-job previews require the referenced environments to exist and be authorized for the
validation pipeline. The default release fixture uses `TST` and `PRD`; the synthetic deployment
test uses `PRD`. A preview never creates a missing environment, so create both once and allow the
validation pipeline to use them. A missing or unauthorized environment causes preview rejection.

The fixtures are provisioned by
[New-FixtureDefinitions.ps1](../../.scripts/New-FixtureDefinitions.ps1)
([script guide](../../.scripts/README.md)),
which also creates the `yamlizr.test.validation` pipeline the preview endpoint parses against.

Task groups are inlined for validation, because a relative `template:` reference resolves against the
target pipeline's repository rather than the submitted document.

## Running

Run from the repository root. These commands are examples, not a record of tests executed.
Release configuration uses packages instead of requiring sibling shared-library checkouts.
The .NET 11 SDK's MTP runner supports these trait options without a `--` separator.

```bash
# credential-free only, one target framework
dotnet test --project src/CasCap.Api.AzureDevOps.Tests/CasCap.Api.AzureDevOps.Tests.csproj --configuration Release --framework net10.0 --filter-not-trait Category=Live

# all source-declared cases; live tests skip without explicit opt-in
dotnet test --project src/CasCap.Api.AzureDevOps.Tests/CasCap.Api.AzureDevOps.Tests.csproj --configuration Release --framework net10.0
```

For a deliberately authorized live run, configure all four fields via User Secrets with
`--project src/CasCap.Api.AzureDevOps.Tests` or secret-backed `CasCap__AzureDevOpsOptions__*`
environment variables. Use an existing enabled YAML validation pipeline and the default fixture
prefix; do not publish its resolved ID or project details. The test harness reads only the regular
options configuration, not the CLI's `SYSTEM_*` fallback variables. Select live tests with
`--filter-trait Category=Live` and set `YAMLIZR_RUN_LIVE_TESTS=true`.

The GitHub Actions `ci` workflow also offers a `run-live-tests` dispatch input. It runs the
read-only live suite using repository secrets and variables in Release configuration; automatic
CI continues to exclude live tests. The job fails if a required connection setting is absent.

The tests do not deliberately print fixture names, generated YAML or server messages. Treat
unexpected exception output as potentially sensitive. No test provisions the fixture project on
your behalf.

### Inside the Container Build

The Release `Dockerfile` has an optional `test` stage that runs the credential-free tests in the .NET
SDK image, with no local SDK needed. It is not part of the default image target:

```bash
docker buildx build --target test --progress=plain .
```

It runs on the build machine's native platform, for `net11.0` only because the SDK image ships only
the .NET 11 runtime, with `Category=Integration` filtered out and networking disabled. A failing test
fails the build.

The token needs only read access, plus Build (read and execute) for the preview endpoint. It never
writes to the organisation.

## Further Reading

- [Generator API and limits](../CasCap.Api.AzureDevOps/README.md)
- [Fixture provisioning and editor validation](../../.scripts/README.md)
