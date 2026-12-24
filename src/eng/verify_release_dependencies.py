"""Qualify the freshly packed v1 SDK, restored graph and independent net10.0 consumer."""

import argparse
import base64
import gzip
import hashlib
import json
import os
import subprocess
import tempfile
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from datetime import datetime, timezone
from pathlib import Path

import build_schema_packages as build
from build_schema_packages import IDS, PROJECTS, digest, require

SDK = Path(__file__).resolve().parents[1]
WORKFLOW = "RequestProcessing.Core.Workflow"
YAML = "96eaebf79675b8a13e6c4add85e1fa1e327adae950aceedcc008fd46d70d33cf"
ORIGINAL = {local: local.removeprefix(build.PREFIX) for local in IDS.values()}
PINS = {IDS[name]: project[2] for name, project in PROJECTS.items()}
# Reviewed independent net10.0 assemblies, built with SDK 11.0.101. Requalify on compiler changes.
LIBRARIES = {
    "Json.More": "9b3f6e2849586b3f94f110275adbe40aa424f3457643ae3fdafc084993fe6336",
    "JsonPointer.Net": "2e91b7ca3774434983930cc7a49c419534a813cccb3dfbf2951e7a8bd7e21bcc",
    "JsonSchema.Net": "d4a14f31689d3e42588cce2588ed57c0638adb3c15094df7c5f28d01de9cdfc1",
}
SCHEMA_NOTICE = "licenses/json-everything/LICENSE"
GUARD = f"buildTransitive/{WORKFLOW}.targets"
COMPILE = f"ref/net10.0/{WORKFLOW}.dll"
RUNTIME = {f"lib/net10.0/{name}.dll" for name in LIBRARIES}
BUNDLE_FILES = {SCHEMA_NOTICE, GUARD, COMPILE, COMPILE[:-3] + "xml", *RUNTIME}
RUNTIME_DEPENDENCIES = {"Humanizer.Core": "3.0.10", "YamlDotNet": "18.1.2"}
PROVIDER_LICENSES = {
    "Microsoft.Identity.Client.NativeInterop": "0fe665c2ada5962fd01190ab5b2947b9a9d2c625a9f8225577441eb3256e14e3",
    "Microsoft.Data.SqlClient.SNI.runtime": "9335e8bad875dd7be4eebd55d2335eb6433d1cea61aadb3817af7807bef8932a",
}
WORKFLOW_CORE = {"WorkflowCore", "WorkflowCore.Persistence.EntityFramework", "WorkflowCore.Persistence.SqlServer"}


def read(path):
    return json.loads(path.read_bytes().decode("utf-8-sig"))


def metadata(package):
    names = package.namelist()
    require(len(names) == len(set(n.casefold() for n in names)), "Duplicate package member")
    manifest, = (name for name in names if name.endswith(".nuspec"))
    return ET.fromstring(package.read(manifest)).find("{*}metadata")


def dependencies(meta):
    items = meta.findall(".//{*}dependency")
    result = {item.get("id"): item.get("version") for item in items}
    require(len(items) == len(result), "Duplicate package dependency")
    return result


def verify_bundle(archive):
    """Verify packaged bytes before accepting either a local build or a transferred artifact."""
    names = set(archive.namelist())
    require(BUNDLE_FILES <= names, "Incomplete Workflow runtime or notice")
    require(dependencies(metadata(archive)) == RUNTIME_DEPENDENCIES, "Unexpected Workflow dependencies")
    require({n for n in names if n.lower().endswith(".dll")} == {*RUNTIME, COMPILE, f"lib/net10.0/{WORKFLOW}.dll"},
            "Unexpected Workflow DLL")
    for name, checksum in LIBRARIES.items():
        require(digest(archive.read(f"lib/net10.0/{name}.dll")) == checksum,
                f"Unreviewed bundled implementation or resources for {name}")
    require(digest(archive.read(SCHEMA_NOTICE)) == build.LICENSE, "Missing or altered upstream MIT notice")
    guard = SDK / "Core/Workflow/src" / WORKFLOW / Path(GUARD).name
    require(archive.read(GUARD) == guard.read_bytes(), "Changed Workflow compatibility check")
    require(archive.read(COMPILE) and
            archive.read(f"ref/net10.0/{WORKFLOW}.xml") == archive.read(f"lib/net10.0/{WORKFLOW}.xml"),
            "Invalid Workflow reference assembly or documentation")


