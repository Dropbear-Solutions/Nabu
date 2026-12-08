# 1. Record architecture decisions

- Status: Accepted
- Date: 2026-12-06

## Context

Nabu is a community project. Contributors need to know why the code looks the way it does, especially where the
reason is a security, licensing or deployment constraint that the code alone does not show.

## Decision

We keep short Architecture Decision Records in `docs/adr`, one file per decision, numbered in order. Records are
not edited after acceptance; a later record supersedes an earlier one.

## Consequences

Decisions that touch dependencies, storage formats, security boundaries or deployment get an ADR in the same pull
request as the code.
