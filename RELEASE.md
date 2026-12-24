# Building and releasing the SDK

Install Git, Python 3.11 or later, PowerShell 7, .NET SDK 11.0.101 and the .NET 10 and ASP.NET Core shared runtimes. In a clean clone run the following PowerShell commands. Use a fresh output path outside the repository.

```powershell
$out = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
python -B eng/release.py candidate $out --version 1.0.0-rc.1
```

This builds and tests the solution, packs the nine libraries, compiles JSON and YAML definitions from a consumer and checks each package in a separate project. Keep `artifact/manifest.json` beside `artifact/packages`. The manifest identifies the commit, version, SHA-256 digests and dependencies. The candidate command has no publishing step.

## Workflow dependencies

The packager checks the source trees, builds Json.More.Net 3.1.1, JsonPointer.Net 7.1.1 and JsonSchema.Net 9.7.3 twice and compares the .NET 10 library hashes. Only Workflow carries those runtime libraries and their [MIT notice](https://github.com/json-everything/json-everything). Keep the included `licenses/json-everything/LICENSE` when redistributing. Consumers restore Humanizer.Core 3.0.10 and YamlDotNet 18.1.2 normally. Use PackageReference and keep the transitive build check enabled. A host also loading the upstream schema libraries must resolve the conflict before using this package. The release test expects that host to fail with RPS1001.

## Maintainer release procedure

1. Protect main and stable version tags against unauthorized changes and deletion. Restrict the `nuget-production` environment to protected release tags with a required owner review and no administrative bypass. Keep the publisher disabled until the owner authorizes production.
2. On the approved NuGet account configure [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) for GitHub owner `AbuDawood`, repository `request-processing-sdk.public`, workflow `nuget-release.yml` and environment `nuget-production`. Set the repository variable `NUGET_USER` to that account. No persistent upload key is needed.
3. Review the successful main build, third-party notices, advisories, package IDs and version availability. With release approval set `NUGET_APPROVED_RELEASE` to the exact stable tag and public main commit joined by @, for example `v1.2.3@<40 lowercase hex digits>`. Create that protected tag at the same main tip. Keep main fixed until the run finishes.
4. Check the [workflow](.github/workflows/nuget-release.yml) artifact, digest and approval before permitting the environment job. It rechecks live refs, manifest, repository, package hashes, dependencies and contents before exchanging the identity token. Pull requests and ordinary pushes run read-only qualification.
5. Clear the approval variable after the run. Confirm all nine exact versions have indexed and verify a fresh restore, build and smoke test with only NuGet.org configured. Archive the run ID, manifest and observed registry results. Enable dependent examples only after this succeeds.

On a failed or uncertain push, stop. Compare every submitted ID and version with the retained manifest and downloaded package entries. Repository signatures may change the outer archive. Do not skip duplicates, reuse a version, move a tag or retry blindly. If any submission succeeded or the state is uncertain, reconcile it with the registry before authorizing a fresh version for the full set.
