# 72. Dependency scanning and SBOMs

- Status: Accepted; amended 2026-12-09 (the Docker image's SBOM is attached to the release in CycloneDX too)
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
