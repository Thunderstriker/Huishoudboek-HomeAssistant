# Linked PDF invoice recognition — implementation handoff

## Goal and agreed scope

Extend the **Te betalen facturen** Gmail import so that it can securely retrieve
PDF invoices linked from an email, in addition to processing PDF attachments.
Downloading must be explicitly enabled for the **original invoice sender**, not
globally or merely for a forwarding account. Preserve the existing trust checks.

Repository: `C:\GIT\Huishoudboek`.

Changelog target agreed with the user: **0.5.1.5**, the next hotfix after 0.5.1.4.
This handoff documents a plan; no application changes have been implemented.

## User's example

The email contains this linked text:

> periode 2026/10, retributie BKO (buitenschoolse opvang) (8945428)

The email says that the invoice is for childcare in October 2026, gives an IBAN,
refers to the structured payment reference on the invoice, and allows 30 days for
payment. The amount and actual payment reference need to come from the PDF.
Do not invent missing payment details or derive a deadline from the month alone.

Redacted link supplied by the user:

```text
https://www.i-active.be/ords/iactive_rest/pdf/afrekening_attachment?pklant=471&psubklant=&psjabloon=&pvolgnr=8945428&ptaal=NL&pdetail=...&pdetail_doc=...&pcs=....
```

This appears to be a PDF download endpoint, but the actual response has not been
tested. The URL does not end in `.pdf`; that must not prevent recognition.
The query parameters may contain access tokens and must be preserved for the
request, without logging or unnecessarily persisting the full URL.

The original sender's email address has not been supplied. The contact address
in the email is not proof of its From address; do not preconfigure it as a sender.

Initial scope: direct HTTPS PDF downloads, including tokenized links and a small
number of independently validated redirects. No portal login automation,
JavaScript execution, browser automation, or crawling pages for more links.

## Current implementation and relevant files

All paths below are relative to the repository root.

- `AGENTS.md`: requires a concise Dutch changelog entry for every feature/fix;
  preserves existing entries; application versions are not bumped unless requested.
- `huishoudboek/source/src/Huishoudboek.Core/PayableInvoices.cs`:
  `InvoiceSender` currently contains Address, Issuer and optional ProviderId.
  Sender settings are stored under `InvoiceMailSettings.Senders`.
- `huishoudboek/source/src/Huishoudboek.Web/Components/Shared/InvoiceSenderSettings.razor`:
  existing per-original-sender editor under Instellingen → Facturen → Bekende
  factuurafzenders. This is where the opt-in and download restrictions belong.
- `huishoudboek/source/src/Huishoudboek.Service/InvoiceGmailSync.cs`:
  `ReadMessageAsync` prefers TextBody, otherwise converts HtmlBody to text;
  resolves the original sender using `InvoiceForwarding.ForwardedBody`;
  checks forwarding trust; processes up to eight PDF MIME parts; constructs
  proposals and a review reason. Both initial scans and `RecheckAsync` use this flow.
  Existing HTML-to-text conversion does not preserve anchor destinations.
- `huishoudboek/source/src/Huishoudboek.Service/InvoiceForwarding.cs`:
  `TrustedAsync` verifies the configured outer forwarding account with DKIM,
  recipient checks and coverage of the complete forwarded message.
  A known original sender alone is not authentication. Direct supplier messages
  can suggest a provider but currently remain untrusted for automatic registration.
- `huishoudboek/source/src/Huishoudboek.Service/InvoiceAdministration.cs`:
  `ReadDocumentAsync` uses the existing local PDF recognition flow and computes
  a SHA-256 document hash; `ReadLimitedAsync` performs bounded streaming reads.
- `huishoudboek/source/src/Huishoudboek.Infrastructure/ReceiptDocument.cs`:
  `ReceiptDocuments.Create` validates document size and the `%PDF-` signature.
  This signature check does not make arbitrary PDFs inherently safe; reuse the
  existing extraction limits and failure handling as well.
- `huishoudboek/source/src/Huishoudboek.Core/PurchaseReceipts.cs`:
  `MaximumDocumentBytes` is currently 8 MiB.
