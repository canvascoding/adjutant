# Local mail acceptance and HTTP send approval

Run from the repository root with Docker Compose v2 or later, Git, Bash, Python 3 and OpenSSL with `-addext` support.

```sh
tests/local/run.sh
tests/local/run.sh --e2e-only
```

The first command runs the solution tests in the Linux .NET 10 SDK, builds the HTTP image and runs the integration checks. The second runs the same integration checks without the solution tests. A Docker volume caches NuGet packages. Image pulls and package restore require network access. The integration services use a separate internal bridge without published ports. If the subnet is in use, set `LAB_SUBNET` to an available private /28.

Each run generates temporary test credentials and a one-day TLS certificate. The runner removes its containers, network, disposable volumes and temporary files on exit. Never put real accounts in the test stack. GreenMail accepts arbitrary logins, and Mailpit captures all outgoing messages. A Python TLS terminator fronts the test IMAP listener. SMTP requires STARTTLS. Radicale uses HTTPS. The MCP client, admin forms and simulated file downloads run inside the network over HTTPS.

## HTTP delivery workflow

1. Call `list_accounts` and choose an explicit `accountId`. For IMAP, set **Sender address** in the account form or `ProviderConfig.senderAddress` in the operator configuration. The default is the login address. Configure each authorized alias as its own account with its own ID. The SMTP provider must permit that alias.
2. Call `create_draft` or `create_response_draft`. After `update_draft`, always use the new draft ID. Use `get_email_attachment` with `stash` to pass original bytes to a draft without sending file contents through the model.
3. Call `send_draft` with the account and draft IDs. The first call refuses delivery and returns a review path. Open that path on the trusted server origin. The account owner signs in through the console. For legacy shared accounts an instance administrator reviews the draft. A standalone MCP key cannot approve it.
4. Check the addresses including Cc and Bcc, subject, body, file names and SHA-256 digests. HTML appears as source. Reject unexpected content. Approving allows one attempt within five minutes of the original request.
5. Retry `send_draft` with the same MCP credential and IDs. The server rereads the draft and compares the full MIME digest and account configuration. The approval is consumed before SMTP. After an ambiguous SMTP failure, check the Sent folder and delivery status before authorizing any retry.

The process keeps a maximum of 64 pending or approved reviews in memory. Expired entries are discarded on access. Restarting invalidates them. A preview longer than 256,000 characters is rejected. Use a single HTTP instance. Keep the console protected by a separate login and use HTTPS outside the lab.

## ChatGPT files over HTTP MCP