def release_marker(path):
    """Check the compiled marker directly, even when a new nuspec was packed with --no-build."""
    command = """
$ErrorActionPreference = 'Stop'
$archive = [IO.Compression.ZipFile]::OpenRead($env:WORKFLOW_PACKAGE)
try {
    $stream = [IO.MemoryStream]::new()
    $archive.GetEntry('lib/net10.0/RequestProcessing.Core.Workflow.dll').Open().CopyTo($stream)
    $assembly = [Reflection.Assembly]::Load($stream.ToArray())
    foreach ($attribute in $assembly.GetCustomAttributesData()) {
        if ($attribute.AttributeType.Name -eq 'AssemblyMetadataAttribute' -and
            $attribute.ConstructorArguments[0].Value -eq 'WorkflowSourceBuiltSchema') {
            $attribute.ConstructorArguments[1].Value
        }
    }
} finally {
    $archive.Dispose()
}
"""
    marker = subprocess.check_output(["pwsh", "-NoProfile", "-NonInteractive", "-Command", command],
                                     env=dict(os.environ, WORKFLOW_PACKAGE=str(path.resolve())), text=True, timeout=30)
    require(marker.strip().lower() == "true", "Packaged WorkflowSourceBuiltSchema marker must be true")


def schema_hashes(folder):
    proof = read(folder / "provenance.json")
    require(proof["source"] == build.TREES and proof["builder"] == digest(Path(build.__file__).read_bytes())
            and proof["license"] == build.LICENSE and proof["humanizer"] == build.HUMANIZER, "Wrong schema proof")
    hashes = {}
    edges = {
        IDS["Json.More"]: {},
        IDS["JsonPointer.Net"]: {IDS["Json.More"]: "[3.1.1]", "Humanizer.Core": "[3.0.10]"},
        IDS["JsonSchema.Net"]: {IDS["JsonPointer.Net"]: "[7.1.1]"},
    }
    for assembly, key in IDS.items():
        first = proof["packages"][key]
        again = proof["repeat"][key]
        require(first["library"] == LIBRARIES[assembly], f"Review assembly and resources for {key}")
        for attempt, pin in [("first", first), ("repeat", again)]:
            path = folder / attempt / "packages" / f"{key}.{PINS[key]}.nupkg"
            require(pin["version"] == PINS[key] and digest(path.read_bytes()) == pin["archive"], f"Changed {key}")
            with zipfile.ZipFile(path) as package:
                meta = metadata(package)
                require(set(package.namelist()) == {
                    "_rels/.rels", f"{key}.nuspec", "LICENSE", "[Content_Types].xml",
                    "package/services/metadata/core-properties/nuget.psmdcp",
                    f"lib/net10.0/{assembly}.dll", f"lib/net10.0/{assembly}.xml",
                }, f"Unexpected contents of {key}")
                revision = build.SCHEMA if assembly == "JsonSchema.Net" else build.SUPPORT
                require(meta.find("{*}repository").get("commit") == revision and dependencies(meta) == edges[key]
                        and meta.findtext("{*}id") == key and meta.findtext("{*}version") == PINS[key]
                        and meta.findtext("{*}authors") == "Greg Dennis" and meta.findtext("{*}license") == "MIT"
                        and digest(package.read("LICENSE")) == build.LICENSE, f"Unreviewed schema package {key}")
                for field, ext in (("library", "dll"), ("xml", "xml")):
                    actual = digest(package.read(f"lib/net10.0/{assembly}.{ext}"))
                    require(actual == pin[field] == first[field], f"Unmatched {key} {field}")
        hashes[key] = first["archive"]
    return hashes