- `huishoudboek/source/src/Huishoudboek.Infrastructure/SqliteInvoiceStore.cs`:
  invoice data and mail settings are stored as JSON in SQLite and included in
  database backups. Validate newly added policy settings when loading data.
- `huishoudboek/source/src/Huishoudboek.Service/ServiceApplication.cs`:
  existing Gmail and forwarding clients are registered here. Register a separate
  restricted HTTP client/downloader for invoice links.
- `huishoudboek/source/tests/Huishoudboek.RegressionTests/InvoiceTests.cs`:
  contains Gmail fixtures and trust/recheck/provider regression scenarios.

Read current code and any applicable instructions again before editing; another
session may have changed the repository since this handoff was written.

## Proposed implementation

### 1. Per-original-sender configuration

Add an opt-in setting with a Dutch label such as:

> PDF-facturen via e-maillinks ophalen

Default it to **off**, including when deserializing older saved data.
Require explicitly approved download hostnames. Allow a path restriction to
identify invoice endpoints rather than fetching every link on an approved site.
Implement a generic sender policy, not a hardcoded i-Active exception.

For the example sender, the intended configuration is:

- Exact host: `www.i-active.be`.
- Exact invoice endpoint: `/ords/iactive_rest/pdf/afrekening_attachment`.
- HTTPS, standard port 443.

The download host need not match the sender's email domain or linked payment
portal: suppliers can use an external invoice service. Do not automatically
authorize a download host based on an email link or a payment portal setting.

Validate and normalize policy input on save and load. Keep existing sender
editing, deletion and stale-edit protection intact. If adding collection-valued
fields to the sender record, account for record equality: collection reference
equality must not break `IndexOf(previous)` or concurrency checks.

### 2. Link extraction and eligibility

- Examine HTML anchor `href` attributes even when TextBody exists. The example's
  visible anchor label cannot supply the download URL by itself.
- Use a bounded HTML tokenizer/parser, preferably the existing MimeKit tooling;
  do not extract HTML attributes with a broad regular expression.
- Handle encoded attributes correctly; require absolute eligible HTTPS URLs.
- Scope eligible links to the recognized forwarded/original message content where
  feasible. Never use HTML text to replace the existing sender/trust resolution.
- Only request candidates matching the configured sender's host/path policy.
- Require both successful existing forwarding authentication and the matched
  original sender's explicit opt-in. Untrusted, unknown or disabled senders must
  cause **zero PDF-download requests**.
- Do not broaden direct supplier email trust as part of this feature.
- Deduplicate repeated URLs before fetching. Bound email HTML size, inspected
  anchors and download attempts so a message cannot cause excessive work.

### 3. Restricted PDF downloader

Use a dedicated component with testable DNS/connection and HTTP behavior.

- Permit HTTPS only, exact normalized approved DNS hosts and port 443. Reject
  IP literals, userinfo and malformed/unsupported URLs. No wildcard host matching.
- Keep normal TLS certificate and hostname validation enabled.
- Disable automatic redirects, cookies, proxies and ambient credentials.
  Never attach Gmail OAuth credentials, Home Assistant tokens or a Referer
  containing the original tokenized URL.
- Block non-public IPv4 and IPv6 destinations, including loopback, private,
  link-local, unspecified, multicast and reserved ranges; handle IPv4-mapped
  IPv6 explicitly. Do not rely only on hostname spelling or a few blocked IPs.
- Validate DNS at connection time and connect only to a validated address without
  a second uncontrolled DNS lookup. A preliminary lookup followed by ordinary
  HttpClient resolution is insufficient against DNS rebinding.
- Manually handle only supported redirects, with a small fixed limit. Resolve
  relative Location values and validate every hop's scheme, host, path, port and
  network destination. No redirect downgrade or implicit host authorization.
- Use bounded streaming reads, enforce the 8 MiB limit even without or with a
  false Content-Length, and apply strict download timeouts/cancellation.
  Bound total documents and work per message; aim to retain the existing
  maximum of eight documents across attachments and downloaded PDFs.
- Verify actual PDF bytes using the existing document validation. Reject login
  pages and other non-PDF responses. Do not require a `.pdf` URL extension;
  allow valid PDF downloads served with a generic binary content type.
