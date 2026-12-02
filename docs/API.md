# PrinterShare Agent API — v1

HTTPS only, default port **47631**, on the local network. JSON uses `snake_case`; enums are `snake_case` strings.
Source of truth: `windows/src/PrinterShare.Agent.Core/Api/` (server) and `mac/Sources/PrinterShareCore/APIModels.swift` (client).

## Transport security

- The agent creates a self-signed ECDSA P-256 certificate on first run (`%LOCALAPPDATA%\PrinterShare\agent-cert.bin`, private key encrypted with DPAPI for the current Windows user).
- **Fingerprint** = SHA-256 of the DER certificate, shown as 16 groups of 4 hex digits, e.g. `3F2A 91C0 …`.
- Clients do **not** use CA or hostname validation. They pin the fingerprint the user verified during pairing. Any other certificate → connection refused (`certificate changed` on the Mac).
- Every endpoint except `GET /v1/info` and `POST /v1/pair` requires `Authorization: Bearer <token>`.

## Endpoints

| Method & path | Auth | Purpose |
|---|---|---|
| `GET /v1/info` | none | Agent identity, fingerprint, limits, whether pairing is open |
| `POST /v1/pair` | none, rate-limited | Exchange a one-time code for a per-Mac token |
| `GET /v1/printers` | bearer | Shared printers and their status |
| `GET /v1/printers/{printer_id}/capabilities` | bearer | Paper sizes, duplex, color, copies |
| `PUT /v1/jobs/{job_id}` | bearer | Submit a PDF (idempotent) |
| `GET /v1/jobs/{job_id}` | bearer | Job status |
| `GET /v1/jobs` | bearer | This Mac's 50 most recent jobs |
| `POST /v1/jobs/{job_id}/cancel` | bearer | Cancel (reliable before spooling, best effort after) |
| `POST /v1/print-queue-access` | bearer | Issue this Mac's key for the macOS print system; returns per-printer IPP paths |
| `POST /ipp/print/{printer_id}/{key}` | key in path | IPP endpoint used by macOS printing (see below) |

### `GET /v1/info`
```json
{ "api_version": 1, "agent_id": "9c1e…", "agent_name": "DESKTOP-ABC", "hostname": "DESKTOP-ABC", "port": 47631,
  "cert_sha256": "3F2A 91C0 …", "pairing_open": false, "agent_version": "0.1.0",
  "max_upload_bytes": 104857600, "max_pages": 500 }
```
`cert_sha256` in the body is informational. During pairing the Mac compares it with the certificate actually presented in TLS **and** asks the user to compare that with the PC screen.

### `POST /v1/pair`
Request `{ "code": "123456", "client_name": "Alex's MacBook Air" }` → `200 { "client_id": "mac_…", "token": "…", "agent_id": "…", "agent_name": "…" }`

- The code exists only after the user clicks **Pair a Mac…** on the PC. It is 6 digits, expires after **5 minutes**, works **once**, and is destroyed after **5 wrong guesses**. Each source IP may try **10 times per 5 minutes**.
- Each Mac gets its own 256-bit token; the agent stores only its SHA-256. Removing a Mac on the PC revokes the token and cancels its jobs that haven't reached Windows.
- Errors: `403 pairing_closed`, `403 pairing_code_invalid`, `429 pairing_rate_limited`.

### `GET /v1/printers/{id}/capabilities`
```json
{ "printer_id": "p_1a2b…", "paper_sizes": [{ "id": "1:Letter", "name": "Letter", "width_pt": 612, "height_pt": 792 }],
  "default_paper_size_id": "1:Letter", "supports_duplex": true, "supports_color": true, "max_copies": 99,
  "orientations": ["auto", "portrait", "landscape"] }
```
Printer ids are a hash of the Windows queue name, stable while the queue exists. Only queues ticked in the agent are visible.

### `PUT /v1/jobs/{job_id}` — submit
- `job_id`: client-generated, 8–64 chars `[A-Za-z0-9_-]` (the Mac uses a lowercase UUID). Scoped per Mac.
- Body: the raw PDF, `Content-Type: application/pdf`, `Content-Length` required.
- `X-Content-SHA256`: lowercase hex SHA-256 of the body.
- `X-PrinterShare-Options`: base64url (no padding) of JSON:
  ```json
  { "printer_id": "p_1a2b…", "copies": 1, "page_range": "1-3,5", "paper_size_id": "1:Letter",
    "orientation": "auto", "duplex": "none|long_edge|short_edge", "grayscale": false, "file_name": "report.pdf" }
  ```
  `page_range` null/empty = all pages; 1-based, inclusive, printed in the order written; duplicates rejected.