def notice(meta, package, name, version):
    if name in PROVIDER_LICENSES:
        license_file = meta.findtext("{*}license")
        require(digest(package.read(license_file)) == PROVIDER_LICENSES[name], f"Review new provider terms: {name}")
        return "Provider prerequisite. Retain vendor terms separately.", PROVIDER_LICENSES[name]
    if name in WORKFLOW_CORE:
        revision = meta.find("{*}repository").get("commit")
        require(version == "3.23.0" and revision == "ef1f296a51db225c44caca2848b384ceba69095e", "Review Workflow Core terms")
        return "MIT", f"https://github.com/danielgerlag/workflow-core/blob/{revision}/LICENSE.md"
    license_url = meta.findtext("{*}licenseUrl")
    if name in {"Microsoft.Extensions.FileProviders.Abstractions", "Microsoft.Extensions.Hosting.Abstractions",
                "Microsoft.Extensions.ObjectPool"}:
        if version == "2.2.0" and license_url == "https://raw.githubusercontent.com/aspnet/AspNetCore/2.0.0/LICENSE.txt":
            return "Apache-2.0", license_url
    license_id = meta.findtext("{*}license")
    require(license_id in ("MIT", "Apache-2.0", "Apache-2.0 OR MPL-2.0", "BSD-3-Clause"), f"Review terms: {name}")
    return license_id, None


def inspect_package(asset, info, cache, pinned, inventory):
    name, version = asset.split("/")
    require(name not in ORIGINAL.values(), f"Official schema package present: {asset}")
    key = asset.lower()
    require(info["path"] == key, f"Unexpected package directory: {asset}")
    folder = cache / key
    archive = folder / (key.replace("/", ".") + ".nupkg")
    raw = archive.read_bytes()
    checksum = digest(raw)
    if name in pinned:
        require(checksum == pinned[name], f"Unverified build of {asset}")
    require(base64.b64encode(hashlib.sha512(raw).digest()).decode() ==
            Path(str(archive) + ".sha512").read_text(encoding="utf-8-sig").strip()
            and info["sha512"] == read(folder / ".nupkg.metadata")["contentHash"], f"Cache mismatch: {asset}")
    with zipfile.ZipFile(archive) as package:
        meta = metadata(package)
        require(meta.findtext("{*}id").lower() == name.lower() and meta.findtext("{*}version") == version,
                f"Incorrect manifest for {asset}")
        terms, evidence = (("SDK", None) if name.startswith("RequestProcessing.Core.") else
                           notice(meta, package, name, version))
        row = {"sha256": checksum, "terms": terms, "notice": evidence}
        require(inventory.setdefault(asset, row) == row, f"Different archives for {asset}")


