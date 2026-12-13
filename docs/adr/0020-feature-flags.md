# 20. Feature flags for unfinished features

- Status: Accepted
- Date: 2026-12-07
- Requirement: the v1 brief's "feature flags" rule; AI-01, PAG-01, COL-04, DSK-06

## Context

v1 is built in milestones over many pull requests, and `main` must stay releasable between them. Some features take
several milestones (AI, Pages, approvals, the desktop recorder's upload API). Until one is finished, an administrator
must not be able to reach a half-built version of it by accident.

## Decision

- Unfinished features are switched by the `Features` configuration section: `Features:Ai`, `Features:Pages`,
  `Features:Approvals` and `Features:DesktopUpload`. Each is `false` by default and in the shipped `appsettings.json`.
  `Features:Approvals` was removed in M15, when approvals were finished (ADR 0058): a folder's required approvals,
  0 by default, is the setting. `Features:Pages` was removed in M16, when pages were finished (ADR 0059): who can
  see and edit a page follows its folder and grants, as for guides. `Features:Ai` became `AI:Enabled` (ADR 0062),
  a setting operators keep. `Features:DesktopUpload` was removed on 2026-12-10, when the desktop recorder was
  finished (ADR 0068): v1.0 has no flag left, and the mechanism stays for features built after it.
- Code asks `IFeatureFlags.IsEnabled(Feature.X)`. API endpoints use `.RequireFeature(Feature.X)` and pages use
  `[RequireFeature(Feature.X)]`; a switched-off feature answers **404**, exactly like a route that does not exist, and
  its links and buttons are not rendered. Background work for a switched-off feature is not queued.
- A flag is for a feature that is still being built, not an administrator setting. When the feature is finished, the
  flag is removed in the same release and the feature's own setting (for example `AI:Enabled`, off by default) is what
  administrators use. Flags are never used for security decisions.
- Flags are read through `IOptionsMonitor`, so tests can turn a feature on for one application instance.

## Consequences

- An install never shows a feature that is not finished, whatever its other settings say.
- Every flag must be removed before the release that finishes its feature; `docs/v1-gap-report.md` lists which
  milestone that is.
