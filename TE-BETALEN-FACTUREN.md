# Proposal: Te betalen facturen in Huishoudboek

Status: agreed feature direction, not implemented. This is a handoff for a build agent working in `E:\Huishoudboek`.

## Goal

Collect one-off bills in Huishoudboek, remind the user before they are due, and make it easy to open the payment destination. A paper invoice should take a photo and a quick review. An invoice forwarded by email should usually be registered automatically. The user marks the payment once in Huishoudboek; the dedicated Gmail inbox reflects it.

This proposal is for the existing Home Assistant app/add-on. The separate `GMAIL-WEBSHOP-ORDERS.md` proposal is read-only and concerns webshop orders, not bills to pay. Do not silently expand that integration’s permissions or combine its mailbox with this one.

## Bill list and payment workflow

- **Te betalen facturen** is the shared list for bills from scans, PDFs, quick entry and email. Show due dates and payment status, with upcoming or overdue open bills accessible from the dashboard. Show incomplete or untrusted imports in **Te verifiëren**.
- **Factuur scannen:** take a phone photo, choose existing photos or upload a PDF. Review prefilled fields against the page or photo before saving. Support invoices where the date and payment details are on different pages, including adding a second photo for paper bills.
- **Snel toevoegen:** select a saved provider and enter just the amount and due date. No document, IBAN or reference is required for a provider paid through a website. Configure the provider name and official HTTPS payment portal once, e.g. **4411** → `https://mijn.4411.be`. Save each statement separately, with its own amount and deadline; choosing a provider does not set up a recurring schedule.
- A reminder or dashboard link opens the bill in Huishoudboek. **Betalen via 4411** opens the saved portal in a separate tab or external browser, as supported by the client. A banking app opens only if the payment flow supports that handoff. For 4411, the **Afschriften** page lists open statements with a payment button. Use the user-configured portal, never an arbitrary link taken from a forwarded email or OCR.
- For bank transfers, show separate copy controls for confirmed amount, recipient IBAN and reference. The user initiates and approves the transfer in their bank. Opening a portal or copying details does not change the bill’s status.
- **Betaling uitgevoerd** is the explicit action that records the user’s payment and stops reminders immediately, even if the next bank import is weeks away. A later unambiguous bank match can show separate bank confirmation. Amount alone is insufficient to confirm a match; leave ambiguous payments for review. Registering a bill must not create a bank transaction, and linking an imported payment must not book the expense twice.

## Invoice recognition and validation

Reuse the existing local document-reading capabilities under **Aankopen & garanties** where practical (`ReceiptRecognition.cs`, `ReceiptAdministration.cs`, `Purchases.razor`; see `huishoudboek/DOCS.md`, “Lokale herkenning en computerpreview”). Read PDFs’ text layer first, using local OCR for photos or scanned pages. Recognize payment details separately from receipt product lines.

- Extract amount due, bill issuer, recipient/account holder when explicitly stated or clear from the payment block, beneficiary IBAN, structured or plain payment reference when present, and payment deadline. Keep the payer and bill issuer distinct from the account holder. Record the invoice number when clearly identified; never use it as a payment reference just because it looks similar.
- Support Belgian layouts using field labels, nearby text and payment-block context, rather than a hard-coded template per hospital. Examples: **Rekening begunstigde (IBAN)**, **Naam en adres begunstigde**, **Op naam van**, **Bénéficiaire**, **Te betalen**, **Totaal te betalen**, **Uiterste betaaldatum**, **Vervaldatum**, and wording such as **voor [date] te storten**. A beneficiary name can also appear directly below an IBAN and BIC without a printed label. A blank **Op naam van** does not establish an account holder; the invoice header can still identify the issuer.
- Distinguish the invoice date, due date, and **Gewenste uitvoeringsdatum** (requested transfer date). A date on a bank slip designated as the execution date is never the bill deadline. Let the user save a bill without a confirmed deadline, clearly flag it, and do not schedule a reminder until a deadline is confirmed.
- Normalize spaces in the IBAN, check the format and length for the country, and verify the standard mod-97 checksum. Check a Belgian structured reference (`+++…+++`) using its own mod-97 checksum. A structurally valid IBAN does not establish ownership. Never silently fix digits or offer invalid details for copying. If a field is unclear or conflicting, show the available candidates and source text/page for review.
- For manually scanned bills, show proposed values with their source before saving. For email, only auto-register when the forwarding trust rules pass and the information needed for the chosen payment route is unambiguous. A portal bill can be registered using the known provider, amount and due date alone. An ambiguous route, missing due date or conflicting payment fields goes to review; the user can then explicitly confirm or save without a due date.
- Default to retaining confirmed payment metadata rather than storing the source photo or PDF. The original source email remains in Gmail, with a link from Huishoudboek. Do not put document contents, credentials or sensitive payment details in logs or source control.

### Layouts to cover during verification

Use public samples or synthetic/redacted fixtures. Do not add the user’s invoice files or personal data to the repository.

1. **Belgian pink Overschrijvingsopdracht:** payer and beneficiary IBAN rows, amount split into EUR and cents, **Mededeling** at the bottom, and a requested execution date that is unrelated to the deadline on the invoice page.
2. **UZ Gent variants:** **Op naam van** in the payment area, plus paper layouts with a payment QR code. A known label is only useful in the appropriate section. This proposal doesn’t require automatically following or paying through arbitrary QR links.
3. **Multi-page municipal childcare PDF:** **Uiterste betaaldatum** on page 1; **Te betalen**, IBAN, BIC, beneficiary and structured reference on page 2. The payment block may have no field labels. Use the explicit total, not a line item.
4. **School invoice image:** amount in a **Totaal te betalen** row; date, IBAN and structured reference in a prose paragraph; empty account-holder text despite an identifiable issuer. Distinguish the invoice date from the payment deadline.
5. **4411 statement email:** provider, outstanding balance and due date in the body are enough when a saved payment portal is configured. No attachment, account number or payment reference is needed for this route.

