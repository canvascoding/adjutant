# Configuration

## Overview

Adjutant uses JSON configuration files for accounts, routing, and telemetry settings. Configuration supports environment variables and encrypted sections.

## Configuration Location

Adjutant stores all user-specific data in a consistent location:

### Windows
```
%LOCALAPPDATA%\Adjutant\
├── appsettings.json          # Main configuration file
├── msal_cache_*.bin          # M365/Outlook.com token caches (encrypted)
└── logs\                     # Server logs
    └── adjutant-*.log
```

### Linux/macOS
```
~/.local/share/Adjutant/
├── appsettings.json          # Main configuration file
└── logs/                     # Server logs
    └── adjutant-*.log
~/.credentials/adjutant/  # Google token storage
└── {accountId}/
```

### Configuration Loading Priority

1. **Environment Variable Override**: Set `ADJUTANT_CONFIG` to specify a custom config directory or file path
2. **User Data Directory**: `%LOCALAPPDATA%\Adjutant\appsettings.json` (Windows) or `~/.local/share/Adjutant/appsettings.json` (Linux/macOS)
3. **Application Directory** (fallback for development): `appsettings.json` in the same directory as the executable

The HTTP server reads both files, layered: the application-directory copy supplies shipped
defaults, and the data-directory file is applied over it. The data-directory file is watched for
changes even before it exists, so on a first run the admin console's first save creates it and
takes effect without a restart. Environment variables apply over both.

**Listening address.** In order of precedence: a `Kestrel:Endpoints` section (in the
data-directory `appsettings.json`, or as `ADJUTANT_Kestrel__Endpoints__Http__Url`), then
`ASPNETCORE_URLS` / `--urls`, then `ASPNETCORE_HTTP_PORTS`. The Docker image sets
`ASPNETCORE_URLS=http://+:8080`. With none of these, the server listens on
`http://localhost:8080`, reachable from the same machine only.

### Environment Variable Override

To use a custom configuration location:
```bash
# Point to a directory containing appsettings.json
set ADJUTANT_CONFIG=C:\MyConfig\Adjutant

# Or point directly to a config file
set ADJUTANT_CONFIG=C:\MyConfig\my-calendar-config.json
```

### Additional Environment Variable Overrides

Configuration is loaded with `AddEnvironmentVariables("ADJUTANT_")`, so any setting can be
overridden by an environment variable built from its full configuration path:

- Prefix with `ADJUTANT_`.
- Separate each level of nesting with a double underscore (`__`).
- **Include the top-level section name.** The prefix replaces nothing but itself, so a setting
  inside the `Adjutant` section still needs `Adjutant` in the variable name.

```bash
# Adjutant:ExternalBaseUrl
export ADJUTANT_Adjutant__ExternalBaseUrl="https://example.ts.net"

# Adjutant:Mcp:RequireApiKey
export ADJUTANT_Adjutant__Mcp__RequireApiKey=false

# AdminAuth:Providers:google:ClientId  (AdminAuth is its own top-level section)
export ADJUTANT_AdminAuth__Providers__google__ClientId="...apps.googleusercontent.com"
```

Note that `Program.cs` calls `Configuration.Sources.Clear()` before registering its sources, so
the ASP.NET Core default providers are not present. Unprefixed variables such as
`Adjutant__ExternalBaseUrl` are never read.

A few settings are read directly with `Environment.GetEnvironmentVariable` rather than through
the configuration system, and so are named exactly as written: `ADJUTANT_CONFIG`,
`ADJUTANT_MCP_KEY`, `ADJUTANT_MCP_KEY_OWNER`, and `ADJUTANT_ADMIN_TOKEN`.

## Complete Configuration Example

```json
{
  "Adjutant": {
    "Accounts": [
      {
        "Id": "work-account",
        "DisplayName": "Work Account",
        "Provider": "microsoft365",
        "Enabled": true,
        "Priority": 1,
        "Domains": ["company.com"],
        "Permissions": {
          "emailRead": true,
          "emailDraft": false,
          "emailSend": false,
          "calendarRead": true,
          "calendarWrite": true,
          "contactsRead": true,
          "contactsWrite": false
        },
        "ProviderConfig": {
          "TenantId": "12345678-1234-1234-1234-123456789abc",
          "ClientId": "87654321-4321-4321-4321-cba987654321"
        }
      },
      {
        "Id": "consulting-work",
        "DisplayName": "Consulting Work",
        "Provider": "microsoft365",
        "Enabled": true,
        "Priority": 2,
        "Domains": ["consulting.com", "example.net"],
        "ProviderConfig": {
          "TenantId": "87654321-4321-4321-4321-123456789xyz",
          "ClientId": "87654321-4321-4321-4321-cba987654321"
        }
      },
      {
        "Id": "personal-gmail",
        "DisplayName": "Personal Gmail",
        "Provider": "google",
        "Enabled": true,
        "Priority": 3,
        "Domains": ["gmail.com"],
        "ProviderConfig": {
          "ClientId": "123456789-abcdefg.apps.googleusercontent.com",
          "ClientSecret": "GOCSPX-...",
          "UserEmail": "user@gmail.com"
        }
      },
      {
        "Id": "personal-outlook",
        "DisplayName": "Personal Outlook",
        "Provider": "outlook.com",
        "Enabled": true,
        "Priority": 4,
        "Domains": ["outlook.com", "hotmail.com"],
        "ProviderConfig": {
          "ClientId": "abcdef12-3456-7890-abcd-ef1234567890"
        }
      }
    ],
    "Router": {
      "Backend": "ollama",
      "Model": "phi3.5:3.8b",
      "Endpoint": "http://localhost:11434",
      "Temperature": 0.1,
      "MaxTokens": 500,
      "TimeoutSeconds": 10,
      "FallbackToDefault": true,
      "DefaultAccountId": "work-account"
    },
    "Telemetry": {
      "Enabled": true,
      "ServiceName": "adjutant"
    }
  }
}
```

## Account Configuration

### Microsoft 365 Accounts

