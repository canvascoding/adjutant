# Contacts

Contact tools are available on Microsoft 365, Google (People API),
Outlook.com, CalDAV/CardDAV (`dav`, including iCloud), and optionally
JSON-file accounts. IMAP and ICS accounts do not expose contacts.

Always confirm capability via `list_accounts` before calling a contact
tool against an account.

## Reading pages

Use the same tool and unchanged filters with `cursor=nextCursor` when more
results are needed. Stop once you have the requested matches. Check
`searchComplete` and warnings before claiming full coverage. The byte limit
can shorten a page. An expired cursor requires a fresh search.

## Tool reference

### `get_contacts(accountId?, count=15, cursor?)`

Lists contacts. Fans out across contact-capable accounts when
`accountId` is omitted. Returns lightweight metadata.

### `search_contacts(query, accountId?, count=15, cursor?)`

Full-text search across name, email, company. Fans out across all
contact-capable accounts when `accountId` is omitted.

### `resolve_contact(query, accountId?, count=15, fromDate?, toDate?, folder?, cursor?)`

Use on the HTTP connector for combined matches across permitted address
books and IMAP history. The optional account selects the mail source.
Use `search_email_contacts` with the same arguments for mail history alone.
Check source, ambiguity and alternate Reply-To. Ask before choosing an
ambiguous recipient. Never treat a display name as proof of identity.
Neither lookup writes to the address book.

### `get_contact_details(accountId, contactId)`

Returns the full contact record including all email addresses, phone
numbers, addresses, and notes.

### `create_contact(displayName, accountId?, givenName?, surname?, email?, phone?, jobTitle?, companyName?, notes?)`

- `displayName` is required.
- `email` and `phone` accept a single value or a comma-separated list.
- Omitting `accountId` falls back to "first configured account" or
  smart routing — pass it explicitly if you care which account ends up
  with the contact.

### `update_contact(accountId, contactId, ...)`

Same shape as `create_contact` but with `contactId` and all other fields
optional. Pass only what changes.

### `delete_contact(accountId, contactId)`

Permanent on most providers; no per-tool soft-delete or recovery.

## Prompt shortcuts

- **`contact_summary`** — builds a cross-account profile for a person
  by name or email, including recent correspondence. Pass
  `nameOrEmail`. When the host supports prompts, prefer this over
  hand-wiring `search_contacts` + `get_contact_details` + `search_emails`.

## Common patterns

### Find a contact by name or company

> Use the `contact_summary` prompt when you also want recent
> correspondence with the person — it adds a `search_emails` step
> automatically.

```
search_contacts(query="Acme")    // fans out across accounts
→ examine results, pick the right one
→ get_contact_details(accountId, contactId) for full info
```

### Promote an email sender to a contact

```
get_email_details(accountId, emailId)    // get from, fromName
search_contacts(query=fromEmail)        // check for an existing record
→ if no match:
   create_contact(
     accountId=<contact-capable account>,
     displayName=fromName,
     email=fromEmail
   )
```

When picking which account to store the new contact in, prefer the
same account that received the email (consistent persona), or ask the
user.

### Bulk import

There is no bulk-create tool. Call `create_contact` once per record;
use the per-call response to detect duplicates.

## Pitfalls

- **Provider quirks**: Google's People API normalizes phone numbers
  and email types differently than Graph; round-tripping a contact
  between providers can change formatting.
- **`displayName` only**: when only `displayName` is provided, some
  providers (Google) parse it into given/family name heuristically.
  Pass `givenName`/`surname` explicitly when you have them.
- **Duplicate detection** is your responsibility — providers don't
  reject duplicates on create.
