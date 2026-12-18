# Local mail acceptance and HTTP send approval

Run from the repository root with Docker Compose v2 or later, Git, Bash, Python 3 and OpenSSL with `-addext` support.

```sh
tests/local/run.sh
tests/local/run.sh --e2e-only
```

The first command runs the solution tests in the Linux .NET 10 SDK, builds the HTTP image and runs the integration checks. The second runs the same integration checks without the solution tests. A Docker volume caches NuGet packages. Image pulls and package restore require network access. The integration services use a separate internal bridge without published ports. If the subnet is in use, set `LAB_SUBNET` to an available private /28.

Each run generates temporary test credentials and a one-day TLS certificate. The runner removes its containers, network, disposable volumes and temporary files on exit. Never put real accounts in the test stack. GreenMail accepts arbitrary logins, and Mailpit captures all outgoing messages. A Python TLS terminator fronts the test IMAP listener. SMTP requires STARTTLS. Radicale uses HTTPS. The MCP client and admin form test run inside the network over HTTP.

## HTTP delivery workflow

1. Call `list_accounts` and choose an explicit `accountId`. For IMAP, set **Sender address** in the account form or `ProviderConfig.senderAddress` in the operator configuration. The default is the login address. Configure each authorized alias as its own account with its own ID. The SMTP provider must permit that alias.
2. Call `create_draft` or `create_response_draft`. After `update_draft`, always use the new draft ID. Use `get_email_attachment` with `stash` to pass original bytes to a draft without sending file contents through the model.
3. Call `send_draft` with the account and draft IDs. The first call refuses delivery and returns a review path. Open that path on the trusted server origin. The account owner signs in through the console. For legacy shared accounts an instance administrator reviews the draft. A standalone MCP key cannot approve it.
4. Check the addresses including Cc and Bcc, subject, body, file names and SHA-256 digests. HTML appears as source. Reject unexpected content. Approving allows one attempt within five minutes of the original request.
5. Retry `send_draft` with the same MCP credential and IDs. The server rereads the draft and compares the full MIME digest and account configuration. The approval is consumed before SMTP. After an ambiguous SMTP failure, check the Sent folder and delivery status before authorizing any retry.

The process keeps a maximum of 64 pending or approved reviews in memory. Expired entries are discarded on access. Restarting invalidates them. A preview longer than 256,000 characters is rejected. Use a single HTTP instance. Keep the console protected by a separate login and use HTTPS outside the lab.

## Scope

The HTTP server blocks direct `send_email`, mailto unsubscribe and delivery through non-IMAP providers. Calendar access is read-only to avoid sending meeting notices. Upstream guides may describe actions unavailable on HTTP. The separate stdio executable retains upstream delivery behavior and must not be used as an alternative interface to these accounts. IMAP and SMTP require implicit TLS on ports 993 and 465 respectively, and mandatory STARTTLS on other ports.

The suite covers HTTP MCP, console forms including CSRF checks, account separation, original attachment bytes, edited drafts, rejection and replay, replies, forwards, SMTP capture and reading a seeded CalDAV event. ChatGPT file handoff, external OAuth sign-in, provider-specific alias verification and deployment are separate acceptance steps.