def inspect_graph(project, pinned, inventory, seen, manifest=None, owner=None):
    data = read(project.parent / "obj/project.assets.json")
    restore = data["project"]["restore"]
    require(Path(restore["projectPath"]).resolve() == project.resolve(), "Wrong restore")
    cache = Path(restore["packagesPath"])
    if owner:
        require(cache.resolve() == project.parents[1] / "cache", f"Shared global cache in {owner}")
    target = data["targets"]["net10.0"]
    versions = {key.split("/")[0]: key.split("/")[1] for key in target}
    direct = data["project"]["frameworks"]["net10.0"].get("dependencies", {})
    consumer_dlls = set()
    if manifest:
        references = restore["frameworks"]["net10.0"].get("projectReferences", {})
        expected = {Path(path).stem: manifest["version"] for path in references}
        for name, ref in direct.items():
            if ref.get("suppressParent") != "All":
                expected[name] = f"[{versions[name]}]" if name in PINS else versions[name]
        require(manifest["dependencies"] == expected, f"Package differs from build: {project.stem}")
    else:
        require((owner or WORKFLOW) in versions and all(item["type"] == "package" for item in target.values()),
                "Consumer must use the expected SDK via NuGet only")
    if manifest and project.stem == WORKFLOW:
        for name, version in PINS.items():
            require(versions.get(name) == version and direct[name].get("suppressParent") == "All",
                    f"Expected private build input {name} {version}")
    else:
        require(not set(versions).intersection(PINS), "Private schema packages leaked into consumer graph")
    if WORKFLOW in versions or project.stem == WORKFLOW:
        require(all(versions.get(k) == v for k, v in RUNTIME_DEPENDENCIES.items()),
                "Review resolved YAML and Humanizer dependencies")
    if not manifest and WORKFLOW in versions:
        workflow = target[WORKFLOW + "/" + versions[WORKFLOW]]
        require(set(workflow["compile"]) == {COMPILE} and
                set(workflow["runtime"]) == {*RUNTIME, f"lib/net10.0/{WORKFLOW}.dll"} and
                GUARD in workflow.get("build", {}), "Wrong Workflow reference, runtime or guard")
    for key, item in target.items():
        if item["type"] != "package":
            continue
        info = data["libraries"][key]
        mark = (cache, key, info["sha512"])
        if mark not in seen:
            inspect_package(key, info, cache, pinned, inventory)
            seen.add(mark)
        if manifest is None and owner is None:
            with zipfile.ZipFile(cache / info["path"] / (key.lower().replace("/", ".") + ".nupkg")) as package:
                for lib in item.get("runtime", {}):
                    if lib.endswith(".dll"):
                        actual = project.parent / "bin/Release/net10.0" / Path(lib).name
                        require(actual.read_bytes() == package.read(lib), f"Wrong consumer output: {lib}")
                        consumer_dlls.add(actual.stem)
    if manifest is None and owner is None:
        require({*LIBRARIES, "YamlDotNet", "Humanizer", WORKFLOW} <= consumer_dlls,
                "Missing DLLs in independent consumer")
        return {"direct": sorted(direct), "resolved": sorted(target), "verifiedOutputs": sorted(consumer_dlls)}
    private = [name for name, ref in direct.items() if ref.get("suppressParent") == "All"]
    return {"direct": sorted(direct), "private": sorted(private), "resolved": sorted(target)}


def runtime_graphs(root, packages, feeds, pinned, inventory, seen):
    """Resolve each shipping nupkg in its own project. Share only the new, private restore cache."""
    root.mkdir()
    solution = ET.Element("Solution")
    for name, item in packages.items():
        probe = root / name / f"{name}.Check.csproj"
        probe.parent.mkdir()
        ET.SubElement(solution, "Project", Path=probe.relative_to(root).as_posix())
        probe.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageReference Include="{name}" Version="[{item['version']}]" /></ItemGroup>
