# 7. Front-end libraries restored by LibMan, served locally

- Status: Accepted
- Date: 2026-12-06
- Requirement: SEC-14, DEP-12

## Context

The UI uses Bootstrap 5.3, jQuery 3.7, SortableJS, Quill, Fabric.js and the SignalR client. Air-gapped installs
must work, and a strict CSP (`script-src 'self'`) rules out CDNs. Node.js should be needed only for the browser
extension (section 28.4).

## Decision

`src/Nabu.Web/libman.json` pins exact versions; `Microsoft.Web.LibraryManager.Build` restores them into
`wwwroot/lib` during `dotnet build` (the folder is git-ignored). The Docker image contains the restored files.

## Consequences

Building needs network access to the jsDelivr CDN; running does not. Version bumps are a one-line change in
`libman.json`.