- Use a safe generated `.pdf` filename; do not trust server filenames as paths.
- Keep errors sanitized. Do not log/persist full tokenized URLs or include them
  in user-facing exception text. DNS queries necessarily expose the hostname;
  the download request itself necessarily sends its token to the approved server.

### 4. Recognition and review integration

- Treat successfully retrieved PDFs as invoice document sources using
  `ReceiptDocuments.Create`, `InvoiceAdministration.ReadDocumentAsync`,
  `InvoiceRecognition.Parse` and the existing preparation/provider flow.
- Make attachment and linked-document handling share a consistent document
  count and body-text association. Preserve multi-invoice safeguards; do not
  merge unrelated documents merely because they came from the same email.
- Deduplicate identical document hashes within a message, including cases where
  the same PDF is both attached and linked. Preserve cross-message duplicate
  detection and differing-payment-data review.
- Keep email/body and usable attachment proposals if a linked download fails.
  An eligible invoice link that was blocked, failed or could not be fully read
  must make the message incomplete and keep it under **Te verifiëren** rather
  than silently registering a partial result.
- Isolate expected per-download failures; one bad link must not abort the entire
  Gmail batch. Do not swallow application shutdown cancellation.
- Supply concise Dutch review feedback without exposing private link tokens.
- Preserve existing Gmail read/paid-label behavior. No change to payment execution.
- `Opnieuw herkennen` must use current sender settings so previously pending
  messages can be processed after enabling link downloads.
- No need to retain the downloaded PDF or its access URL permanently for this
  feature; match existing attachment recognition storage behavior.

## Tests and acceptance criteria

Add deterministic tests with mocked HTTP/DNS/connection behavior; do not depend
on the live i-Active service or real credentials.

1. A trusted forwarded message with the example anchor and an HTML body yields
   a parsed invoice from the returned PDF, including when TextBody is also present.
2. The endpoint works without a `.pdf` suffix and preserves query parameters.
3. Unknown sender, opt-in off, failed forwarding authentication and direct
   untrusted supplier mail perform no PDF-download requests.
4. Exact host/path matching rejects lookalike domains, unexpected subdomains,
   unauthorized paths, userinfo, non-HTTPS URLs and nonstandard ports.
5. Private/reserved IPv4 and IPv6, mapped IPv6, metadata destinations and DNS
   rebinding cannot result in an unsafe connection.
6. Allowed redirects work only within policy; unauthorized, private-IP,
   downgrade and excessive redirects fail safely.
7. Oversized/chunked responses, timeouts, invalid PDFs and HTML/login responses
   produce review feedback while preserving other extracted proposals.
8. Download clients never carry credentials/cookies from Gmail or other clients;
   error feedback does not reveal query tokens.
9. Repeated links and attachment/link duplicates do not create duplicate invoices;
   multiple distinct documents retain existing review rules.
10. Old JSON defaults the feature to disabled. Sender settings survive save/load
    and backups; editing/deletion/stale-editor checks continue to work.
11. Rechecking a previously pending message after changing sender settings uses
    the new policy. Existing registration/read/paid-label regressions still pass.

Run the relevant regression suite and build using the repository's documented
workflow. Report any security behavior that could not be exercised in tests.

## Changelog and version handling

Add a `## 0.5.1.5` section to `huishoudboek/CHANGELOG.md`, preserving all existing
release notes. Suggested concise Dutch entry:

> Haal PDF-facturen via e-maillinks op voor ingestelde oorspronkelijke afzenders,
> met beperkte downloadlocaties en controle van de documenten.

The user specified the next hotfix as the changelog target. Do not infer an
additional application-version bump solely from this plan. If the user asks to
release/bump the application, keep `version` in `huishoudboek/config.yaml` and
`io.hass.version` in `huishoudboek/Dockerfile` synchronized at `0.5.1.5`.

## Out of scope

- Changing sender authentication or trusting supplier From headers alone.
- Automatic login to i-Active or any other portal.
- Executing JavaScript, browsing arbitrary pages or following every email link.
- Sending payments, changing bank details or guessing missing invoice fields.
- Fetching the user's redacted sample URL as though it were a usable credential.
