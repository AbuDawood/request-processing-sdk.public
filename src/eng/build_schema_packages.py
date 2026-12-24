"""Build the reviewed net10.0 schema assemblies outside the checkout, twice."""

import argparse
import hashlib
import json
import os
import subprocess
import tarfile
import zipfile
from pathlib import Path, PurePosixPath

SCHEMA = "80d9275053255c705878c3a31468433ee3dd9a43"
SUPPORT = "9eb24816d575e2af45d28185eafa836d91667eb2"
# SHA-256 of the sorted path-to-SHA256 map, independent of tar owner, ordering and time.
TREES = {
    SCHEMA: "a8adf26c538406da35280295bb4bdb98ae56a078b60cfe34047a77728cff0f39",
    SUPPORT: "c415ceeb64c6f62ade0d07dd09230d1296c331d2e48aaebd253462e85b62d3ee",
}
LICENSE = "baebca0309090f4eca1b7a82c836cc91e48b2b92139c2280fb0ff69af922c2ae"
HUMANIZER = "99f95210d8c3a1fd40bfd33d44b18441c97857891e55f1f7a88c72feec49e851"
PREFIX = "RequestProcessing.SourceBuild."
# Assembly name, upstream source directory, root namespace, package version and dependency.
PROJECTS = {
    "Json.More": ("Json.More", "Json.More", "3.1.1", None),
    "JsonPointer.Net": ("JsonPointer", "Json.Pointer", "7.1.1", ("Humanizer.Core", "3.0.10")),
    "JsonSchema.Net": ("JsonSchema", "Json.Schema", "9.7.3", None),
}
IDS = {"Json.More": PREFIX + "Json.More.Net", "JsonPointer.Net": PREFIX + "JsonPointer.Net",
       "JsonSchema.Net": PREFIX + "JsonSchema.Net"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def sources(folder, revision):
    selected = {}
    with tarfile.open(folder / (revision + ".tar.gz"), "r:gz") as archive:
        for item in archive:
            base, _, name = item.name.partition("/")
            if not item.isfile() or not (name.startswith(("src/Json.More/", "src/JsonPointer/",
                                                        "src/JsonSchema/", "Meta-Schemas/"))
                                        or name in ("LICENSE", "json-everything.snk")):
                continue
            require(base == "json-everything-" + revision and name not in selected and item.size < 4_000_000
                    and len(selected) < 214, "Unexpected upstream archive member")
            selected[name] = archive.extractfile(item).read()
    hashes = {name: digest(data) for name, data in selected.items()}
    fingerprint = digest(json.dumps(hashes, sort_keys=True, separators=(",", ":")).encode())
    require(fingerprint == TREES[revision] and hashes["LICENSE"] == LICENSE, "Unreviewed source or license")
    return selected


def project(assembly, previous):
    """Reproduce only the net10 target. Do not import upstream build targets or execute generators."""
    directory, namespace, version, dependency = PROJECTS[assembly]
    references = []
    if previous:
        references.append((IDS[previous], PROJECTS[previous][2]))
    if dependency:
        references.append(dependency)
    items = "".join(f'<PackageReference Include="{name}" Version="[{pin}]" />' for name, pin in references)
    if assembly == "JsonSchema.Net":
        items += """
    <Compile Remove="PropertyDependenciesKeyword.cs;PropertyDependency.cs" />
    <EmbeddedResource Include="../../Meta-Schemas/**/*.json"
        Exclude="../../Meta-Schemas/OpenAPI/**;../../Meta-Schemas/array-ext.json;../../Meta-Schemas/data-2023.json"
        Link="Meta-Schemas/%(RecursiveDir)%(Filename)%(Extension)" />"""
    return f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace>{namespace}</RootNamespace>
    <AssemblyName>{assembly}</AssemblyName>
    <Version>{version}</Version>
    <AssemblyVersion>{version.split('.')[0]}.0.0.0</AssemblyVersion>
    <FileVersion>{version}</FileVersion>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
    <Deterministic>true</Deterministic>
    <DebugType>none</DebugType>
    <SignAssembly>true</SignAssembly>
    <AssemblyOriginatorKeyFile>../../json-everything.snk</AssemblyOriginatorKeyFile>
    <PackageId>{IDS[assembly]}</PackageId>
    <Authors>Greg Dennis</Authors>
    <Description>Independent RequestProcessing build of json-everything {directory} for .NET 10.</Description>
    <RepositoryUrl>https://github.com/json-everything/json-everything</RepositoryUrl>
    <RepositoryCommit>{SCHEMA if assembly == 'JsonSchema.Net' else SUPPORT}</RepositoryCommit>
    <PackageLicenseExpression>MIT</PackageLicenseExpression>
  </PropertyGroup>
  <ItemGroup>
    <None Include="../../LICENSE" Pack="true" PackagePath="/" />
    {items}
  </ItemGroup>
</Project>
"""


def build(root, source, humanizer):
    feed = root / "packages"
    feed.mkdir(parents=True)
    for path, data in source.items():
        if PurePosixPath(path).suffix in (".cs", ".json", ".snk", ".resx") or path == "LICENSE":
            if path.endswith(".resx") and not path.endswith("/Resources.resx"):
                continue
            target = root / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
    (root / "humanizer").mkdir()
    (root / "humanizer" / "humanizer.core.3.0.10.nupkg").write_bytes(humanizer)
    (root / "NuGet.Config").write_text("""<configuration>
  <packageSources><clear/><add key="build" value="packages"/><add key="humanizer" value="humanizer"/></packageSources>
  <fallbackPackageFolders><clear/></fallbackPackageFolders>
</configuration>""", encoding="utf-8")
    environment = dict(os.environ, NUGET_PACKAGES=str(root / "cache"), DOTNET_CLI_HOME=str(root / "home"),
                       DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1")
    result = {}
    previous = None
    for assembly, (directory, _, version, _) in PROJECTS.items():
        path = root / "src" / directory / (directory + ".csproj")
        path.write_text(project(assembly, previous), encoding="utf-8", newline="\n")
        subprocess.run(["dotnet", "pack", str(path), "-c", "Release", "-o", str(feed), "--nologo",
                        "-p:RestoreConfigFile=" + str(root / "NuGet.Config"),
                        "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                        "-p:PathMap=" + str(root) + "=/schema", "-p:BuildInParallel=false"],
                       check=True, cwd=root, env=environment, timeout=240)
        package = feed / f"{IDS[assembly]}.{version}.nupkg"
        with zipfile.ZipFile(package) as archive:
            require(digest(archive.read("LICENSE")) == LICENSE, "Missing upstream notice")
            result[IDS[assembly]] = {
                "version": version, "archive": digest(package.read_bytes()),
                "library": digest(archive.read(f"lib/net10.0/{assembly}.dll")),
                "xml": digest(archive.read(f"lib/net10.0/{assembly}.xml")),
            }
        previous = assembly
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("inputs", type=Path, help="Two pinned source archives and Humanizer.Core 3.0.10")
    parser.add_argument("output", type=Path, help="New private directory outside the checkout")
    args = parser.parse_args()
    root = args.output.resolve()
    require(not root.is_relative_to(Path(__file__).resolve().parents[2]) and not root.exists(),
            "Use a fresh external directory")
    source = sources(args.inputs, SCHEMA)
    earlier = sources(args.inputs, SUPPORT)
    require({k: v for k, v in source.items() if not k.startswith("src/JsonSchema/")} ==
            {k: v for k, v in earlier.items() if not k.startswith("src/JsonSchema/")}, "Support source differs")
    humanizer = (args.inputs / "humanizer.core.3.0.10.nupkg").read_bytes()
    require(digest(humanizer) == HUMANIZER, "Unreviewed Humanizer.Core")
    one, two = (build(root / name, source, humanizer) for name in ("first", "repeat"))
    for package in one:
        require(all(one[package][key] == two[package][key] for key in ("library", "xml")),
                f"Non-repeatable assembly or XML: {package}")
    evidence = {"source": TREES, "license": LICENSE, "humanizer": HUMANIZER,
                "sdk": subprocess.check_output(["dotnet", "--version"], text=True).strip(),
                "builder": digest(Path(__file__).read_bytes()), "packages": one, "repeat": two}
    (root / "provenance.json").write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")
    print("Verified matched source trees, notices and two independent sets of assemblies and XML", root)


if __name__ == "__main__":
    main()