## Dedicated Gmail account

Add **Instellingen → Facturen per e-mail**, off until connected. Show the connected mailbox address, allow changing the scan interval, and let the user choose the exact paid label: `Betaald` or `Paid`. The user will create a separate Gmail account and forward invoice emails there. The app acts only in that dedicated mailbox, never in the main inbox from which the messages were forwarded.

### Forwarding trust

Configure two separate lists:

- **Vertrouwde doorstuuraccounts:** accounts the user forwards from. This controls whether a message can be processed without a trust review.
- **Bekende factuurafzenders:** original bill senders. Use these to recognize provider formats and select configured payment routes. This is not an allowlist for which messages to process.

| Forwarding account | Original sender | Handling |
| --- | --- | --- |
| Trusted and identifiable | Known | Use the known format and register automatically if the payment fields are clear. |
| Trusted and identifiable | New or unrecognized | Try general invoice recognition. Register if the details are clear; otherwise ask for review. |
| Unknown or unverifiable | Any, including a familiar sender | Show **Te verifiëren**. Do not register automatically, mark the email as read, or start reminders. |

Use the outer forwarding message and reliable Gmail authentication or forwarding information where available. Do not use a quoted `From:` line or display name to establish the forwarding account. The embedded original sender helps recognition; it is not proof of who forwarded the message or that payment data is correct. Some automatic forwarding methods preserve the original `From:`; verify which routes can reliably identify the configured forwarder and route ambiguous messages to review. A trusted forwarder never bypasses payment checks.

### Import and Gmail updates

1. Scan new messages from the dedicated mailbox, including messages already read by the user. Extract from the email body and supported invoice PDF attachments locally. Use Gmail message IDs and stable invoice identifiers when available to make repeated scans and duplicate forwards safe. Avoid merging separate bills merely because amounts match.
2. After a successful, saved bill registration, remove the source email’s `UNREAD` label. A pending review or failed parse does not change the Gmail message’s read state. A user can verify and register an invoice from an unknown forwarding account without adding that account to the trusted list.
3. When the user explicitly marks the invoice paid, apply `Betaald` or `Paid` to the linked Gmail message. If one message contains multiple bills, apply the label only when all those bills are marked paid. Use message-level updates so unrelated emails in the same conversation are not changed.
4. Save the bill and its state locally first. Retry pending Gmail updates after transient failures and restarts, expose errors in settings, and avoid reapplying completed actions unnecessarily. A Gmail error must not reopen a paid bill or resume reminders.

Gmail requires `gmail.modify` to remove unread status or apply the paid label to a message. `gmail.labels` can manage label definitions but cannot label existing messages. The scope is broader than these actions, which is why the user chose an isolated account. Limit application behavior to importing invoice mail and performing those two message updates; no sending, archiving, trashing or deleting mail. Store OAuth credentials/tokens privately, outside the repository. See [Gmail message modification](https://developers.google.com/workspace/gmail/api/reference/rest/v1/users.messages/modify) and [Gmail OAuth scopes](https://developers.google.com/workspace/gmail/api/auth/scopes).

## Home Assistant push reminders

- **Instellingen → Factuurherinneringen**, off by default. When enabled, default to **3 days before the confirmed due date**, with an optional second reminder on the due date. Use the configured app time zone. Do not keep sending daily reminders.
- Only bills that are registered, have a confirmed deadline and are still open are eligible. Review items, paid items and items missing a due date do not send push notifications. Persist sent reminders so restarts and repeated background checks do not repeat them.
- Run in the add-on with the app browser closed. Proposed delivery: one-time Home Assistant automation setup to send to a selected Companion App device. Prefer a local, narrowly scoped trigger; verify the add-on-to-Home Assistant route and the app link on supported clients. Include **Testmelding versturen** for setup.
- Default to generic text, such as **“Een factuur vervalt over 3 dagen. Open Huishoudboek.”** Tap to open the bill inside Home Assistant. Amounts, provider names, medical details, IBANs and references stay inside Huishoudboek.

## Implementation handoff

- Start by reviewing `AGENTS.md`, the existing receipt and import workflows, `CashFlow.cs`, `Settings.razor`, navigation and backup/migration conventions. Check the current source for any Gmail changes made since this proposal; none were found in the app at handoff.
- Suggested build order: shared bill list, manual statuses and quick entry; local scanner and payment validation; reminders; dedicated Gmail import and status updates. Keep the workflows connected to the same bill records and link to original sources.
- Verify the five layouts above, forwarding trust cases, duplicate imports, already-read source messages, unknown sender review, reminder suppression after manual payment, failed Gmail writes and retry after restart. Verify backup/restore preserves bill and deduplication state if a schema migration is required.
- **No changelog version was supplied. Ask the user which version to use before implementing.** Add concise Dutch notes to `huishoudboek/CHANGELOG.md`. Do not bump `huishoudboek/config.yaml` or `huishoudboek/Dockerfile` unless the user asks for an app version bump.

References: [UZ Gent public invoice examples](https://www.uzgent.be/nl/hoe-zien-onze-facturen-en-betalingsherinneringen-eruit), [4411 portal payment instructions](https://support.4411.be/hc/nl/articles/20067447014812-Wat-moet-ik-doen-als-de-betaling-van-mijn-afschrift-mislukt-is), [Home Assistant Companion App notifications](https://companion.home-assistant.io/docs/notifications/notifications-basic/).