Responses:
- `202` new job created → job status body.
- `200` **same `job_id`, same SHA-256 and same options** → the existing job's status with `"duplicate": true`. Decided from the headers *before* the body is read; nothing is printed again.
- `409 job_id_conflict` same id, different document or options. `409 upload_in_progress` the same id is being uploaded on another connection.
- `400 checksum_mismatch` / `400 upload_incomplete` – nothing stored, safe to retry with the same id.
- `413 file_too_large`, `413 too_many_pages`, `429 queue_full`.
- `422 invalid_pdf | truncated_pdf | encrypted_pdf | invalid_page_range | unsupported_setting` (`field` names the option).
- `403 printer_not_shared`, `404 printer_not_found`, `401 unauthorized`.

If the connection drops after the request is sent, the client **must not** assume either outcome: it calls `GET /v1/jobs/{job_id}`. `404 job_not_found` means the agent never stored it, so resending with the same id is safe; any other answer is the real state.

### Job status
```json
{ "job_id": "…", "state": "sent_to_windows", "message": "Windows accepted the job. Waiting for the printer.",
  "error_code": null, "printer_id": "p_…", "printer_name": "HP LaserJet", "file_name": "report.pdf",
  "pages_to_print": 3, "pages_spooled": 3, "created_at": "…", "updated_at": "…", "is_final": false, "duplicate": false }
```

| state | meaning | final |
|---|---|---|
| `received` | Stored and validated on the PC, waiting for the print worker | no |
| `preparing` | Opening the PDF, re-checking printer and settings; nothing sent to Windows yet | no |
| `spooling` | Pages are being rendered and handed to the Windows spooler (`pages_spooled` counts sides) | no |
| `sent_to_windows` | The complete spool job was accepted by Windows | no |
| `printing` | The Windows queue reports the job printing | no |
| `printed` | The Windows queue reported the job **printed/completed** before removing it | yes |
| `left_queue` | Windows removed the job without a "printed" flag. Many USB drivers do this; **not** proof of paper output | yes |
| `failed` | Nothing reached Windows (or Windows refused the job) | yes |
| `cancel_requested` | Asked Windows to delete the job; waiting to see it disappear | no |
| `cancelled` | Cancelled; message says whether pages may already have printed | yes |
| `outcome_unknown` | The agent stopped or the driver failed after some pages reached Windows. May have printed partly or fully. Never retried automatically | yes |

While the job waits in the queue, printer problems are reported in `message` (e.g. `Waiting in the Windows queue: Printer is offline.`).

### `POST /v1/jobs/{id}/cancel`
`{ "result": "cancelled | cancel_requested_best_effort | too_late | already_final", "message": "…", "job": { …status… } }`
- `received` → `cancelled`. Reliable: nothing reached Windows.
- `preparing`/`spooling` → spooling is aborted between pages; pages already handed to Windows may still print.
- `sent_to_windows`/`printing` → the agent deletes the Windows queue job (`PrintSystemJobInfo.Cancel`). Pages already in the printer's memory usually still print.

## macOS print system (IPP)
`POST /v1/print-queue-access` → `{ "key": "…", "path_prefix": "/ipp/print", "printers": [{ "printer_id": "p_…", "name": "HP LaserJet", "path": "/ipp/print/p_…/<key>" }] }`.
A new key replaces the previous one for this Mac (only its SHA‑256 is stored); revoking the Mac invalidates it.

The Mac adds each printer with `lpadmin -p PrinterShare_<PC>_<printer> -E -v ipps://<host>:47631<path> -m everywhere -o printer-error-policy=retry-current-job`. CUPS then talks IPP/2.0 (RFC 8011, `application/ipp` over the same TLS port) to the agent:

| Operation | Notes |
|---|---|
| Get-Printer-Attributes | PDF only (`document-format-supported = application/pdf`), media from the driver's paper sizes as PWG names (`iso_a4_210x297mm`, `na_letter_8.5x11in`, `custom_…`) plus `media-col-database`, `sides-supported` from duplex support, `print-color-mode-supported`, `copies-supported`, `page-ranges-supported = false` (macOS applies ranges itself), printer state from the Windows queue (`offline-report` etc.) |
| Validate-Job, Print-Job | Same validation and pipeline as `PUT /v1/jobs`; unsupported duplex/paper → `successful-ok-ignored-or-substituted`; non‑PDF → `client-error-document-format-error` |
| Get-Job-Attributes, Get-Jobs | `job-state`: pending (received/preparing), processing (spooling → printing), completed (printed, or `left_queue` with `job-completed-with-warnings`), canceled, aborted (failed / outcome unknown) |
| Cancel-Job | Same semantics as the REST cancel |

Wrong or revoked key → `client-error-not-authorized`. These jobs also appear in `GET /v1/jobs` for the Mac.

## Versioning
Breaking changes get `/v2/…`; `api_version` in `/v1/info` lets clients refuse an agent they don't understand. New optional JSON fields may be added to v1.
