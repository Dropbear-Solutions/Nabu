# 9. Signed media URLs, image uploads and rate limits

- Status: Accepted
- Date: 2026-12-06

## Context

SEC-15 requires images to be served only through short-lived signed URLs, the brief requires uploads to be
decoded and re-encoded, and SEC-11 requires rate limits on sign-in and uploads.

## Decision

**Signing key.** On first start the server generates a random 256-bit key, protects it with ASP.NET Core Data
Protection and stores it in the `AppSecrets` table, so every web replica uses the same key and there is nothing to
configure. The Data Protection key ring is kept in the same database. With storage encryption on, the key ring is
encrypted with a key derived from the storage key (ADR 0018); without it, a database backup must be treated as
secret.

**URL format.** `/media/{key}?exp={unix seconds}&sig={base64url HMAC-SHA256(key, exp)}`. URLs live for 15
minutes. The expiry is rounded up to the next 5 minutes so that repeated page views produce identical URLs the
browser can cache. The server rejects malformed signatures and expiry times outside the window, and compares
signatures in constant time. Any failure returns 404, so a caller cannot tell a bad signature from a missing blob.
Responses are `Cache-Control: private` until the URL expires. Blob keys are random and never appear in a public
path.

**Uploads.** Image uploads are checked by their leading bytes (PNG, JPEG or WebP only, not by file name or content
type), limited by size and by pixel count before decoding, rotated according to EXIF orientation, then decoded and
re-encoded with SkiaSharp. Re-encoding drops metadata such as EXIF and GPS data, and anything appended to the file.
Profile pictures are cropped square to 256 × 256; workspace logos fit within 512 × 160.

**Rate limits.** ASP.NET Core's rate limiter with fixed windows; only `POST` requests count, so viewing a page is
never limited. `sign-in` (10 per minute per client address, IPv6 grouped by /64) covers sign-in, setup,
registration, password reset and change, resending confirmation and accepting invitations. `email` (30 per 10
minutes per user) covers pages that send email, including workspace settings, where it also limits logo uploads.
`upload` (60 per minute per user) covers pages that take image uploads; the recording API joins it in milestone 6.
Limits are set in the `RateLimiting` section and answer 429 with `Retry-After`.

## Consequences

A guide's images can be passed around only for as long as the URL lives. Media audience binding and flattened
(blur-safe) variants arrive with guides in milestone 5. The rate limiter keeps its counters in memory, so with
several replicas each replica counts separately.