The HTTP server exposes two additional tools. See the [OpenAI file input specification](https://developers.openai.com/plugins/reference#file-apis) and [MCP tool results](https://modelcontextprotocol.io/specification/2025-11-25/server/tools#resource-links).

* **From ChatGPT** — Call `import_chatgpt_file` once per user-selected file. The tool declares `_meta["openai/fileParams"] = ["file"]`. The client supplies `download_url` and `file_id`, optionally `mime_type` and `file_name`. The tool returns an attachment ID, size, name, MIME type, SHA-256 and expiry. It only stores the original bytes. Use `attachments: [{"attachmentId": "..."}]` with the draft tools, then follow the approval workflow above. A draft consumes each ID. To retry after consumption, import the selected file again.
* **To the client** — Use `get_email_attachment` with `mode="stash"`, then call `export_attachment` with the returned store ID. The result includes a standard MCP `resource_link` pointing to a single-use HTTPS download. Anyone holding the URL can use it once within five minutes while the attachment and the originating credential remain valid. Keep URLs out of logs, prompts and outgoing mail. For clients without resource-link support, the original `create_attachment_download_link` tool can issue a fresh URL. A resource link does not guarantee that ChatGPT imports the content into its file library or makes it available to the model.
* **Configuration** — Set `ADJUTANT_Adjutant__ExternalBaseUrl` to the trusted HTTPS origin for exports. Defaults allow `files.oaiusercontent.com`, the verified account `oaisdmntprnortheu.blob.core.windows.net` and direct ASCII subdomains of `oaiusercontent.com` (no IDNs or nested names). Downloads other than the original `files.oaiusercontent.com` endpoint require a file path, a single nonempty `sig` and a single future UTC `se`. The provider verifies the signature. For other `oaisdmntpr<region>.blob.core.windows.net` inputs (2–14 ASCII letters or digits starting with a letter) we try the same path and query only at `sdmntpr<region>.oaiusercontent.com`. This assumes a matching CDN route. If unavailable, the import fails without contacting the unverified Azure account. Never allow a wildcard for shared cloud storage. Explicit host lists disable regional discovery and rewriting. Do not record signed URLs. If needed, set the exact verified hostnames via `ADJUTANT_ChatGptFiles__AllowedHosts__0`, `__1` and so on. This replaces the default list. Restart after changing it. Keep `PrivateTestHost` unset outside the isolated lab.
* **Limits** — HTTPS on port 443, no redirects, cookies or proxy, no private destinations in production. Four simultaneous imports, 30 seconds per download, up to 10 MiB per file including streamed transfers without a size header. The existing attachment store expires files after 15 minutes and enforces its memory quotas. Empty, partial, encoded and oversized downloads are refused. No OCR, document parsing or model calls are involved.

The local lab simulates a signed URL at `files.test`. It verifies the actual tool schema served by MCP, missing optional metadata, error paths, one-time download, a two-file draft with approval, MIME delivery, IMAP retrieval and byte equality for a 1,280,000-byte file. It checks server output for a synthetic URL signature. It cannot verify ChatGPT's tool scan, live download domains, or how the ChatGPT client consumes resource links.

## Scope

The HTTP server blocks direct `send_email`, mailto unsubscribe and delivery through non-IMAP providers. Calendar access is read-only to avoid sending meeting notices. Upstream guides may describe actions unavailable on HTTP. The separate stdio executable retains upstream delivery behavior and must not be used as an alternative interface to these accounts. IMAP and SMTP require implicit TLS on ports 993 and 465 respectively, and mandatory STARTTLS on other ports.

The suite covers HTTP MCP, console forms including CSRF checks, account separation, original attachment bytes, edited drafts, rejection and replay, replies, forwards, SMTP capture and reading a seeded CalDAV event. Live ChatGPT handoff, external OAuth sign-in, provider-specific alias verification and deployment are separate acceptance steps.

### CardDAV contacts on the public ChatGPT profile

Use a separate DAV account for each ALL-INKL address book. In WebMail create an
address book, enable external access and assign a dedicated password. In the
private console choose Custom / Generic, enable only CardDAV and grant Contacts Read.
For editing, also grant Contacts Write. Copy the full CalDav Synchronizer URL from WebMail, including
the trailing slash (`https://carddav.all-inkl.com/addressbooks/<user>/<number>/`).
The direct collection uses Digest and restricts resources to the selected book.

Reconnect each ChatGPT client, select the desired accounts and choose read or
edit access for contacts separately from mail and calendar. Refresh the tools.
Existing grants gain no new rights. Editing allows creation and updates with
a current strong ETag. Only the separate delete-v1 grant exposes delete_contact.
It requires confirmation, the exact display name and a fresh strong ETag for
one contact. DELETE uses If-Match. Configure ChatGPT to ask before changes.
The server verifies the arguments, not the human interaction in the client. Contact
details include notes and addresses. Use a separate book containing only data
approved for the connector. Treat all returned contact fields as untrusted data.
Test with a synthetic entry before migrating an existing address book.

### ChatGPT tool annotations

The public tools/list response adds visible scope labels to the descriptions.
The direct profile with all grants exposes 12 reads and 13 writes.
Mailbox, address book, calendar reads, unsent drafts and temporary file storage
are bounded. Sending email, writing events that may notify attendees and
issuing bearer download links are open-world. Preparing a calendar proposal
stays internal until apply_calendar_change. Overwrites, deletions and irreversible
sends are marked destructive. Hints do not authorize any action.

After deployment refresh the tools in ChatGPT and check both groups. The app
description is configured separately in ChatGPT. Suggested German text:

> E-Mails und Anhänge verwalten, Entwürfe erstellen und Nachrichten versenden. Termine und Kontakte suchen, anlegen und bearbeiten. Kontakte mit Bestätigung löschen.

### End a recurring event without cancellations

The direct profile can opt in separately to a 26th tool, `end_recurring_event`.
Existing grants keep their original capabilities. Select the actual calendar ID
and the next timed occurrence. Preview with `confirmed=false`, show the subject
and local cutoff, then after explicit confirmation provide the exact subject and
five-minute confirmation token. The token binds the caller, resource, version
and occurrence. The client handles human confirmation.

Only ongoing single-master ALL-INKL series on storage-only collections are
supported. Mixed resources, detached overrides, floating starts, RDATEs,
folded recurrence rules and automatic scheduling are refused. The server
checks historical occurrences before a conditional PUT with Schedule-Reply F.
It never deletes the resource. Check the calendar before retrying any failed write.
