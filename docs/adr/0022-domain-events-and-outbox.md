# 22. Domain events and the transactional outbox

- Status: Accepted; amended 2026-12-10 (ADR 0084: the address a refused provider identity gave)
- Date: 2026-12-07
- Requirement: ADM-04, COL-06, EXT-03, INT-08, ANL-01

## Context

v1 adds four things that react to what happens in Nabu: the audit log (ADM-04), notifications (COL-06), webhooks
(EXT-03) and analytics (ANL). If each feature's code wrote to each of them, a change could be saved while its audit
entry was lost (or the reverse), and every new feature would have to remember all four.

## Decision

**Events.** Code that changes something raises a domain event: a small record in `Nabu.Core.Events` with a stable
name such as `guide.deleted`, `share.created` or `user.sign_in_failed`. The name is stored and will be the webhook
event name, so it is never renamed. Events carry IDs and the facts a reader needs (a role, an access level, a
format). An event that belongs in the audit log implements `IAuditedEvent`, which names its target and gives details
without personal data.

**The outbox.** `IDomainEvents.Raise` stages an `OutboxMessages` row, and a job that delivers it, in the request's
`NabuDbContext`. They are written by the caller's `SaveChanges`, in the same transaction as the change, so a change
and its event are saved together or not at all. Commands that write with set-based statements (`ExecuteUpdate`,
`MERGE`) run inside `UnitOfWork.InTransactionAsync`, which saves the staged events before committing. When the
execution strategy retries a transaction, the same event raised again is staged once.

Events that change no data (a sign-in, a failed sign-in, a sign-out) and events after an ASP.NET Core Identity
operation (which saves on its own) use `PublishAsync`, which writes the event at once in its own scope. Sign-ins are
recorded in one place, a `SignInManager` subclass, so password, Microsoft, first-account and invitation sign-ins are
all covered; refreshing the cookie after a profile change is not a sign-in.

Each message records who caused it (the signed-in person unless the event names someone), the workspace, and the
request's client address and User-Agent (after trusted forwarded headers, DEP-18). A failed sign-in never records the
address that was typed: it may not be the person's.
*Amended 2026-12-10 (ADR 0084):* an identity a sign-in provider vouched for but Nabu refused records the address the
provider gave (`providerEmail`), which nobody typed; it is the entry's personal data, which erasure clears.

**Delivery.** The job `outbox.dispatch` delivers one message to every `IOutboxSubscriber` (the audit log in this
release; notifications, webhooks and analytics later) and then marks it delivered. It uses the job queue's leases and
retries (NFR-08), up to 10 attempts (about four hours). A delivery can be repeated after a failure, so every
subscriber is idempotent, keyed by the message ID. Delivered messages are deleted after `Outbox:RetentionDays` (7),
because they hold client addresses.

## Consequences

- Nothing writes to the audit log, notifications, webhooks or analytics directly; adding a subscriber is enough to
  receive every event, past events included while they are kept.
- Events are delivered in no guaranteed order; subscribers use `OccurredUtc`.
- An event published after an Identity operation (a password change) could be lost if the server stopped between the
  two writes. Content changes never have that gap.
- Autosave raises a `step.edited` event per save. That is cheap for the outbox; webhooks will coalesce them.

*Amended 2026-12-10:* (NFR-08) A delivery that fails for good is no longer left for an administrator to find. With
the hourly maintenance, `OutboxRedeliveryTask` delivers again every event still undelivered `Outbox:RedeliverAfter`
(6 hours) after it happened and after its delivery last failed, when no delivery of it waits or runs: the failed job
is put back in the queue with its attempts reset, and an event with no delivery job gets one. One server does this at a
time, under an application lock, so an event never has two deliveries at once. An event that keeps failing is tried
ten times about every ten hours, for 30 days after it happened; then it is left to the operator (`jobs retry`), so
one that can never be delivered is not tried for ever and one from long ago does not notify people out of the blue.
Its failure stays visible meanwhile. Every subscriber records a
delivery once, so delivering again after a partial delivery reaches each of them once: the audit log and its personal
data by the message ID under a unique index (ADR 0023), notifications by a unique index on event, person and type
(their email is queued with them), webhook deliveries by a unique index on webhook and event, and automatic versions by
their schedule (a late edit makes no version when nothing changed). Analytics does not read the outbox. New
subscribers must keep this. Delivery jobs carry the event's workspace (`Jobs.WorkspaceId`), so the operator's
`jobs list` and `jobs retry` and a workspace's dashboard show them too (Try again), and trying one again is audited
(`job.retried`).
