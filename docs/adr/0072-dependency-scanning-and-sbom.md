# 72. Dependency scanning and SBOMs

- Status: Accepted; amended 2026-12-09 (the Docker image's SBOM is attached to the release in CycloneDX too),
  2026-12-10 (the desktop recorder is checked and has an SBOM) and 2026-12-13 (the image is Ubuntu 26.04; how its base
  image stays current)
- Date: 2026-12-08
- Requirement: NFR-12
- Builds on: ADR 0048 (reproducible extension builds), ADR 0054 (air-gapped installs: libraries served from the app)

## Context

Nabu depends on NuGet packages (the server and its tests), npm packages (the browser extension and its build tools)
and front-end libraries that LibMan copies into `wwwroot/lib` from npm (Bootstrap, jQuery, Quill, Fabric.js, jsTree,
Chart.js, Swagger UI, SignalR). NFR-12 asks for dependency scanning and a published SBOM (software bill of materials)
with each release. Nothing scanned the dependencies, and an advisory published after a release went unnoticed. The
`wwwroot/lib` libraries are the hardest case: no package manager knows them, so `npm audit` and Dependabot do not.

## Decision

**Dependabot** (`.github/dependabot.yml`) proposes updates to NuGet packages, the extension's npm packages, GitHub
Actions and the Docker base images every Monday, and at once when an advisory names one of them. Minor and patch
updates of a kind come in one pull request; a major version comes alone, since it may break things.

**A check of every dependency** (`eng/dependencies.py check`) fails when any has a published advisory nobody has
looked at:

- NuGet packages of every project, transitive ones included (`dotnet list package --vulnerable`);
- the extension's npm packages, build tools included (`npm audit`);
- the libraries in `wwwroot/lib`, by asking [OSV](https://osv.dev) about each name and version in `libman.json`. OSV
  collects GitHub's advisories and others; only the names and versions of open-source packages are sent, from CI.

It runs on every push and pull request, every Monday (an advisory can appear while the code does not change), and
before every release (the **Dependencies** workflow, and a step of **Release**). Its own tests run first.

**Accepted advisories.** An advisory checked and found not to affect Nabu goes into `eng/accepted-advisories.json`
with the reason and a date to look again. The check then reports it but passes, until that date; and it fails when an
accepted advisory no longer applies, so the list never hides anything. The first run found three, all in the image and
text editors' libraries, and none exploitable in Nabu:

| Advisory | Library | Why it does not affect Nabu |
|---|---|---|
| GHSA-v3m3-f69x-jf25 | Quill 2.0.3 | XSS in `getSemanticHTML`. That HTML goes only to the server, which sanitises it before storing or showing it (SEC-14); the editor reads it back through Quill's clipboard, which runs nothing; the Content Security Policy allows no inline script. 2.0.3 is Quill's newest release. |
| GHSA-hfvx-25r5-qc3w | Fabric.js 6.9.1 | XSS through `toSVG()` of objects made by `loadFromJSON()`. Nabu calls neither: images for readers and exports are drawn on the server. Fixed in 7.2.0. |
| GHSA-w22m-hvvm-xmwx | Fabric.js 6.9.1 | XSS through gradient colours in `toSVG()`, which Nabu never calls. Fixed in 7.4.0. |

Fabric.js 7 is a major version with changes to the object model the image editor builds on; the upgrade is planned
with the image editor's pixel-comparison tests, before the acceptances' review date (2027-03-01).

**SBOMs in CycloneDX.** Each GitHub release carries three files: the server's NuGet packages, transitive ones included
and test projects left out (`nabu-{version}-server.cdx.json`, made by the CycloneDX .NET tool, a local tool in
`dotnet-tools.json`); the extension's shipped packages (`…-extension.cdx.json`, `@cyclonedx/cyclonedx-npm`, without
build tools); and the `wwwroot/lib` libraries with their npm package URLs and licences
(`…-web-libraries.cdx.json`, `eng/dependencies.py web-sbom`). The Docker image carries its own SBOM and build
provenance as attestations (BuildKit's `sbom: true`), covering the operating system's packages too. CycloneDX is the
format named in the brief, and every scanner reads it.

## Consequences

- A new advisory can turn a green branch red without a change to the code; the Monday run says so before anyone pushes.
- Accepting an advisory is a reviewed change to a file, with a reason anyone can read and a date it runs out.
- NuGet's own audit at restore stays as .NET sets it (warnings): failing every restore on a new advisory would also
  stop builds without access to nuget.org's vulnerability data, such as air-gapped ones.
- The CycloneDX tools run only in CI, at release time; neither is part of what Nabu ships.

## Amendment (2026-12-09): the Docker image's SBOM on the release

The image's SBOM was only an attestation in the registry, in SPDX, read with `docker buildx imagetools inspect`. Someone
checking a release had to know that, and had two formats to read. Now the **Docker image** workflow also attaches it to
the GitHub release as `nabu-{version}-docker-image.cdx.json`, in CycloneDX like the other three:

- After pushing, it reads the attestation BuildKit made (Syft's scan of the image: the operating system's packages, the
  .NET runtime and Nabu's assemblies) and `eng/dependencies.py image-sbom` turns it into CycloneDX: every package with
  its version, package URL, CPE and declared licence. Nothing new is installed or downloaded for it, and no new GitHub
  Action is used: Python, `docker buildx` and `gh` are on the runner already.
- The **Release** workflow creates the release and the two workflows start together, so the step waits for the release
  (up to 30 minutes) before uploading. The workflow needs `contents: write` for that.
- The attestation stays in the registry as before; the file on the release is the same list in the other format.

## Amendment (2026-12-10): the desktop recorder

*Amended 2026-12-10:* the desktop recorder is a solution of its own, `desktop/Nabu.Recorder.sln` (OSS-13, ADR 0068),
so the check, which listed `Nabu.sln`, never saw its packages, and the release had no SBOM of it. NuGet's audit at
restore fails its build on a known advisory, but nothing looked again on Mondays or before a release, and nothing
could be accepted with a reason.

- `eng/dependencies.py check` lists the vulnerable NuGet packages of every solution in `SOLUTIONS`: `Nabu.sln` and
  `desktop/Nabu.Recorder.sln`, the DevExpress app included (its packages restore from nuget.org without a licence, on
  Linux too). An advisory found in either fails the check and is accepted the same way. The **Dependencies** workflow
  and the **Release** step restore both solutions first.
- The release's Windows job, which builds the recorder, writes `nabu-{version}-desktop-recorder.cdx.json` with the same
  CycloneDX .NET tool and options as the server's (`--recursive --exclude-test-projects`), and attaches it with the
  package. A release built without the DevExpress licence or the signing certificate has no recorder package, and so
  no recorder SBOM.

## Amendment (2026-12-10): what the check does not scan

The check covers every dependency Nabu chooses and pins: NuGet, npm and `wwwroot/lib`. It does not scan the Docker
image's operating-system packages (Debian's, Chromium, Tesseract) for advisories. They are listed in the image's SBOM,
and they stay current in other ways: Dependabot moves the `mcr.microsoft.com/dotnet/aspnet` base image to each patch
Microsoft publishes, and every image build installs Chromium and Tesseract from Debian's security-updated archive.
Scanning the image itself needs a scanner such as Grype or Trivy (both Apache-2.0) in the Docker image workflow, failing
on high and critical advisories that have a fixed package. That is a new tool, so it waits for the maintainer (Q19 in
`docs/v1-gap-report.md`).

## Amendment (2026-12-13): the image's operating system, and how its base image stays current

*Amended 2026-12-13:* the Docker image is built on `mcr.microsoft.com/dotnet/sdk` and `aspnet` with the tag
`10.0-resolute`, Ubuntu 26.04 LTS, for its OpenSSL 3.5 and post-quantum ML-KEM (ADR 0087). The image's operating-system
packages, Chromium's libraries and Tesseract are Ubuntu's, not Debian's as the amendment above says.

The amendment above also says that Dependabot moves the base image to each patch. It does not, and did not before this
change: Dependabot reads only a tag written out on a `FROM` line, and `deploy/Dockerfile` builds its tag from
`ARG DOTNET_VERSION` (now `ARG DOTNET_IMAGE_TAG`, `${DOTNET_VERSION}-resolute`), so Dependabot skips both lines. The
base image stays current because `10.0-resolute` is a floating tag: Microsoft moves it to each .NET patch and each
rebuild for Ubuntu's security updates, and every CI and release build starts on a fresh runner that pulls it again.
Written-out tags would let Dependabot propose a pull request when Microsoft moves the tag (with a digest pinned after
the tag), at the cost of the `DOTNET_VERSION` build argument; that is left to the maintainer.