**Shared App Registration Pattern** (one ClientId for multiple tenants):
```json
{
  "id": "tenant1-work",
  "provider": "microsoft365",
  "configuration": {
    "tenantId": "tenant1-id",
    "clientId": "shared-multi-tenant-client-id",
    "scopes": ["Mail.Read", "Mail.Send", "Calendars.ReadWrite", "Contacts.ReadWrite"]
  }
}
```

**Per-Tenant App Registration Pattern** (different ClientId per tenant):
```json
{
  "id": "tenant1-work",
  "provider": "microsoft365",
  "configuration": {
    "tenantId": "tenant1-id",
    "clientId": "tenant1-specific-client-id",
    "scopes": ["Mail.Read", "Mail.Send", "Calendars.ReadWrite", "Contacts.ReadWrite"]
  }
}
```

**Required Fields**:
- `id`: Unique account identifier (used for token cache naming)
- `displayName`: Human-readable name
- `provider`: "microsoft365"
- `tenantId`: Azure AD tenant ID
- `clientId`: App registration client ID (can be shared or unique)
- `scopes`: Required Microsoft Graph permissions

**Optional Fields**:
- `enabled` (default: true): Enable/disable account
- `priority` (default: 999): Priority for ambiguous routing decisions
- `domains`: Email domains for smart routing (e.g., ["company.com"])
- `permissions`: Per-account capability grants — see [Account Permissions](#account-permissions)

## Account Permissions

Every account carries an optional `Permissions` block controlling which MCP tools may touch it.
This is **per account, not per provider type**: two Gmail accounts have entirely independent
blocks, so one can be read-only while the other has full access.

```json
"Permissions": {
  "emailRead": true,
  "emailDraft": false,
  "emailSend": false,
  "calendarRead": false,
  "calendarWrite": false,
  "contactsRead": false,
  "contactsWrite": false
}
```

| Flag | Grants |
|---|---|
| `emailRead` | Read and manage mail: get, search, details, attachments, delete, move, mark read |
| `emailDraft` | Create, update, and delete drafts for a person to review (sending a draft needs `emailSend`) |
| `emailSend` | Send mail, including mailto unsubscribes and `send_draft` |
| `calendarRead` | List calendars and read events |
| `calendarWrite` | Create, update, delete, and respond to events |
| `contactsRead` | Read and search contacts |
| `contactsWrite` | Create, update, and delete contacts |

Notes:

- **Defaults to everything.** Omit the block, or any flag inside it, and that capability is
  granted. Configs written before this feature existed keep working unchanged.
- **Intersected with the provider.** A grant can't conjure a capability the provider lacks:
  `calendarRead` on an IMAP account is still denied, and `calendarWrite` on a read-only ICS feed
  is still denied. `list_accounts` reports the *effective* result.
- **Mailbox management sits under `emailRead`**, not `emailSend`. `emailSend` is strictly about
  putting new mail into the world on the account's behalf.
- **Drafting is its own grant.** `emailDraft` writes drafts that reach no one until a person sends
  them. To have an assistant prepare mail for review but never send it, set `emailDraft: true` and
  `emailSend: false`. Because every flag defaults to granted, a read-only block must now also set
  `emailDraft: false`.
- Both `PascalCase` and `camelCase` flag names are accepted on read; the CLI and admin UI write
  `camelCase`.

To grant an account read-only access to email and nothing else:

```json
"Permissions": {
  "emailRead": true,
  "emailDraft": false,
  "emailSend": false,
  "calendarRead": false,
  "calendarWrite": false,
  "contactsRead": false,
  "contactsWrite": false
}
```

Set them interactively with the `add-*-account` CLI commands, or in the admin web UI under
**Permissions** on the add/edit account form. `adjutant-cli list-accounts` shows each
account's effective permissions.

### Google Workspace / Gmail Accounts

**Shared OAuth Client Pattern** (one ClientId for multiple accounts):
```json
{
  "id": "personal-gmail",
  "provider": "google",
  "configuration": {
    "clientId": "shared-oauth-client-id.apps.googleusercontent.com",
    "clientSecret": "GOCSPX-shared-secret",
    "userEmail": "user1@gmail.com",
    "scopes": [
      "https://www.googleapis.com/auth/gmail.readonly",
      "https://www.googleapis.com/auth/gmail.send",
      "https://www.googleapis.com/auth/calendar",
      "https://www.googleapis.com/auth/contacts"
    ]
  }
}
```

**Per-Organization OAuth Client Pattern** (different ClientId per org):
```json
{
  "id": "workspace-org",
  "provider": "google",
  "configuration": {
    "clientId": "org-specific-id.apps.googleusercontent.com",
    "clientSecret": "GOCSPX-org-specific-secret",
    "userEmail": "user@organization.com",
    "scopes": [
      "https://www.googleapis.com/auth/gmail.readonly",
      "https://www.googleapis.com/auth/gmail.send",
      "https://www.googleapis.com/auth/calendar",
      "https://www.googleapis.com/auth/contacts"
    ]
  }
}
```

**Required Fields**:
- `id`: Unique account identifier
- `displayName`: Human-readable name
- `provider`: "google"
- `clientId`: OAuth 2.0 client ID (can be shared or unique)
- `clientSecret`: OAuth 2.0 client secret
- `userEmail`: Google account email address
- `scopes`: Required Google API permissions

### Outlook.com Accounts

```json
{
  "id": "personal-outlook",
  "provider": "outlook.com",
  "configuration": {
    "clientId": "personal-msa-app-client-id",
    "scopes": [
      "Mail.Read",
      "Mail.Send",
      "Calendars.ReadWrite"
    ]
  }
}
```

**Required Fields**:
- `id`: Unique account identifier
- `displayName`: Human-readable name
- `provider`: "outlook.com"
- `clientId`: App registration client ID (typically shared for personal accounts)
- `scopes`: Required Microsoft Graph permissions

**Note**: Outlook.com uses 'common' tenant automatically (no tenantId needed).

### IMAP/SMTP Accounts

```json
{
  "Id": "rockbot-imap",
  "DisplayName": "Rockbot Mailbox",
  "Provider": "imap",
  "Domains": ["gmail.com"],
  "ProviderConfig": {
    "imapHost": "imap.gmail.com",
    "imapPort": "993",
    "smtpHost": "smtp.gmail.com",
    "smtpPort": "587",
    "username": "rockbot@gmail.com",
    "password": "ENC:CfDJ8...",
    "inboxFolder": "INBOX",
    "sentFolder": "[Gmail]/Sent Mail",
    "trashFolder": "[Gmail]/Trash",
    "junkFolder": "[Gmail]/Spam"
  }
}
```

**Required ProviderConfig keys**: `imapHost`, `smtpHost`, `username`, `password`.

**Defaults** (Gmail-tuned but fully overridable for any IMAP host):

| Key            | Default              |
|----------------|----------------------|
| `imapPort`     | `993`                |
| `smtpPort`     | `587` (STARTTLS)     |
| `inboxFolder`  | `INBOX`              |
| `sentFolder`   | `[Gmail]/Sent Mail`  |
| `trashFolder`  | `[Gmail]/Trash`      |
| `junkFolder`   | `[Gmail]/Spam`       |
| `draftsFolder` | none: the server's SPECIAL-USE `\Drafts` folder |

`draftsFolder` names the folder the draft tools write to. Without it, the server must advertise a
SPECIAL-USE `\Drafts` folder; if it doesn't, the draft tools fail with an error naming this setting
rather than guessing a folder.

**Password storage**: `password` is encrypted at rest via ASP.NET DataProtection — values written by the admin UI or CLI are stored with an `ENC:` prefix and the keystore lives under the data directory (see `docs/security.md`). Plaintext values without the prefix are still readable, so manually-edited entries continue to work.

**Capabilities**: Email-only (read/write). Calendar and contact tools fail with a clear `NotSupportedException` for IMAP accounts; pick a different account for those operations.

For setup walkthrough including Gmail app passwords, see `docs/IMAP-SETUP.md`.

### CalDAV / CardDAV Accounts

```json
{
  "Id": "personal-icloud",
  "DisplayName": "iCloud",
  "Provider": "dav",
  "Domains": ["icloud.com", "me.com", "mac.com"],
  "ProviderConfig": {
    "preset": "icloud",
    "username": "you@icloud.com",
    "password": "ENC:CfDJ8...",
    "enableCalendar": "true",
    "enableContacts": "true"
  }
}
```

**Required ProviderConfig keys**: `username`, `password`, and at least one of `caldavUrl` / `carddavUrl` (or a preset that supplies them, e.g. `icloud`).

**Presets**: `icloud`, `icloud-cn`, `fastmail`, `nextcloud`, `generic`.

**Capabilities**: Calendar and/or contacts (read/write). Email is unsupported — pair with an IMAP account for iCloud Mail.

For Apple app-specific passwords and host allowlisting, see `docs/ICLOUD-DAV-SETUP.md`.

## Provider Records

A provider record holds the settings that many accounts share: the app registration of Microsoft
365, Outlook.com or Google, or the server of an IMAP, Exchange, DAV or ICS service. Records live in
`Adjutant:Providers`, in the same file as the accounts. An account names a record with
`ProviderId` and keeps only its own values in `ProviderConfig`. An account without `ProviderId`
uses its inline `ProviderConfig` as before.

On the HTTP server, an instance administrator manages records on the **Providers** page. A member
must choose an enabled record when they add an account. See
[Security](security.md#provider-records).

```json
{
  "Adjutant": {
    "Providers": [
      {
        "Id": "contoso-m365",
        "DisplayName": "Contoso Microsoft 365",
        "Type": "microsoft365",
        "OrganizationId": "default",
        "Enabled": true,
        "Settings": { "clientId": "87654321-...", "tenantId": "12345678-..." },
        "AllowedHosts": []
      },
      {
        "Id": "home-imap",
        "DisplayName": "Home mail server",
        "Type": "imap",
        "Enabled": true,
        "Settings": { "imapHost": "imap.example.com", "smtpHost": "smtp.example.com" },
        "AllowedHosts": ["*.example.com"]
      }
    ],
    "Accounts": [
      {
        "Id": "alice-work",
        "DisplayName": "Alice (work)",
        "Provider": "microsoft365",
        "ProviderId": "contoso-m365",
        "Owner": "alice@example.com",
        "ProviderConfig": {}
      }
    ]
  }
}
```

| Property | Meaning |
|---|---|
| `Id` | Unique ID. Lowercase letters, digits, hyphens and underscores. |
| `DisplayName` | Name in the console. |
| `Type` | `microsoft365`, `outlook.com`, `google`, `imap`, `exchange`, `dav`, `ics` or `json` (aliases are accepted). The type cannot change after the record is created. |
| `OrganizationId` | `default`. An account can use only a record of its own organization. |
| `Enabled` | `false` makes every account that uses the record inactive. |
| `Settings` | Provider-level keys, with the same names as in an account's `ProviderConfig`: `clientId`, `tenantId`, `scopes`, `imapHost`, `smtpHost`, ports, `ewsUrl`, DAV `preset`, `caldavUrl`, `carddavUrl`. Keys ignore case. |
| `ClientSecret` | Google only. Stored encrypted (`ENC:` prefix). The console never shows it again. |
| `AllowedHosts` | IMAP, Exchange, DAV and ICS only. The hosts that an account may enter itself. |

A Microsoft 365 or Outlook.com record needs `clientId` and `tenantId`. A Google record needs
`clientId` and a client secret. A URL setting other than `icsUrl` must be an HTTPS URL.

**Merge rules.** The server merges a record and an account like this:

- A key that the record sets always wins over the same key on the account.
- The account adds only its own keys, for example `username`, `password`, folder names, ports,
  `scopes`, or the JSON source and paths. Other account keys are left out.
- The account can add a host or URL key (`imapHost`, `smtpHost`, `ewsUrl`, `caldavUrl`,
  `carddavUrl`, `icsUrl`, and the DAV home-set URLs) only when the record does not set it and the
  host is allowed. A host is allowed when it matches an `AllowedHosts` entry, or when the record
  sets the same host itself. An entry is an exact host, `*.example.com` (which matches sub-domains,
  not `example.com` itself), or `*` for any host. Matching ignores case and a trailing dot.
- A DAV account can choose its own `preset` only when the record sets none. The service URLs that
  the preset implies must pass the same host rule.
- When the account sets a host that is not allowed, the account is inactive. The console and the
  REST API refuse to save such an account.

`AllowedHosts` does not replace the network guard. A host that resolves to a private address must
also be on [`Adjutant:Network:AllowedPrivateHosts`](#private-network-hosts).

**Inactive accounts.** When the record is missing, disabled, of another type, or in another
organization, or its secret cannot be decrypted, every account that uses it is inactive. The
server loads the account without provider settings. `list_accounts` reports its `status` as
`providerUnavailable`, and the console shows the reason on the account card.

**One-time upgrade.** The first start of an HTTP server with provider records moves existing
OAuth accounts to records:

- It groups the Microsoft 365, Outlook.com and Google accounts that have no `ProviderId` by
  organization, type, tenant ID and client ID (and, for Google, client secret).
- Each group gets a new record (for example `microsoft365`, `outlook-com-2`, named "Microsoft 365
  (from existing accounts)"), or reuses an enabled record with exactly the same settings.
- The accounts get `ProviderId`. They keep their inline settings, so an older version still works
  after a downgrade.
- Before it writes, the server copies the file to `appsettings.json.bak-<yyyyMMddHHmmss>` next to
  it.
- It then sets `Adjutant:ProviderRecordsMigrated` to `true`, and never runs again. A file that this
  version creates gets the marker at once.
- When the file is read-only (for example a Kubernetes ConfigMap), the server logs one warning,
  changes nothing, and tries again at the next start. The accounts keep working with their own
  settings.

Accounts without an inline client ID, and Google accounts without an inline client secret, stay as
they are.

**Admin REST API.** `GET /admin/providers` lists the records, with `hasClientSecret` in place of
the secret. It returns `403` to anyone who is not an instance administrator. `POST
/admin/accounts` and `PUT /admin/accounts/{id}` accept `ProviderId`. On `PUT`, a missing or `null`
`ProviderId` keeps the current link, and an empty string removes it.

**CLI.** The CLI reads `Adjutant:Providers` and merges records as the server does. `list-accounts`
has a **Provider Record** column, and shows an account with an unusable record as inactive.
`test-account` and `reauth` follow the record, and stop with an error when the record cannot be
used. `remove-account` still removes such an account, and offers to clear the token caches that
exist on the machine. When an `add-*-account` command replaces an
account that uses a record, the account keeps the record only when the record would not change or
refuse any of the new values. Otherwise the CLI prints a warning, drops the link, and the account
uses the values that you entered.

## Router Configuration

### Ollama (Local)

```json
{
  "router": {
    "backend": "ollama",
    "model": "phi3.5:3.8b",
    "endpoint": "http://localhost:11434",
    "temperature": 0.1,
    "maxTokens": 500,
    "timeoutSeconds": 10,
    "fallbackToDefault": true,
    "defaultAccountId": "work-account"
  }
}
```

### OpenAI

```json
{
  "router": {
    "backend": "openai",
    "model": "gpt-4o-mini",
    "apiKey": "sk-...",
    "temperature": 0.1,
    "maxTokens": 500,
    "timeoutSeconds": 10
  }
}
```

**Environment Variable**: `ADJUTANT_Router__ApiKey=sk-...`

### Anthropic

```json
{
  "router": {
    "backend": "anthropic",
    "model": "claude-3-haiku-20240307",
    "apiKey": "sk-ant-...",
    "temperature": 0.1,
    "maxTokens": 500,
    "timeoutSeconds": 10
  }
}
```

### Azure OpenAI

```json
{
  "router": {
    "backend": "azure-openai",
    "endpoint": "https://your-resource.openai.azure.com/",
    "deploymentName": "gpt-4o-mini",
    "apiKey": "...",
    "apiVersion": "2024-02-15-preview",
    "temperature": 0.1,
    "maxTokens": 500
  }
}
```

### Custom Endpoint

```json
{
  "router": {
    "backend": "custom",
    "endpoint": "https://your-inference-server.com/v1/chat/completions",
    "apiKey": "...",
    "model": "your-model-name",
    "temperature": 0.1,
    "maxTokens": 500
  }
}
```

## OpenTelemetry Configuration

### Console Only (Development)

```json
{
  "telemetry": {
    "enabled": true,
    "serviceName": "adjutant",
    "console": {
      "enabled": true,
      "logLevel": "Debug"
    }
  }
}
```

### OTLP (Production)

```json
{
  "telemetry": {
    "enabled": true,
    "serviceName": "adjutant",
    "serviceVersion": "1.0.0",
    "otlp": {
      "enabled": true,
      "endpoint": "http://collector:4317",
      "protocol": "grpc"
    },
    "sampling": {
      "samplingRate": 0.1
    },
    "redaction": {
      "enabled": true,
      "redactEmailContent": true,
      "redactTokens": true
    }
  }
}
```

### Jaeger (Distributed Tracing)

```json
{
  "telemetry": {
    "enabled": true,
    "jaeger": {
      "enabled": true,
      "agentHost": "localhost",
      "agentPort": 6831
    }
  }
}
```

### Azure Monitor

```json
{
  "telemetry": {
    "enabled": true,
    "azureMonitor": {
      "enabled": true,
      "connectionString": "InstrumentationKey=...;IngestionEndpoint=..."
    }
  }
}
```

### Multiple Exporters

```json
{
  "telemetry": {
    "enabled": true,
    "console": { "enabled": true },
    "otlp": { "enabled": true, "endpoint": "http://localhost:4317" },
    "jaeger": { "enabled": true, "agentHost": "localhost", "agentPort": 6831 }
  }
}
```

## Security Considerations

### MCP Endpoint API Keys (HTTP server)

The HTTP server's MCP and attachment endpoints require an API key. Requests must carry it as
either header:

```
Authorization: Bearer cmcp_...
X-Api-Key: cmcp_...
```

Keys are stored in `mcp-keys.json` in the data directory, hashed with SHA-256 — the secret
itself is shown once and is not recoverable, so a leaked key file yields no working credentials.

**First start**: if no key exists, the server generates one and writes it to the log at
`Warning` level. Copy it from the log; it is never printed again.

```
====================================================================
No MCP API key was configured, so one has been generated for you.
Copy it now - it is hashed at rest and will never be shown again.
    MCP API key: <MCP_API_KEY>
    Key id:      k_RpvfwHMWyRk
====================================================================
```

**Supplying your own key** — useful for Kubernetes Secrets and docker-compose, where the key
should come from the deployment rather than the data volume:

```bash
export ADJUTANT_MCP_KEY="your-key-here"
```

An environment key is never written to `mcp-keys.json`. Rotate it by changing the environment
variable. Setting it suppresses first-start key generation. Set `ADJUTANT_MCP_KEY_OWNER` to an
allow-listed sign-in email to let the key use that person's accounts. An environment key without
an owner reaches legacy shared accounts. A key with an owner reaches legacy shared accounts only
while the owner is an enabled instance administrator (see
[MCP account scoping](security.md#mcp-account-scoping)).

**Managing keys**: use **MCP Access** in the admin console (earlier versions called it
**MCP Keys**; the old `/admin/ui/keys` address still opens it). Create one key per client so any of
them can be revoked without disturbing the others; the console shows the key once at creation,
along with a ready-to-paste snippet for Claude Code, VS Code, `mcp-remote`, or curl. Revoking
takes effect immediately, and revoked keys are kept in the list for the record.

**Account scope**: choose **All accounts available to you, including accounts added later** or **Selected accounts**
when you create a key. To change a key's scope in the console, create a replacement and revoke
the old key. In `mcp-keys.json`, the optional `allowedAccounts` array contains account IDs. A missing
or empty array gives access to all accounts available to the key's owner. See [MCP account scoping](security.md#mcp-account-scoping).

**Key lifetime**: each new key gets a lifetime of 30, 90, 180 or 365 days, or **No expiry**; the
console defaults to 90 days. An expired key is refused from the moment in its `expiresUtc`, and
the server logs a warning naming it (at most every five minutes per key), so an agent that
suddenly gets `401` can be traced. The **Expires** column shows the date, a warning badge in the
last 14 days, and "expired" afterwards. Choose **No expiry** for a headless agent where losing
access unnoticed would be worse than a long-lived key. Keys created before expiry existed, the
first-start key and the `ADJUTANT_MCP_KEY` environment key never expire. If every key in the
file has expired and no environment key is set, the next start generates and logs a fresh key, as
on first start.

Keys can also be edited directly in `mcp-keys.json`, though that file is read once at startup so
a hand edit needs a restart. Adding a `"revokedUtc"` timestamp disables a key while keeping it
for audit; deleting the entry removes it outright. Removing `"expiresUtc"` makes a key never
expire. Removing every entry makes the server generate a fresh key on the next start and log it.

```json
{
  "keys": [
    {
      "id": "k_RpvfwHMWyRk",
      "label": "Auto-generated at first start",
      "hash": "PL1PNhJdllsgh4Rb0CnMFJCMQhNYpo/IoaO0nuExcAk=",
      "createdUtc": "2026-08-28T04:43:13.1580083+00:00",
      "revokedUtc": "2026-09-01T12:00:00.0000000+00:00"
    },
    {
      "id": "k_Xq3mN8vLpT0",
      "label": "Claude Desktop - laptop",
      "hash": "3n0dVJ0Hn8PqQ1m0JxV1oE8mHq9Wk7Z2cX4yT6bR5aE=",
      "createdUtc": "2026-11-07T18:00:00.0000000+00:00",
      "expiresUtc": "2027-02-05T18:00:00.0000000+00:00"
    }
  ]
}
```

**Settings**:

| Setting | Default | Effect |
|---|---|---|
| `Adjutant:Mcp:RequireApiKey` | `true` | When `false`, anonymous MCP and attachment requests can reach legacy shared accounts and attachments. |

```json
{
  "Adjutant": {
    "Mcp": { "RequireApiKey": false }
  }
}
```

Only disable enforcement when the server is confined to a private network. Never expose the
server publicly — including via a Tailscale Funnel endpoint — with enforcement off.

**Transport**: a key is only as private as the channel carrying it. If
`Adjutant:ExternalBaseUrl` is set to a non-loopback `http://` URL while key enforcement is
on, the server refuses to start rather than leak keys in clear text. Terminate TLS in front of
the server (a Tailscale Funnel endpoint already does).

The `/health` and `/health/ready` probes stay anonymous, and the `/admin` API continues to use
the admin token (`ADJUTANT_ADMIN_TOKEN`, or the one generated at first start); see
[The admin token](#the-admin-token) and [Security](security.md).

#### Connecting a client

The MCP endpoint is the server root (`/`), so the URL is just the server's base address.

**Claude Code**:

```bash
claude mcp add --transport http adjutant https://your-server.example.com/ \
  --header "Authorization: Bearer cmcp_..."
```

**VS Code** (`.vscode/mcp.json`):

```json
{
  "servers": {
    "adjutant": {
      "type": "http",
      "url": "https://your-server.example.com/",
      "headers": { "Authorization": "Bearer cmcp_..." }
    }
  }
}
```

**Any client without custom-header support** can use the `mcp-remote` bridge:

```json
{
  "mcpServers": {
    "adjutant": {
      "command": "npx",
      "args": [
        "-y", "mcp-remote", "https://your-server.example.com/",
        "--header", "Authorization: Bearer cmcp_..."
      ]
    }
  }
}
```

Client support for remote MCP servers and custom headers varies and changes quickly — check
your client's own documentation if these shapes don't match what it expects.

**Troubleshooting a 401**: the response body names the accepted headers, and the server logs
`Rejected MCP request with an invalid API key` at `Warning` level with the request path and
remote IP. A missing header produces the same 401 but no log entry, since an unauthenticated
probe is not treated as a failure.

### MCP OAuth (HTTP server)

MCP clients can also connect with OAuth, the MCP authorization spec, instead of a key. You add
the server's URL to the client, a browser opens, you sign in to the admin console with Google or
Microsoft, approve the client on a consent page, and the client is connected. Claude Code,
Claude Desktop / claude.ai custom connectors and VS Code all work this way. API keys keep working
alongside it, and remain the way to connect headless agents.

**When it's offered**: OAuth is on by default but only offered while at least one admin
sign-in provider is configured (see [Admin Console Sign-In](#admin-console-sign-in-http-server)),
because the browser sign-in is the console's. Configuring the first provider in the console turns
it on without a restart. Until then the server behaves exactly as with keys only: the OAuth
endpoints answer `404` and the `401` from the MCP endpoint carries no OAuth pointer.

**Who can approve a client**: anyone on `AdminAuth:AllowedEmails` who is not disabled, signed in
with Google or Microsoft. A member can grant only their own accounts. An instance administrator can
also grant legacy shared accounts. A break-glass admin-token login can't approve clients (except in
Development). Every MCP request with an OAuth token re-checks that its owner is still on the
allow-list, not disabled, and with the same bound provider account. So removing or disabling
someone cuts their connected apps off immediately.

**Connecting a client**, e.g. Claude Code:

```bash
claude mcp add --transport http adjutant https://your-server.example.com/
```

Then follow the sign-in prompt and choose the accounts on the consent page. To change the scope,
disconnect the app and approve it again. For a claude.ai or Claude Desktop custom connector, add the
same URL as a connector. **Those connectors call from Anthropic's cloud, so the server must be
reachable from the internet** (for example through a Tailscale Funnel endpoint); clients running on
your own machine only need to reach it from there.

**Connected apps**: **MCP Access** in the admin console lists every app that can still reach the
server through OAuth: its name (marked verified when it comes from a client ID metadata document,
with the publishing host), where it redirects, who approved it, when, and when it last renewed its
access (about hourly while in use). **Disconnect** revokes your approvals and tokens for the app;
its next request with them fails, and using it again means connecting and approving it again.
People who connected the same app keep their access. An instance administrator (by role, or a
session signed in with the admin token) sees every user's apps. **Disconnect for all users**
revokes the app for everyone, and **Disconnect for me** revokes only the administrator's own
approval. An app that stops
refreshing drops off the list once its 14-day refresh token runs out.

**Settings**:

| Setting | Default | Effect |
|---|---|---|
| `Adjutant:Mcp:EnableOAuth` | `true` | When `false`, OAuth is never offered and existing OAuth tokens stop working. Keys are unaffected. |
| `Adjutant:Mcp:SigningCertificate` | (generated) | Base64 PKCS#12 certificate, with private key and no password, that signs OAuth tokens. |
| `Adjutant:Mcp:EncryptionCertificate` | (generated) | Base64 PKCS#12 certificate, with private key and no password, that encrypts OAuth tokens. Set both or neither. |

`Adjutant:ExternalBaseUrl`, when set, is the OAuth issuer and the MCP resource URI; otherwise
both come from the request (after forwarded headers). Restart after changing it.

**Storage**: registered clients, approvals and refresh tokens live in `identity.db` (SQLite) in
the data directory, and the generated signing keys in `oauth-keys/`, encrypted with the server's
DataProtection keyring. **Keep the data directory on a local disk or a block volume** (a Docker
volume, or a Kubernetes `ReadWriteOnce` volume such as Longhorn, local-path or a cloud disk). Do
not put it on a network file share (NFS, SMB, Azure Files, or a `ReadWriteMany` volume):
SQLite's file locking is unreliable there. Deleting `identity.db` or `oauth-keys/` is safe; it only
means connected apps have to sign in again.

**Tokens**: access tokens last 1 hour; refresh tokens 14 days and rotate on each use. Clients
register themselves, either with a client ID metadata document (an HTTPS URL as `client_id`) or
with dynamic client registration at `/connect/register` (rate limited to 10 per address per hour;
clients never used are deleted after a day).

### Admin Console Sign-In (HTTP server)

The Blazor admin console at `/admin/ui` can be protected by OIDC sign-in with Google or
Microsoft, restricted to an allow-list of verified email addresses. Configuration lives in a
top-level `AdminAuth` section — a sibling of `Adjutant`, not a child of it.

```json
{
  "AdminAuth": {
    "AllowedEmails": ["someone@example.com", "@example.com"],
    "AllowTokenLogin": null,
    "Providers": {
      "google": {
        "Authority": "https://accounts.google.com",
        "ClientId": "....apps.googleusercontent.com",
        "ClientSecret": "GOCSPX-..."
      },
      "microsoft": {
        "Authority": "https://login.microsoftonline.com/common/v2.0",
        "ClientId": "...",
        "ClientSecret": "..."
      }
    }
  }
}
```

A provider is offered only when `Authority`, `ClientId`, and `ClientSecret` are all present;
partial configuration is treated as absent so a half-finished setup fails closed. Because the
config file is loaded with `reloadOnChange`, adding a provider takes effect without restarting
the server.

**Allow-list entries**: an exact address matches only itself; an entry beginning with `@`
matches every address in that domain. Matching ignores case and surrounding whitespace.
`@example.com` does not match `@notexample.com` or `@mail.example.com`.

| Setting | Default | Effect |
|---|---|---|
| `AdminAuth:AllowedEmails` | empty | Who may sign in. Empty means unclaimed — see below. Manage it on the **Users** page, which also sets each user's role. |
| `AdminAuth:AllowTokenLogin` | `null` | `null` resolves to `false` while the server has a reachable instance administrator, and `true` otherwise. A reachable instance administrator is enabled, on the allow-list, and has signed in (recorded in `admin-users.json`) through a provider that is still configured. A member's sign-in does not count. Configuring a provider is not enough on its own, and removing every provider brings the token back. Exception: with no admin token set, outside Development, the token form is hidden as soon as a provider is configured, because it would accept any input. Set explicitly to override. |
| `AdminAuth:Providers:<scheme>` | absent | `google` and `microsoft` are the recognized schemes. |

#### Registering the redirect URI

Each operator creates their own OAuth client; nothing is shipped with the product. Step-by-step
walkthroughs: [Google](GOOGLE-SETUP.md#admin-console-sign-in-client-http-server) and
[Microsoft Entra](M365-SETUP.md#admin-console-sign-in-app-http-server). The redirect URI to
register with the provider is:

```
<ExternalBaseUrl>/admin/auth/signin/google
<ExternalBaseUrl>/admin/auth/signin/microsoft
```

Set `Adjutant:ExternalBaseUrl` to the server's public origin (for a Tailscale Funnel
endpoint, `https://<machine>.<tailnet>.ts.net`). When it is set, it is used verbatim as the
redirect URI for both the authorization request and the token exchange, which is what keeps the
value stable behind a TLS-terminating proxy. When it is not set, the URI is derived from the
request instead.

A Google client left in **Testing** mode is sufficient — add the allowed addresses as test
users. Console sign-in requests only `openid email profile` and never offline access, so
Testing mode's 7-day refresh-token expiry does not apply. (This is a separate OAuth client from
the one used for mailbox access, which *does* need offline access.)

#### First run: claiming the server

While `AllowedEmails` is empty the server is unclaimed. Each start issues a one-time claim code,
logs it, and writes it to `admin-claim-code.txt` in the data directory:

```
====================================================================
No admin console allow-list is configured yet.
Sign in with a provider, then enter this code to claim the server:
    Claim code: MFCB-2K6G-3E72-9EP7
====================================================================
```

Sign in with a provider; because no allow-list exists yet, you are sent to a claim page instead
of the console. Entering the code adds your verified address to `AllowedEmails`, records you in
`admin-users.json` as an instance administrator, and signs you in. The code is then spent. Because
the server now has a reachable instance administrator, `AllowTokenLogin` resolves to `false` from
then on, and any open token session ends.

The code on its own grants nothing — it is only accepted alongside an identity a provider has
already verified. Codes are case-insensitive and the dashes are optional.

#### The admin token

The admin token is the credential for the admin REST API (`/admin/*`) and, while token login is
allowed, for the console login page. There is always one:

- **Configured:** `ADJUTANT_ADMIN_TOKEN` (or `Adjutant:AdminToken` in `appsettings.json`). A
  configured token always wins, and a change to `Adjutant:AdminToken` applies without a restart.
- **Generated:** with none configured, the server generates a token at first start, stores only
  its SHA-256 in `admin-token.json` in the data directory, and prints it once in the startup log:

```
====================================================================
No admin token was configured, so one has been generated for you.
Copy it now - it is hashed at rest and will never be shown again.
    Admin token: adjadm_...
====================================================================
```

The token line goes to standard output only. With Docker, read it with
`docker compose logs adjutant`; on Kubernetes, `kubectl logs`. It is not written to the log files
in `{data}/logs` or sent to an OpenTelemetry exporter; those show a placeholder.

If you lose it, delete `admin-token.json` from the data directory and restart for a new one, or set
`ADJUTANT_ADMIN_TOKEN`. Either way, console sessions opened with the old token end. Setting a
token also deletes `admin-token.json` at the next start. If you later remove the configured token,
restart: a new token is generated only at startup, and until then the admin API accepts none.
There is no mode that runs the admin API without a token.

#### Bootstrapping with no provider yet

There is a chicken-and-egg problem: configuring a provider through the console requires signing
in. The admin token is the way through it, and it is available as a login until a provider
sign-in has actually worked:

1. Sign in with the admin token: `ADJUTANT_ADMIN_TOKEN` if you set one, otherwise the token
   printed in the startup log (see above).
2. Go to **Settings → Sign-in providers**. The page shows the exact redirect URI to register
   with the provider, built from `ExternalBaseUrl`.
3. Paste in the Authority, Client ID, and Client secret, and save. It takes effect immediately —
   no restart.
4. Sign out and sign in with the provider. If the provider is misconfigured (for example the
   client secret's ID was pasted instead of its value), the token field is still on the login
   page: sign back in with the token and fix the provider. Token login turns itself off as soon
   as an instance administrator has signed in with a provider (the claim makes the claimant one),
   unless you override it on the same page.

Replacing a provider counts as starting over: a sign-in recorded through a provider that has
since been removed does not turn token login off.

Accounts and MCP keys that you create in a token session have no owner. They are in the legacy
shared scope, which members cannot reach. Give such an account to a user with **Assign owner** on
**All accounts** (see [Console roles](security.md#console-roles)).

Token login is never offered to a request that arrives through Tailscale Funnel, so these steps
must be done from inside the tailnet. See [Public access](PUBLIC-ACCESS.md).

If token login is already off and a provider stops working, there are two ways back in, both
needing access to the host: set `"AllowTokenLogin": true` in the `AdminAuth` section of
`appsettings.json` and restart, or delete `admin-users.json` from the data directory and
restart. Deleting `admin-users.json` clears every user's subject binding, so the next sign-in of
each user binds again. Roles and disable flags are kept: the server restores them from
`admin-users.roles.json` next to it, and does not run the one-time role upgrade again.

`AdminAuth:Providers` can equally be set by editing `appsettings.json` or via environment
variables (`ADJUTANT_AdminAuth__Providers__google__ClientId=...`); the console writes the
same settings.

A client secret entered through the console is encrypted with DataProtection before being
written, using the keyring in the data directory — the same mechanism that protects IMAP
passwords. A secret set by hand or supplied through an environment variable stays plaintext and
keeps working, so both forms are valid. Because the encryption is tied to that keyring, losing
`{data}/keys` means re-entering the secret.

#### What is enforced at sign-in

- The provider must supply an email address.
- If the provider states `email_verified`, it must be true. Google states it; Entra generally
  does not, and an absent claim is not treated as a failure — refusing on absence would lock
  Entra out entirely.
- The address must match the allow-list.
- The provider's subject identifier is bound on first sign-in and must match on later ones. An
  email address is not a permanent identifier, so this is what stops a reassigned address from
  inheriting console access. Clear it by removing the user from `admin-users.json`.
- The provider's authority (its `Authority` setting) is bound on first sign-in too, and must match
  on later ones. The comparison ignores surrounding spaces, a trailing slash and the case of the
  scheme and the host. If you move a provider to a different authority, remove the `authority`
  value of its users in `admin-users.json` and restart; otherwise their sign-ins are refused.

#### Managing users

An instance administrator manages users on the **Users** page (it replaced the allow-list on
**Settings**). See [Console roles](security.md#console-roles) for what each role can do.

- **Add** an address or `@example.com`. A new address is a member. You can set the role before the
  first sign-in. A whole-domain entry lets in every address of the domain as members.
- **Role**: Member or Instance administrator.
- **Disable** stops the user's sign-in, console session, MCP API keys, OAuth tokens and attachment
  links, and makes the user's accounts inactive. It revokes nothing, so **Enable** restores it.
- **Remove** takes the entry off the allow-list. Every user who can no longer sign in becomes a
  member and loses their MCP API keys and their connected-app approvals. Their record in
  `admin-users.json` stays, with the subject binding, so an address that is added again must sign
  in with the same provider account. The console cannot reset a binding: when an address passes to
  a new person, remove its record from `admin-users.json` on the host and restart. Their accounts
  stay.

A change takes effect on the user's next request. An open console page ends within about a
minute. No restart is needed. The page refuses a change that would leave no instance administrator
who can sign in while `AllowTokenLogin` is `false`.

`admin-users.json` has a `Version` field and, for each user, `Role`, `OrganizationId` and
`Enabled`. An older build ignores these fields, so it can still read the file. It then treats
every allow-listed address as a full administrator again, does not know about disabled users, and
writes the file again without them. The roles and disable flags are also written to
`admin-users.roles.json`, which older builds do not touch. When a version with roles starts and
finds a user store without its `Version` (after a downgrade, or after the file was removed), it
restores the roles and disable flags from that file. A user that the older build removed is not
added back. Back up both files together.

#### Session cookie and rate limits

`Adjutant:ExternalBaseUrl` also drives session cookie hardening: an HTTPS origin gets a
`Secure`, `__Host-`-prefixed cookie, while plain HTTP keeps a normal one so local development
works. Switching that setting between HTTP and HTTPS renames the cookie and signs everyone out
once.

Sign-in is limited to 10 requests per minute per client address and the MCP endpoint to 240 per
minute per key. Neither is configurable today. See
[Security](security.md#rate-limiting).

### Draft Marker

Drafts that an assistant creates (`create_draft`, `create_response_draft`) are tagged so a person
can see them together: a category on Microsoft 365, Outlook.com and Exchange, a label on Gmail, and
a keyword (`$` plus the name) on IMAP. The marker is never written as a header, because headers
travel with the sent mail.

```json
{
  "Adjutant": {
    "Drafts": {
      "MarkerName": "Adjutant"
    }
  }
}
```

```bash
export ADJUTANT_Adjutant__Drafts__MarkerName="Assistant"
```

The default is `Adjutant`. An empty value turns the marker off.

### Private Network Hosts

Adjutant connects only to public addresses by default. This applies to the CalDAV/CardDAV, ICS,
Exchange (EWS), IMAP and SMTP servers of your accounts, and to one-click unsubscribe links. If a
host resolves to a loopback, private, link-local, carrier-grade NAT (Tailscale) or other reserved
address, the connection fails with a message like this (the server log records the addresses the
host resolved to):

```text
Connection blocked: the host resolves to a private or reserved address. To allow it, add the host to Adjutant:Network:AllowedPrivateHosts. Host: 'nextcloud.lan'.
```

To use a server on your own network, add it to `Adjutant:Network:AllowedPrivateHosts`:

```json
{
  "Adjutant": {
    "Network": {
      "AllowedPrivateHosts": ["nextcloud.lan", "192.168.1.0/24", "10.0.0.5", "fd00::/8"]
    }
  }
}
```

```bash
export ADJUTANT_Adjutant__Network__AllowedPrivateHosts__0="nextcloud.lan"
```

- A **host name** entry matches the host in the account settings (not case-sensitive). That host
  may then connect to any address it resolves to.
- An **IP address** or **CIDR network** entry (IPv4 or IPv6) allows that address or range. Write
  the network address of a CIDR range, for example `192.168.1.0/24`, not `192.168.1.5/24`.

The server reads the list on each new connection, so a change applies to new connections without a
restart. Removing an entry does not close open connections. An open IMAP or SMTP connection stays
until the account changes or the server restarts. The
guarded connections do not use an HTTP proxy, because the guard must check the real target. The
OAuth client metadata fetch and one-click unsubscribe links always stay public-only, because an
outside party picks those URLs. The CLI probe commands
(`add-*-account`, `test-account`) do not use the guard. See
[Security](security.md#outbound-connections-ssrf).

A [provider record's](#provider-records) `AllowedHosts` decides which hosts a user may enter on an
account. It does not change this list. A private host must be on both lists.

### Sensitive Data Protection

**DO NOT store in appsettings.json**:
- API keys
- Client secrets
- Access tokens
- Refresh tokens

**Use environment variables instead**:
```bash
export ADJUTANT_Router__ApiKey="sk-..."
export ADJUTANT_Adjutant__Accounts__0__ProviderConfig__clientSecret="GOCSPX-..."
```

**Or use encrypted configuration sections** (future enhancement):
```json
{
  "router": {
    "apiKey": "encrypted:AQAAANCMnd8BFd..."
  }
}
```

### Token Storage

**Never store tokens in configuration files!**

Tokens are stored separately:
- **Microsoft**: `%LOCALAPPDATA%/Adjutant/msal_cache_{accountId}.bin` (encrypted)
- **Google**: `~/.credentials/adjutant/{accountId}/` (JSON files)

See [Authentication](authentication.md#per-account-token-storage) for details.

## Configuration Validation

On startup, Adjutant validates:

1. **Required fields**: All required account fields present
2. **Unique IDs**: No duplicate account IDs
3. **Valid providers**: Provider must be "microsoft365", "outlook.com", "google", "imap",
   "dav", "exchange" (on-premises EWS), "ics" or "json"
4. **Router backend**: Supported backend type
5. **Telemetry settings**: Valid exporter configurations

Validation errors prevent server startup with clear error messages.

## Dynamic Configuration Updates

**Not supported in v1.0**. Configuration changes require server restart.

**Future enhancement**: Watch for configuration file changes and reload accounts dynamically.
