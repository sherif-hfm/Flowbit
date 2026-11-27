# INT-03: Signing with an unreadable previous key

[Enhancement backlog](README.md) · [Documentation home](../index.md)

| Field | Value |
| --- | --- |
| Status | Not started |
| Category | Integration |
| Effort | S |
| Priority | Not ranked |
| Depends on | [INT-01](int-01-outbound-lifecycle-webhooks.md) |
| Related | [INT-02](int-02-webhook-verification-follow-ups.md) |

## Summary

Send a webhook delivery when its subscription's current signing key can be read, even if its previous key cannot. Today one unreadable key fails the delivery with `signing_unavailable`. That happens after the key-ring certificate is lost and a secret is rotated with an overlap: the old key stays in use as `previous`, and nothing can read it. The proposal came from [INT-02](int-02-webhook-verification-follow-ups.md#rehearsal-3-the-certificate-is-lost)'s recovery rehearsal, and the user recorded it as an item on 2026-11-27.

No key is replaced and no protection is weakened. An unreadable key is left out of the signature; it could not have signed anyway.

## Why it adds value

- **Recovery has a trap.** After a certificate loss, an operator rotates every secret. The **Rotate secret** form starts at an overlap of 3600 seconds, and the API's default is the same. A rotation with any overlap keeps the unreadable key as `previous`, and every delivery then fails until that key is revoked or its overlap ends.
- **The failures are permanent.** A delivery that fails with `signing_unavailable` is not retried by itself. The operator retries in bulk, 1,000 deliveries a request for each subscription.
- **The workaround depends on exact steps.** The [deployment guide](../deployment.md#signing-keys-and-the-key-ring) now says to revoke each previous key and rotate with no overlap. A missed step fails deliveries again.
- **Nothing is lost.** The previous key's signature exists only for receivers that still hold the old secret. When that key cannot be read, no request can carry its signature, with or without this change.

## First release acceptance criteria

- [ ] A delivery whose current key can be unprotected is signed and sent when its previous key cannot be. The request carries one signature, made with the current key, and the attempt's `signingKeyIds` lists only that key.
- [ ] A delivery whose current key cannot be unprotected still fails with `signing_unavailable`.
- [ ] A delivery whose keys can both be unprotected still carries two signatures during the overlap.
- [ ] When key protection itself is unavailable, the delivery still returns to the queue without spending an attempt.
- [ ] The Worker logs each key it leaves out by subscription and key id, never by secret, and counts it in a metric with a bounded label.
- [ ] `WebhookDispatchTests` cover the four cases above, and a receiver verifies the one-signature request with the current secret.
- [ ] The certificate-loss steps in the [deployment guide](../deployment.md#signing-keys-and-the-key-ring) are simplified where the change allows, and the new steps are run as written before they are recorded, as INT-02 did.
- [ ] The [developer guide](../developer-guide.md#delivery-outcomes), the [runtime reference](../../Flowbit/README.md#lifecycle-webhooks), and `AGENTS.md` describe when a key is left out.

## Later releases

- **Rotation that handles an unreadable key itself.** Today a rotation is refused with `409` while a previous key is in its overlap, readable or not, and a rotation with an overlap keeps an unreadable outgoing key as `previous`.
- **Key-protection state on the Webhooks page.** The page shows no sign that key protection is unavailable until an action such as **Send test event** returns `503`.
- **Waiting instead of failing.** A delivery whose current key cannot be read could wait for a rotation, as it waits while key protection is unavailable, so that nothing needs a bulk retry.

## Current state

Verified on 2026-11-27 at commit `e1ffd38`: not implemented.

- **Which keys are loaded.** `LoadSigningKeysAsync` in [WebhookDispatchRepository.cs](../../Flowbit/src/Flowbit.Infrastructure/Repositories/WebhookDispatchRepository.cs) returns the current key and a previous key whose overlap has not ended.
- **One unreadable key fails the delivery.** [WebhookDispatcher.cs](../../Flowbit/src/Flowbit.Worker/WebhookDispatcher.cs) unprotects every loaded key in one loop. A `CryptographicException` from any of them settles the delivery as `signing_unavailable`. A `WebhookKeyProtectionUnavailableException` returns the delivery to the queue instead.
- **Rotation does not read the outgoing key.** `WebhookRepository` demotes the current key to `previous` when the overlap is above 0, without unprotecting it, and refuses a rotation with `409` while a previous key is in its overlap.
- **Observed in INT-02's rehearsal.** After the ring rows were deleted and a subscription was rotated with the default overlap, its test event and its next two deliveries failed with `signing_unavailable`. After the previous key was revoked, the next deliveries succeeded. In the same rehearsal 2,200 pending deliveries failed within about 20 seconds of the delete, because delivery was on.
- **The workaround is documented.** The guide's loss steps turn delivery off first, revoke previous keys, and rotate with `overlapSeconds` 0. INT-02 ran them [as written](int-02-webhook-verification-follow-ups.md#the-corrected-loss-steps-run-as-written).

## Builds on

- `PrepareSendAsync`, which already drops a key that was revoked or expired after it was loaded, so the dispatcher already signs with fewer keys than it loaded.
- The attempt row's `SigningKeyIds`, which records the keys that signed.
- `WebhookDispatchTests` and `WebhookKeyProtectionTests`, and their fixtures for unreadable keys.
- INT-02's rehearsal method: a stack of its own, the load test's stub with `--stub-secret` as the verifying receiver, and the loss steps of the deployment guide.

## Open questions

- **Is the previous key retired, or only left out?** Leaving it out repeats the failed unprotect for every delivery until the overlap ends. Retiring it writes a signing-key row from the dispatcher, which must fit the lock order of subscription, dispatch state, signing key, delivery, and attempt.
- **Can a transient failure look the same?** The dispatcher treats a `CryptographicException` as permanent only after the ring was reloaded. If a readable key were left out by mistake during a normal overlap, receivers that still hold the old secret would reject the request, and those deliveries would fail as `receiver_rejected`.
- **Should the delivery say that a key was left out?** The attempt lists the keys that signed. Is that enough for an operator, or does the delivery page need a note?
- **Does the first release include the rotation?** Without it, an operator still meets the `409` for a subscription whose previous key is in its overlap, and must revoke that key first.
- **Which metric?** A new counter, or a label on `flowbit_webhooks_loop_failures_total`?

## Plan

_Not written yet._ Follow [Writing a plan](README.md#writing-a-plan).
