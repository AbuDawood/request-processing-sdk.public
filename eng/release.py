"""Build, qualify and independently verify the nine SDK packages from this repository."""
import argparse
import json
import os
import re
import subprocess
import sys
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ENG = ROOT / "src/eng"
sys.path.insert(0, str(ENG))
import build_schema_packages as schema
import verify_release_dependencies as verifier
from build_schema_packages import digest, require

REPO = "AbuDawood/request-processing-sdk.public"
URL = "https://github.com/" + REPO
INDEX = "https://api.nuget.org/v3/index.json"
FLAT = "https://api.nuget.org/v3-flatcontainer/"
SDK = "11.0.101"
AUTHOR = "RequestProcessing SDK"
PREFIX = "RequestProcessing.Core."
# In dependency order. Tests and the archive check guard this inventory.
DESCRIPTIONS = {
    PREFIX + "Messaging": "Provider-independent contracts for durable messages and transactional outboxes.",
    PREFIX + "RemoteCapability": "Declare and call versioned remote services across miniapps.",
    PREFIX + "Workflow": "Compile JSON and YAML workflow definitions and execute versioned workflows.",
    PREFIX + "Workflow.Triggers": "Connect durable application messages to workflow triggers.",
    PREFIX + "Messaging.Wolverine": "Deliver durable messages with Wolverine using SQL Server and RabbitMQ.",
    PREFIX + "Workflow.SqlServer": "Persist workflow definitions and runtime state in SQL Server.",
    PREFIX + "Workflow.WorkflowCoreAdapter": "Run workflow plans with Workflow Core and its SQL Server provider.",
    PREFIX + "Workflow.SqlServer.Wolverine": "Coordinate SQL Server workflow commands with a Wolverine outbox.",
    PREFIX + "RemoteCapability.Workflow": "Connect versioned remote services to workflow operations and triggers.",
}
NUMBER = r"(?:0|[1-9][0-9]{0,8})"
VERSION = rf"{NUMBER}\.{NUMBER}\.{NUMBER}"
DRAFT = rf"{VERSION}-(?:ci|rc)\.{NUMBER}(?:\.{NUMBER})?"

COPYRIGHT = "Copyright (c) 2026 Oussama Atoui"
LICENSE_SHA256 = "9209683e739de5268beac5eca8f9a867b91dd3265d2703d1716ee573fa2c89d3"


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()


def download(url):
    with urllib.request.urlopen(url, timeout=90) as response:
        return response.read()


def inputs(folder):
    folder.mkdir()
    for revision in schema.TREES:
        url = "https://codeload.github.com/json-everything/json-everything/tar.gz/" + revision
        (folder / (revision + ".tar.gz")).write_bytes(download(url))
    for name, version, expected in [("humanizer.core", "3.0.10", schema.HUMANIZER),
                                    ("yamldotnet", "18.1.2", verifier.YAML)]:
        filename = f"{name}.{version}.nupkg"
        data = download(f"{FLAT}{name}/{version}/{filename}")
        require(digest(data) == expected, f"Unreviewed upstream package {name}")
        (folder / filename).write_bytes(data)


def inventory(folder, version, sha, *, url=URL, inspect=None):
    expected = {f"{name}.{version}.nupkg" for name in DESCRIPTIONS}
    require(not folder.is_symlink() and {p.name for p in folder.iterdir()} == expected,
            "Expected the exact nine SDK packages")
    packages = {}
    for name, description in DESCRIPTIONS.items():
        path = folder / f"{name}.{version}.nupkg"
        require(path.is_file() and not path.is_symlink(), f"Invalid archive path for {name}")
        with zipfile.ZipFile(path) as archive:
            if inspect:
                inspect(archive, name)
            require(len(archive.namelist()) == len(set(archive.namelist())), "Duplicate package entry")
            meta = verifier.metadata(archive)
            for field, value in (("id", name), ("version", version), ("authors", AUTHOR),
                                 ("description", description), ("copyright", COPYRIGHT), ("license", "MIT")):
                require(meta.findtext("{*}" + field) == value, f"Wrong {field} for {name}")
            require(meta.find("{*}license").get("type") == "expression"
                    and "LICENSE" in archive.namelist()
                    and digest(archive.read("LICENSE").replace(b"\r\n", b"\n")) == LICENSE_SHA256,
                    f"Wrong MIT notice for {name}")
            repo = meta.find("{*}repository")
            require(repo is not None and repo.get("commit") == sha and repo.get("url") == url and repo.get("type") == "git",
                    f"Wrong repository provenance for {name}")
            lib = "lib/net10.0/" + name
            files = {"LICENSE", "_rels/.rels", "[Content_Types].xml", name + ".nuspec",
                     "package/services/metadata/core-properties/nuget.psmdcp", lib + ".dll", lib + ".xml"}
            if name == PREFIX + "Workflow.SqlServer":
                files.add(lib + ".runtimeconfig.json")
            readme = meta.findtext("{*}readme")
            require(readme in ("README.md", "command-receipts.md") and readme in archive.namelist()
                    and archive.read(readme).strip(), f"Missing package readme for {name}")
            files.add(readme)
            if name == verifier.WORKFLOW:
                files.update(verifier.BUNDLE_FILES)
                verifier.verify_bundle(archive)
            require(set(archive.namelist()) == files and archive.testzip() is None,
                    f"Unexpected contents of {name}")
            refs = verifier.dependencies(meta)
            for key, pin in refs.items():
                require(not key.lower().startswith("requestprocessing.sourcebuild.")
                        and key.lower() not in {n.lower() for n in verifier.ORIGINAL.values()},
                        "Unexpected schema dependency")
                if key.startswith(PREFIX):
                    require(key in packages and pin == version, f"Wrong SDK dependency or order: {key}")
            packages[name] = {"sha256": digest(path.read_bytes()), "dependencies": refs}
    return {"version": version, "commit": sha, "packages": packages}