</Project>
""", encoding="utf-8")
    ET.ElementTree(solution).write(root / "Consumer.slnx")
    sources = [part for path in feeds for part in ("--source", str(path.resolve()))]
    subprocess.run(["dotnet", "restore", "Consumer.slnx", "--packages", str(root / "cache"),
                    "--no-http-cache", "-warnaserror", "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false",
                    *sources], cwd=root, check=True, timeout=300)
    subprocess.run(["dotnet", "build", "Consumer.slnx", "-c", "Release", "--no-restore",
                    "-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false"],
                   cwd=root, check=True, timeout=300)
    return {name: inspect_graph(root / name / f"{name}.Check.csproj", pinned, inventory, seen, owner=name)
            for name in sorted(packages)}


def mixed_host(root, packages, version, feed):
    """Require a real competing NuGet graph to fail at the Workflow build guard."""
    root.mkdir()
    if not feed.startswith("https://"):
        require(Path(feed).is_dir(), "Expected a local compatibility feed or HTTPS URL")
        feed = str(Path(feed).resolve())
    config = ET.Element("configuration")
    sources = ET.SubElement(config, "packageSources")
    ET.SubElement(sources, "clear")
    mapping = ET.SubElement(config, "packageSourceMapping")
    for key, location, pattern in [("candidate", str(packages.resolve()), WORKFLOW), ("dependencies", feed, "*")]:
        ET.SubElement(sources, "add", key=key, value=location)
        ET.SubElement(ET.SubElement(mapping, "packageSource", key=key), "package", pattern=pattern)
    ET.SubElement(ET.SubElement(config, "fallbackPackageFolders"), "clear")
    ET.ElementTree(config).write(root / "NuGet.Config", encoding="utf-8")
    upstream = {ORIGINAL[key]: value for key, value in PINS.items()}
    project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    settings = ET.SubElement(project, "PropertyGroup")
    ET.SubElement(settings, "TargetFramework").text = "net10.0"
    ET.SubElement(settings, "OutputType").text = "Exe"
    references = ET.SubElement(project, "ItemGroup")
    for name, pin in [(WORKFLOW, version), ("JsonSchema.Net", upstream["JsonSchema.Net"])]:
        ET.SubElement(references, "PackageReference", Include=name, Version=f"[{pin}]")
    ET.ElementTree(project).write(root / "Mixed.csproj", encoding="utf-8")
    (root / "Program.cs").write_text(
        "System.Console.WriteLine(typeof(RequestProcessing.Core.Workflow.Definitions.WorkflowCompiler));\n"
        "System.Console.WriteLine(typeof(Json.Schema.JsonSchema));\n", encoding="utf-8")
    props = ["-p:ImportDirectoryBuildProps=false", "-p:ImportDirectoryBuildTargets=false"]
    subprocess.run(["dotnet", "restore", "Mixed.csproj", "--configfile", "NuGet.Config", "--no-http-cache",
                    "--packages", str(root / "cache"), *props], cwd=root, check=True, timeout=180)
    target = read(root / "obj/project.assets.json")["targets"]["net10.0"]
    require(all(f"{name}/{pin}" in target for name, pin in upstream.items()) and
            GUARD in target[f"{WORKFLOW}/{version}"].get("build", {}), "Incomplete mixed-host probe")
    result = subprocess.run(["dotnet", "build", "Mixed.csproj", "-c", "Release", "--no-restore", *props],
                            cwd=root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=120,
                            env=dict(os.environ, DOTNET_CLI_UI_LANGUAGE="en-US"))
    errors = [line for line in result.stdout.splitlines() if ": error " in line]
    require(result.returncode and errors and all("error RPS1001:" in line and Path(GUARD).name in line
                                                for line in errors), "Expected RPS1001 from Workflow: " + result.stdout)
    print("Verified RPS1001 rejects competing upstream schema references.")
    return {"upstream": upstream, "result": "rejected", "code": "RPS1001"}


def advisories(inventory):
    """Download only public lists. Match renamed packages under their original IDs with NuGet's range parser."""
    def fetch(url):
        require(url.startswith(("https://api.nuget.org/v3/vulnerabilities/", "https://api.nuget.org/v3-vulnerabilities/")),
                "Unexpected advisory location")
        with urllib.request.urlopen(url, timeout=60) as response:
            blob = response.read()
        return json.loads(gzip.decompress(blob) if blob[:2] == b"\x1f\x8b" else blob)

    index = fetch("https://api.nuget.org/v3/vulnerabilities/index.json")
    require(index and any(row["@name"] == "base" for row in index), "Missing NuGet vulnerability feed")
    checks = []
    for page in index:
        entries = fetch(page["@id"])
        require(isinstance(entries, dict) and (page["@name"] != "base" or entries), "Empty advisory data")
        for key in inventory:
            name, version = key.split("/")
            for item in entries.get(ORIGINAL.get(name, name).lower(), []):
                checks.append([name, version, item["versions"], item["url"]])
    require(any(row[0] == "YamlDotNet" and row[3].endswith("GHSA-r5w3-c3gf-w53h") for row in checks),
            "Feed missing reviewed YAML advisory")
    version = subprocess.check_output(["dotnet", "--version"], text=True).strip()
    sdk_root, = (line.split("[", 1)[1].rstrip("]") for line in
                 subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines()
                 if line.startswith(version + " ["))
    library = Path(sdk_root) / version / "NuGet.Versioning.dll"
    command = """
$ErrorActionPreference = 'Stop'
Add-Type -LiteralPath $env:VERSIONING_LIBRARY
foreach ($row in ([Console]::In.ReadToEnd() | ConvertFrom-Json -NoEnumerate)) {
    if ([NuGet.Versioning.VersionRange]::Parse($row[2]).Satisfies([NuGet.Versioning.NuGetVersion]::Parse($row[1]))) {
        throw "Review dependency advisory $($row[0]) $($row[1]) $($row[3])"
    }
}
"""
    subprocess.run(["pwsh", "-NoProfile", "-NonInteractive", "-Command", command], input=json.dumps(checks),
                   text=True, env=dict(os.environ, VERSIONING_LIBRARY=str(library)), check=True, timeout=60)
    return {"checkedUtc": datetime.now(timezone.utc).isoformat(), "pages": index, "checkedRanges": len(checks)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("schema", type=Path, help="Trusted output of build_schema_packages.py")
    parser.add_argument("packages", type=Path, help="New directory containing the nine release SDK packages")
    parser.add_argument("consumer", type=Path, help="Clean independent Release consumer .csproj")
    parser.add_argument("report", type=Path, help="New JSON evidence file outside Git")
    parser.add_argument("--compatibility-feed", default="https://api.nuget.org/v3/index.json",
                        help="NuGet HTTPS URL or local directory with the original schema packages for the negative probe")
    args = parser.parse_args()
    require(not args.report.resolve().is_relative_to(SDK.parent), "Retain evidence outside Git")
    pinned = schema_hashes(args.schema)
    pinned.update({"Humanizer.Core": build.HUMANIZER, "YamlDotNet": YAML})
    projects = {p.stem: p for p in SDK.glob("Core/*/src/*/*.csproj")}
    packages = {}
    for path in args.packages.glob("*.nupkg"):
        with zipfile.ZipFile(path) as archive:
            meta = metadata(archive)
            name = meta.findtext("{*}id")
            require(name in projects and name not in packages, "Unexpected SDK package")
            lib = name + ".dll"
            runtime = archive.read("lib/net10.0/" + lib)
            require(runtime == (projects[name].parent / "bin/Release/net10.0" / lib).read_bytes(),
                    f"Stale SDK binary for {name}")
            refs = dependencies(meta)
            if name == WORKFLOW:
                release_marker(path)
                verify_bundle(archive)
                reference = projects[name].parent / "obj/Release/net10.0/ref" / lib
                require(archive.read(COMPILE) == reference.read_bytes(), "Stale Workflow reference assembly")
            pinned[name] = digest(path.read_bytes())
            packages[name] = {"archive": pinned[name], "version": meta.findtext("{*}version"),
                              "dependencies": refs, "library": digest(runtime)}
    require(set(packages) == set(projects) and len({p["version"] for p in packages.values()}) == 1,
            "Incomplete or mixed SDK release")
    packages[WORKFLOW].update(WorkflowSourceBuiltSchema=True, bundled=LIBRARIES, schemaNotice=build.LICENSE)
    inventory, seen = {}, set()
    graphs = {name: inspect_graph(project, pinned, inventory, seen, packages[name])
              for name, project in sorted(projects.items())}
    consumer = inspect_graph(args.consumer.resolve(), pinned, inventory, seen)
    restored = read(projects[WORKFLOW].parent / "obj/project.assets.json")
    feeds = [args.packages, Path(restored["project"]["restore"]["packagesPath"])]
    with tempfile.TemporaryDirectory(dir=args.report.resolve().parent) as temp:
        runtime = runtime_graphs(Path(temp) / "probes", packages, feeds, pinned, inventory, seen)
        compatibility = mixed_host(Path(temp) / "mixed", args.packages, packages[WORKFLOW]["version"],
                                   args.compatibility_feed)
    shipped = {asset for graph in runtime.values() for asset in graph["resolved"]}
    for key, row in inventory.items():
        row["scope"] = "package" if key in shipped else "build-only"
    audit = advisories(inventory)
    evidence = {"sdk": packages, "build": graphs, "package": runtime, "consumer": consumer,
                "compatibility": compatibility, "inventory": dict(sorted(inventory.items())),
                "schema": read(args.schema / "provenance.json"), "audit": audit}
    with args.report.open("x", encoding="utf-8") as output:
        json.dump(evidence, output, indent=2)
    print(f"Verified {len(packages)} SDK packages, {len(inventory)} package versions and "
          f"{audit['checkedRanges']} advisory ranges, including the independent consumer.")


if __name__ == "__main__":
    main()
