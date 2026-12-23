# Signed upload receipts

A GitHub Actions target can tell a compatible HTTPS inbox which files reached the mirror. Receipt delivery is **off by default**. You can keep direct Discord notifications, run both outputs during a migration, or leave both off. AppVeyor jobs keep their existing behavior.

## Configure a target

1. Create a receiver in the destination inbox. Select the repositories it may accept. Map its trusted download base to this target's `RootDirectory`. For example, with `/data` as the root, `/data/builds/example/42/setup.zip` produces the relative path `builds/example/42/setup.zip`. Include `builds` in the path only once.
2. Reserve a **private, persistent directory** for the queue. Use a single running receiver per queue volume. Keep it outside every published tree, with no overlapping mounts, symlinks or junctions. The receiver checks the configured paths and cannot detect bind mounts that alias the same storage. Keep the queue writable only by the service account.
3. For Docker Compose, uncomment the receipts mount in [the example](../docker-compose.example.yml). On a Linux host using the image's default UID, prepare the directory with `sudo install -d -m 0700 -o 1654 -g 1654 ./data/receipts`. Set `ServiceConfig.ReceiptQueueDirectory` to the absolute path **inside the container**, such as `/var/lib/avar/receipts`. Use a separate volume or disk quota to protect the mirror from a full queue.
4. In [the production configuration](../src/appsettings.Production.example.json), edit `Receipts` under the selected webhook. Use the exact HTTPS endpoint ending in `/hooks/artifacts/{receiverId}` and the inbox's 64-character lowercase hexadecimal signing secret. Supply the secret through private configuration or an environment override such as `ServiceConfig__Webhooks__{7b544703-bdd0-4420-9b96-18208076d4df}__Receipts__SigningSecret` using your actual webhook key, including any braces. Keep the signing secret out of CI workflows, Docker images and source control.
5. Set `Receipts.Enabled` to `true`, restart the service and submit a GitHub Actions job using the bundled action. Check the service log for the queued delivery ID, then its HTTP acknowledgement. Only enable this for targets whose repository names, build details and filenames may be shared with that inbox. Use separate webhook targets for different audiences.

The server reads queue bindings at startup. Restart after configuration changes. A disabled target sends nothing and preserves its pending files. To rotate the signing secret, change it in the inbox and receiver and restart. Pending bodies will be signed with the replacement key. Changing the webhook ID, endpoint or mirror root isolates earlier receipts. Restore the original binding and queue volume to resume them.

## What gets reported

The receipt contains job metadata, relative file paths, sizes, SHA-256 values and a failure count. It excludes file contents, source download URLs, credentials and error details. Each candidate must still match the bytes written by the current job when the receipt is created.

- Extracted archives report the files they left behind, including nested archives. With `skip-zip-extraction`, the retained ZIP itself is the download. Generated metadata, timestamps, staging files and deleted container ZIPs are excluded.
- Missing, changed, unsafe or skipped outputs can produce a partial result. A job with no usable output produces a failure receipt. Use distinct target directories for concurrent builds so that downloads remain available after the receipt is sent.
- Large jobs split into multiple receipts to stay within 256 files and 262,144 encoded bytes per request. Job failures are counted in the first part only. Every part has its own delivery ID.
- Custom GitHub callers need the same `X-GitHub-Token` header and `github_repository`, `github_run_id`, `github_run_number`, `github_run_attempt`, `github_job`, `github_ref_name` and `github_sha` variables as the bundled action. A missing required value prevents receipt creation. See the [v1 protocol and test vectors](../contracts/artifact-receipts/v1/README.md).

## Delivery and recovery

The webhook waits for local output verification and queue persistence. Network delivery runs in the background. The service flushes the exact JSON to a temporary file and renames it into the queue. On Linux it also flushes the containing directory after queue changes. Use storage that supports atomic renames and durable flushes. A process restart resumes committed files.

If metadata is invalid or the queue cannot be written, the service logs an error and leaves mirrored files in place. An unsaved receipt cannot be retried automatically.

| Setting | Default | Behavior |
| --- | ---: | --- |
| `InitialRetrySeconds` | 30 | First retry delay, from 1 to 86,400 seconds. |
| `MaxRetrySeconds` | 3,600 | Exponential backoff ceiling, from the initial delay to 86,400 seconds. A longer server `Retry-After` takes precedence. |
| `MaxAttempts` | 48 | Total attempts including the first, from 1 to 1,000. |

The worker checks for due items every five seconds. Each attempt signs the original bytes with a fresh timestamp. Only HTTP `201` (stored) and `200` (duplicate acknowledged) remove an item. A timeout, network failure, `408`, `429` or `5xx` schedules a retry. The persisted filename carries the due time, previous attempt count, delivery ID and checksum. A throttled item also holds newer requests for that target during the wait. Redirects are never followed.

Permanent rejections, exhausted retries and corrupt bodies are retained with a `.failed` suffix. Monitor disk usage and logs. Inspect the reason and correct the configuration before replaying. Stop the receiver and remove **only** the final `.failed` suffix from a valid file in its original directory, then restart. This permits another attempt and preserves its previous attempt count. Never edit the body or move a receipt to another target. Investigate `409` conflicts and integrity failures separately. A `.tmp` file left by a crash is uncommitted and will not be sent.