def build(run, version, sha, feed, *, url=URL, inspect=None, license_file=ROOT / "LICENSE"):
    require(re.fullmatch(DRAFT, version) or re.fullmatch(VERSION, version), "Invalid package version")
    require(not run.is_relative_to(ROOT) and not run.exists(), "Use a fresh directory outside Git")
    require(git("rev-parse", "HEAD") == sha and not git("status", "--porcelain"), "Expected clean checkout")
    require(subprocess.check_output(["dotnet", "--version"], text=True).strip() == SDK, "Check .NET SDK pin")
    projects = {p.stem: p for p in (ROOT / "src/Core").glob("*/src/*/*.csproj")}
    require(projects.keys() == DESCRIPTIONS.keys(), "Review shipping project inventory")
    run.mkdir(mode=0o700)
    env = dict(os.environ, DOTNET_CLI_HOME=str(run / "home"), NUGET_PACKAGES=str(run / "cache"),
               NUGET_HTTP_CACHE_PATH=str(run / "http"), NUGET_SCRATCH=str(run / "scratch"),
               DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1")

    def execute(*args):
        subprocess.run(list(map(str, args)), env=env, cwd=ROOT, check=True, timeout=1200)

    source = run / "inputs"
    inputs(source)
    proof = run / "schema"
    execute(sys.executable, "-B", ENG / "build_schema_packages.py", source, proof)
    verifier.schema_hashes(proof)
    local = proof / "first/packages"
    # Route all project-built prerequisites exclusively to the isolated source.
    config = ET.Element("configuration")
    sources = ET.SubElement(config, "packageSources")
    ET.SubElement(sources, "clear")
    mapping = ET.SubElement(config, "packageSourceMapping")
    for key, location, patterns in [
            ("schema", local, ["RequestProcessing.SourceBuild.*"]),
            ("pins", source, ["Humanizer.Core", "YamlDotNet"]),
            ("dependencies", feed, ["*"])]:
        ET.SubElement(sources, "add", key=key, value=str(location))
        group = ET.SubElement(mapping, "packageSource", key=key)
        for pattern in patterns:
            ET.SubElement(group, "package", pattern=pattern)
    cfg = source / "NuGet.Config"
    ET.ElementTree(config).write(cfg, encoding="utf-8")
    props = [f"-p:Version={version}", "-p:WorkflowSourceBuiltSchema=true", f"-p:SourceRevisionId={sha}",
             f"-p:PathMap={ROOT}=/_"]
    sln = ROOT / "src/RequestProcessing.slnx"
    execute("dotnet", "restore", sln, *props, "--configfile", cfg, "--no-http-cache")
    execute("dotnet", "build", sln, *props, "-c", "Release", "--no-restore")
    execute("dotnet", "test", sln, *props, "-c", "Release", "--no-build", "--no-restore")
    packed = run / "packed"
    for name, description in DESCRIPTIONS.items():
        execute("dotnet", "pack", projects[name], *props, "-c", "Release", "--no-build", "-o", packed,
                f"-p:Authors={AUTHOR}", f"-p:Description={description}", f"-p:RepositoryUrl={url}", f"-p:SdkLicenseFile={license_file}",
                "-p:RepositoryType=git", f"-p:RepositoryCommit={sha}")
    probe = run / "consumer/Consumer.csproj"
    probe.parent.mkdir()
    probe.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
<ItemGroup><PackageReference Include="{PREFIX}Workflow" Version="[{version}]" /></ItemGroup>
</Project>""", encoding="utf-8")
    probe.with_name("Program.cs").write_text("""
using System.IO;
using RequestProcessing.Core.Workflow.Definitions;
var compiler = new WorkflowCompiler();
foreach (var syntax in new[] { "json", "yaml" })
    if (compiler.Compile(File.ReadAllText(Path.Combine(args[0], "publication." + syntax)), syntax).Plan == null)
        throw new InvalidDataException(syntax);
""", encoding="utf-8")
    env["NUGET_PACKAGES"] = str(run / "consumer-cache")
    execute("dotnet", "restore", probe, "--source", packed, "--source", source,
            "--no-http-cache")
    execute("dotnet", "run", "--project", probe, "-c", "Release", "--no-restore", "--",
            ROOT / "docs/contracts/workflow/v1/examples")
    report = run / "verified.json"
    execute(sys.executable, "-B", ENG / "verify_release_dependencies.py", proof, packed, probe, report,
            "--compatibility-feed", feed)
    evidence = verifier.read(report)["sdk"]
    manifest = inventory(packed, version, sha, url=url, inspect=inspect)
    for name, item in manifest["packages"].items():
        require(item["sha256"] == evidence[name]["archive"], f"Changed after verification: {name}")
    require(git("rev-parse", "HEAD") == sha and not git("status", "--porcelain"), "Checkout changed during build")
    staging = run / "verified"
    staging.mkdir()
    packed.rename(staging / "packages")
    (staging / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    staging.rename(run / "artifact")
    print("Verified SDK candidate", version, sha, flush=True)


def release_version(event, sha, tag, approval):
    require(event == "push" and re.fullmatch(r"refs/tags/v" + VERSION, tag) and re.fullmatch("[0-9a-f]{40}", sha),
            "Expected stable release tag")
    name = tag.removeprefix("refs/tags/")
    require(approval == f"{name}@{sha}", "Missing permission for this tag and commit")
    require(git("rev-parse", "HEAD") == git("rev-parse", tag + "^{commit}") == sha,
            "Release tag moved or checkout mismatch")
    # Re-read the main and tag tips after environment approval, including annotated tags.
    refs = git("ls-remote", URL + ".git", "refs/heads/main", tag, tag + "^{}")
    tips = {line.split()[1]: line.split()[0] for line in refs.splitlines()}
    require(tips.get("refs/heads/main") == tips.get(tag + "^{}", tips.get(tag)) == sha,
            "Public main or release tag moved")
    return name[1:]


def prerequisites(packages):
    """Check public direct dependency pins before signing in."""
    pins = {(key.lower(), pin.strip("[]")) for item in packages.values()
            for key, pin in item["dependencies"].items() if not key.startswith(PREFIX)}
    for key, pin in sorted(pins):
        require(re.fullmatch(r"[a-z0-9_.-]+", key) and pin in json.loads(download(f"{FLAT}{key}/index.json"))["versions"],
                f"Unavailable dependency: {key} {pin}")


def verify_release(folder, version, sha, expected):
    manifest = folder / "manifest.json"
    require({p.name for p in folder.iterdir()} == {"manifest.json", "packages"}
            and not manifest.is_symlink() and digest(manifest.read_bytes()) == expected,
            "Release manifest mismatch")
    actual = inventory(folder / "packages", version, sha)
    recorded = verifier.read(manifest)
    require(recorded == actual and list(recorded["packages"]) == list(DESCRIPTIONS),
            "Release differs from verified build")
    prerequisites(actual["packages"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["candidate", "release", "verify-release"])
    parser.add_argument("directory", type=Path)
    parser.add_argument("--version", help="Local candidate only, e.g. 1.0.0-rc.1")
    parser.add_argument("--feed", type=Path, help="Local candidate dependency cache")
    args = parser.parse_args()
    sha = git("rev-parse", "HEAD")
    if args.mode == "candidate":
        require(re.fullmatch(DRAFT, args.version or ""), "Expected prerelease version")
        build(args.directory.resolve(), args.version, sha, args.feed.resolve() if args.feed else INDEX)
        return
    env = os.environ
    require(env.get("GITHUB_REPOSITORY") == REPO and env.get("GITHUB_REF_PROTECTED") == "true"
            and env.get("GITHUB_SHA") == sha and not args.version and not args.feed, "Unexpected release source")
    version = release_version(env.get("GITHUB_EVENT_NAME"), sha, env.get("GITHUB_REF", ""),
                              env.get("NUGET_APPROVED_RELEASE"))
    if args.mode == "release":
        build(args.directory.resolve(), version, sha, INDEX)
    else:
        verify_release(args.directory.resolve(), version, sha, env.get("MANIFEST_SHA256"))


if __name__ == "__main__":
    main()
