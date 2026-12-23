# Artifact receipt protocol v1

Send a receipt with `POST /hooks/artifacts/{receiverId}`, where `receiverId` is a lowercase UUID in D format. Use `Content-Type: application/json` and send at most 262,144 bytes of UTF-8 JSON without a BOM.

## Authentication

- `X-Artifact-Timestamp` contains Unix seconds in canonical decimal form, with no sign, padding, or leading zeroes. The receiver permits a configurable clock skew of 60–900 seconds and defaults to 300 seconds.
- `X-Artifact-Signature` contains `sha256=` followed by 64 lowercase hexadecimal digits. Compute the HMAC-SHA256 using the literal UTF-8 bytes of the signing secret. Generated secrets contain 64 lowercase hexadecimal characters, all of which are used as text.
- The signed bytes are `UTF8("v1\n" + receiverId + "\n" + timestamp + "\n")` followed immediately by the exact request body bytes. Each `\n` is one LF byte.
- To retry, reuse the original body bytes and `deliveryId`, then sign again with a fresh timestamp.

## JSON fields

Property names are case-sensitive and use the exact camelCase spelling below. Duplicate and unknown properties are rejected both in the receipt and in each file object.

| Required property | Value |
| --- | --- |
| `version` | JSON number `1`. |
| `deliveryId` | Non-empty lowercase UUID in D format. |
| `repository` | GitHub repository as an `owner/name` string. |
| `runId`, `runNumber` | Positive signed 64-bit integers. |
| `attempt` | Positive signed 32-bit integer. |
| `job` | Plain display label of 1–150 characters. |
| `refName` | Branch or tag name of 1–255 characters. |
| `commit` | 40 lowercase hexadecimal digits. |
| `files` | Array of 0–256 file objects. |
| `failedCount` | Nonnegative signed 32-bit integer. The receipt must contain at least one file or at least one failure. |

`repositoryId` (positive signed 64-bit integer), `releaseTag` (tag name), `workflow` and `jobLabel` (plain labels of 1–255 characters without URLs) may be omitted or set to `null`.

Paths must be unique within the receipt, with case-sensitive comparison. Each file object requires `path`, `size`, and `sha256`. The size is a nonnegative signed 64-bit integer in bytes and the digest is 64 lowercase hexadecimal digits. Send a raw slash-delimited file path of at most 512 characters relative to the trusted root. Keep internal spaces literal, as in `v1.2.3/Example Setup.msi`. Only the consumer constructing a download URL percent-encodes each segment, producing `v1.2.3/Example%20Setup.msi`. Rooted paths, backslashes, colons, `%`, `?`, `#`, control characters, empty segments, `.` and `..` segments, and segments with leading or trailing whitespace are rejected.

## Responses

| Status | Meaning |
| --- | --- |
| `201` | Receipt saved for the first time. |
| `200` | Authenticated replay with the same receiver, delivery ID, and body bytes. |
| `400` | Malformed receipt. |
| `401` | Invalid signature or timestamp. |
| `403` | Receipt outside the receiver's allowed scope. |
| `404` | Unknown receiver. |
| `409` | The receiver has already saved the delivery ID with different body bytes and the new receipt is otherwise valid. |
| `413` | Body too large. |
| `415` | Unsupported content type. |
| `503` | Receiver disabled or temporarily unable to accept the receipt. |

## Examples

The sample receiver is linked to the example repository `octo/example`. [success.json](success.json) reports one file, [partial.json](partial.json) reports a file and a failure, and [failed.json](failed.json) reports failures only.

[vectors.json](vectors.json) contains the matching signatures, receiver ID, timestamp strings, and a fake signing secret. Use each receipt file verbatim, including its final LF. Use the vector's own timestamp as the verification clock when testing timestamp acceptance.
