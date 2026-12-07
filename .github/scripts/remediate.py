"""Acts on fixable HIGH/CRITICAL findings in a published image (see security.yml).

- :edge is rebuilt from master without layer cache, so it picks up the fixed base image and OS
  packages (the Dockerfiles upgrade packages at build time). Dependency fixes come in by PR.
- :latest is a release: it opens or updates one issue per image with what to upgrade, because a
  release image only changes with a new release. When nothing fixable is left, the issue is closed.
"""
import json
import os
import subprocess
import sys

name, tag, ref, repo = (os.environ[k] for k in ("NAME", "TAG", "REF", "REPO"))
report = json.load(open(sys.argv[1]))

findings = []
for result in report.get("Results") or []:
    for v in result.get("Vulnerabilities") or []:
        findings.append((v["Severity"], v["VulnerabilityID"], v["PkgName"], v.get("InstalledVersion", ""),
                         v.get("FixedVersion", ""), result.get("Target", "")))
findings = sorted(set(findings), key=lambda f: (f[0] != "CRITICAL", f[2], f[1]))
print(f"{ref}: {len(findings)} fixable HIGH/CRITICAL")
for f in findings:
    print("  ", *f)


def gh(*args, check=True):
    return subprocess.run(["gh", *args, "-R", repo], check=check, capture_output=True, text=True).stdout


if tag == "edge":
    if findings:
        print("Rebuilding :edge without cache")
        gh("workflow", "run", "container.yml", "--ref", "master", "-f", "rebuild=true")
    sys.exit(0)

title = f"Security: fixable vulnerabilities in the released {name} image"
existing = json.loads(gh("issue", "list", "--state", "open", "--search", f'in:title "{title}"', "--json", "number,title"))
existing = [i for i in existing if i["title"] == title]

if not findings:
    for issue in existing:
        gh("issue", "close", str(issue["number"]), "--comment", f"The daily scan of `{ref}` finds no fixable HIGH/CRITICAL vulnerabilities any more.")
    sys.exit(0)

rows = "\n".join(f"| {s} | {i} | `{p}` | {inst} | **{fix}** | {t} |" for s, i, p, inst, fix, t in findings)
body = f"""The daily scan found fixable HIGH/CRITICAL vulnerabilities in `{ref}`.

| Severity | ID | Package | Installed | Fixed in | Where |
|---|---|---|---|---|---|
{rows}

**Remediation:** OS packages and the base image are fixed by rebuilding, which `:edge` already does
automatically. For .NET packages, bump the version in the `.csproj` (or merge the dependency PR).
Then publish a new patch release (`git tag vX.Y.Z+1`) so `:latest` gets the fix.
This issue closes itself once the scan of `:latest` is clean.
"""
if existing:
    gh("issue", "edit", str(existing[0]["number"]), "--body", body)
else:
    gh("issue", "create", "--title", title, "--body", body, "--label", "security", check=False) or \
        gh("issue", "create", "--title", title, "--body", body)
