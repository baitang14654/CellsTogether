"""Build and test in the HybridHero worktree using only Together's local SDK and packages."""
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
from zipfile import ZipFile, ZIP_DEFLATED

src = Path(__file__).resolve().parents[1]
root = src.parent
together = root.parent / "Together"
sdk = together / "sdk"
mdk = together / "dccm14/core/mdk"
cache = root / "build"
for name in ("feed", "temp", "home", "appdata", "local"):
    (cache / name).mkdir(parents=True, exist_ok=True)
for pkg in (together / "packages").glob("*/*/*.nupkg"):
    if not (cache / "feed" / pkg.name).exists():
        shutil.copyfile(pkg, cache / "feed" / pkg.name)
env = dict(os.environ, DOTNET_ROOT=str(sdk), PATH=str(sdk)+os.pathsep+os.environ["PATH"],
           DCCM_MDK_ROOT=str(mdk), DCCM_ROOT=str(together / "dccm14")+os.sep,
           DOTNET_CLI_HOME=str(cache / "home"), APPDATA=str(cache / "appdata"),
           LOCALAPPDATA=str(cache / "local"), NUGET_PACKAGES=str(cache / "packages"),
           TEMP=str(cache / "temp"), TMP=str(cache / "temp"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
           DOTNET_NOLOGO="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1",
           DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER="1")
results = root / "results"
results.mkdir(exist_ok=True)
tests = src / "ProtocolReplay.Tests/ProtocolReplay.Tests.csproj"
mod = src / "DeadCellsMultiplayerMod.csproj"


def run(stage, command, project, *args):
    log = results / (stage+".log")
    with log.open("wb") as f:
        code = subprocess.call([sdk / "dotnet.exe", command, project, *args,
            "-p:AutoInstallMod=false", "-p:UseSharedCompilation=false",
            "-p:TogetherProbe="+("yes" if stage == "probe" else "no")],
            cwd=src, env=env, stdout=f, stderr=subprocess.STDOUT)
    print(stage, log.read_text(encoding="utf-8", errors="replace")[-2000:], flush=True)
    if code:
        sys.exit(code)


run("restore", "restore", tests, "--source", cache / "feed", "-p:NuGetAudit=false")
if "--lab" in sys.argv or "--probe" in sys.argv:
    run("probe", "build", mod, "-c", "Release", "--no-restore")
if "--lab" in sys.argv:
    sys.exit(0)
run("release", "build", tests, "-c", "Release", "--no-restore")
run("test", "test", tests, "-c", "Release", "--no-restore", "--no-build",
    "--results-directory", results, "--logger", "trx;LogFileName=suite.trx")

output = src / "bin/Release/net10.0/win-x64/output/CellsTogether"
archive = results / "CellsTogether-Alpha6.6.0-HybridHero2.zip"
pending = archive.with_suffix(".tmp")
with ZipFile(pending, "w", ZIP_DEFLATED) as z:
    for name in ("CellsTogether.dll", "modinfo.json", "res.pak", "steam_api64.dll"):
        z.write(output / name, "CellsTogether/"+name)
    z.write(src / "docs/HybridHero.md", "HybridHero.md")
with ZipFile(pending) as z:
    if z.testzip() is not None:
        raise RuntimeError("Archive verification failed")
pending.replace(archive)
digest = hashlib.sha256(archive.read_bytes()).hexdigest()
archive.with_suffix(".sha256").write_text(f"{digest}  {archive.name}\n", encoding="ascii")
print(archive, digest)
