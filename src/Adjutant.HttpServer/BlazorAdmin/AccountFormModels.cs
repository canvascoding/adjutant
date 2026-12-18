using System.ComponentModel.DataAnnotations;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Providers.Dav;
using Adjutant.Core.Security;
using Adjutant.Core.Services;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>
/// Base form model with common fields across all providers.
/// </summary>
public abstract class AccountFormBase
{
    [Required(ErrorMessage = "Display name is required.")]
    public string DisplayName { get; set; } = "";

    public string? Owner { get; set; }

    public string OrganizationId { get; set; } = AccountInfo.DefaultOrganizationId;

    public string Domains { get; set; } = "";

    public bool Enabled { get; set; } = true;

    public int Priority { get; set; } = 0;

    // Per-capability grants. All default to true so an unmodified form keeps the historical
    // "account can do everything its provider supports" behaviour.
    public bool EmailRead { get; set; } = true;
    public bool EmailDraft { get; set; } = true;
    public bool EmailSend { get; set; } = true;
    public bool CalendarRead { get; set; } = true;
    public bool CalendarWrite { get; set; } = true;
    public bool ContactsRead { get; set; } = true;
    public bool ContactsWrite { get; set; } = true;

    /// <summary>
    /// The provider record that the account uses, or empty when the provider settings are
    /// entered in the form.
    /// </summary>
    public string ProviderId { get; set; } = "";

    /// <summary>
    /// The record that <see cref="ProviderId"/> names. The page sets it when the choice changes.
    /// While it is set, the form hides the fields that the record supplies and stores only the
    /// account's own values.
    /// </summary>
    public ProviderDefinition? SelectedProvider { get; set; }

    public bool UsesProviderRecord => SelectedProvider is not null;

    /// <summary>True when the selected record sets <paramref name="key"/>, so the form hides that field.</summary>
    public bool IsSetByProvider(string key) =>
        SelectedProvider is not null &&
        SelectedProvider.Settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value);

    /// <summary>
    /// True when the selected DAV record fixes the service URL for <paramref name="key"/>
    /// (<c>caldavUrl</c> or <c>carddavUrl</c>), by the URL itself or by a preset with fixed endpoints.
    /// </summary>
    public bool IsDavUrlSetByProvider(string key)
    {
        if (SelectedProvider is null)
            return false;
        var settings = new Dictionary<string, string>(SelectedProvider.Settings, StringComparer.OrdinalIgnoreCase);
        if (settings.ContainsKey("preset"))
            DavHostPolicy.ApplyPreset(null, settings);
        return settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value);
    }

    /// <summary>
    /// The account with the selected record merged in, as the registry will load it. Used to
    /// validate the form and to decide which permission toggles apply.
    /// </summary>
    public AccountInfo ToEffectiveAccountInfo(PasswordProtector? passwordProtector = null)
    {
        var account = ToAccountInfo(passwordProtector);
        return SelectedProvider is null
            ? account
            : account.WithProviderConfig(EffectiveProviderConfig.Merge(account.ProviderConfig, SelectedProvider, out _));
    }

    /// <summary>The stored ProviderId: null when the form has none.</summary>
    protected string? StoredProviderId => string.IsNullOrWhiteSpace(ProviderId) ? null : ProviderId.Trim();

    public List<string> ParseDomains() =>
        Domains.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>Builds the account this form describes. Used both to save and, via
    /// <see cref="ProviderCapabilities"/>, to decide which permission toggles are meaningful.</summary>
    public abstract AccountInfo ToAccountInfo(PasswordProtector? passwordProtector = null);

    public AccountPermissions ToPermissions() => new()
    {
        EmailRead = EmailRead,
        EmailDraft = EmailDraft,
        EmailSend = EmailSend,
        CalendarRead = CalendarRead,
        CalendarWrite = CalendarWrite,
        ContactsRead = ContactsRead,
        ContactsWrite = ContactsWrite
    };

    public void LoadPermissions(AccountPermissions permissions)
    {
        EmailRead = permissions.EmailRead;
        EmailDraft = permissions.EmailDraft;
        EmailSend = permissions.EmailSend;
        CalendarRead = permissions.CalendarRead;
        CalendarWrite = permissions.CalendarWrite;
        ContactsRead = permissions.ContactsRead;
        ContactsWrite = permissions.ContactsWrite;
    }

    /// <summary>
    /// What the currently-selected provider (and, for JSON, the paths entered so far) can do.
    /// Toggles for capabilities the provider lacks are hidden rather than shown as dead controls.
    /// </summary>
    public IReadOnlyList<AccountCapability> ProviderCapabilities() =>
        AccountCapabilities.GetProviderCapabilities(ToEffectiveAccountInfo());

    /// <summary>True when the provider offers the capability at all.</summary>
    public bool Supports(string capability) =>
        ProviderCapabilities().Any(c => c.Name == capability);

    /// <summary>True when the provider offers the capability and it isn't read-only there.</summary>
    public bool SupportsWrite(string capability) =>
        ProviderCapabilities().Any(c => c.Name == capability && !c.ReadOnly);
}

/// <summary>
/// Form model for creating a new account (includes Id and Provider selection).
/// </summary>
public class CreateAccountFormModel : AccountFormBase, IExchangeAccountForm
{
    [Required(ErrorMessage = "Account ID is required.")]
    [RegularExpression(@"^[a-z0-9][a-z0-9\-_]*$",
        ErrorMessage = "Account ID must contain only lowercase letters, digits, hyphens, and underscores.")]
    public string Id { get; set; } = "";

    public string Provider { get; set; } = "";

    // Microsoft 365 / Outlook.com
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";

    // Google
    public string ClientSecret { get; set; } = "";

    // ICS
    public string IcsUrl { get; set; } = "";
    public int CacheTtlMinutes { get; set; } = 5;

    // JSON
    public string JsonSource { get; set; } = "local";
    public string FilePath { get; set; } = "";
    public string OneDrivePath { get; set; } = "";
    public string AuthAccountId { get; set; } = "";
    public int JsonCacheTtlMinutes { get; set; } = 15;
    /// <summary>Local path or OneDrive path for contacts, depending on JsonSource.</summary>
    public string ContactsPath { get; set; } = "";
    /// <summary>Local path or OneDrive path for emails, depending on JsonSource.</summary>
    public string EmailsPath { get; set; } = "";

    // IMAP/SMTP. Defaults are Gmail-tuned but every value is overridable.
    public string SenderAddress { get; set; } = "";
    public string ImapHost { get; set; } = ImapProviderService.DefaultImapHost;
    public int ImapPort { get; set; } = ImapProviderService.DefaultImapPort;
    public string SmtpHost { get; set; } = ImapProviderService.DefaultSmtpHost;
    public int SmtpPort { get; set; } = ImapProviderService.DefaultSmtpPort;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string InboxFolder { get; set; } = ImapProviderService.DefaultInbox;
    public string SentFolder { get; set; } = ImapProviderService.DefaultSent;
    public string TrashFolder { get; set; } = ImapProviderService.DefaultTrash;
    public string JunkFolder { get; set; } = ImapProviderService.DefaultJunk;

    /// <summary>Optional Drafts folder for the draft tools; empty uses the server's SPECIAL-USE \Drafts folder.</summary>
    public string DraftsFolder { get; set; } = "";

    // On-premises Exchange (EWS). Username and Password are shared with IMAP/DAV.
    public string EwsUrl { get; set; } = "";

    // CalDAV / CardDAV
    public void ApplyDavPresetDefaults()
    {
        var config = new Dictionary<string, string>();
        DavHostPolicy.ApplyPreset(DavPreset, config);
        CalDavUrl = config.GetValueOrDefault("caldavUrl", "");
        CardDavUrl = config.GetValueOrDefault("carddavUrl", "");
    }

    /// <summary>
    /// Sets <see cref="SelectedProvider"/> and clears the host fields that the form filled with
    /// defaults, so a default host never goes to a record that does not allow it. The user
    /// enters a host only when the record does not set one.
    /// </summary>
    public void SelectProviderRecord(ProviderDefinition? provider)
    {
        SelectedProvider = provider;
        ProviderId = provider?.Id ?? "";
        if (provider is null)
            return;

        switch (ProviderTypes.Normalize(Provider))
        {
            case ProviderTypes.Imap:
                ImapHost = "";
                SmtpHost = "";
                break;
            case ProviderTypes.Dav:
                DavPreset = provider.Settings.GetValueOrDefault("preset") ?? DavHostPolicy.PresetGeneric;
                CalDavUrl = "";
                CardDavUrl = "";
                break;
        }
    }

    public string DavPreset { get; set; } = DavHostPolicy.PresetIcloud;
    public string CalDavUrl { get; set; } = "";
    public string CardDavUrl { get; set; } = "";
    public bool EnableCalendar { get; set; } = true;
    public bool EnableContacts { get; set; } = true;

    public override AccountInfo ToAccountInfo(PasswordProtector? passwordProtector = null)
    {
        var providerConfig = BuildProviderConfig(passwordProtector);

        // With a record, the new account stores only its own values.
        if (SelectedProvider is not null)
            providerConfig = EffectiveProviderConfig.AccountOnly(providerConfig, SelectedProvider);

        return new AccountInfo
        {
            Id = Id,
            Owner = Owner,
            OrganizationId = OrganizationId,
            DisplayName = DisplayName,
            Provider = Provider,
            ProviderId = StoredProviderId,
            Domains = ParseDomains(),
            Enabled = Enabled,
            Priority = Priority,
            Permissions = ToPermissions(),
            ProviderConfig = providerConfig
        };
    }

    private Dictionary<string, string> BuildProviderConfig(PasswordProtector? passwordProtector) => Provider.ToLowerInvariant() switch
    {
        "microsoft365" => new()
        {
            ["TenantId"] = TenantId,
            ["ClientId"] = ClientId
        },
        "outlook.com" => new()
        {
            ["TenantId"] = TenantId,
            ["ClientId"] = ClientId
        },
        "google" => new()
        {
            ["ClientId"] = ClientId,
            ["ClientSecret"] = ClientSecret
        },
        "ics" => new()
        {
            ["IcsUrl"] = IcsUrl,
            ["CacheTtlMinutes"] = CacheTtlMinutes.ToString()
        },
        "json" => BuildJsonProviderConfig(),
        "imap" => BuildImapProviderConfig(passwordProtector),
        "dav" or "caldav" or "carddav" => BuildDavProviderConfig(passwordProtector),
        var p when ExchangeEwsProviderService.IsExchangeAccountType(p) =>
            ExchangeProviderConfig.Build(EwsUrl, Username, Password, passwordProtector),
        _ => []
    };

    private Dictionary<string, string> BuildDavProviderConfig(PasswordProtector? passwordProtector)
    {
        var encryptedPassword = passwordProtector is not null
            ? passwordProtector.Protect(Password)
            : Password;

        var config = new Dictionary<string, string>
        {
            ["preset"] = string.IsNullOrWhiteSpace(DavPreset) ? DavHostPolicy.PresetGeneric : DavPreset,
            ["username"] = Username,
            ["password"] = encryptedPassword,
            ["enableCalendar"] = EnableCalendar ? "true" : "false",
            ["enableContacts"] = EnableContacts ? "true" : "false"
        };

        DavHostPolicy.ApplyPreset(config["preset"], config);

        if (!string.IsNullOrWhiteSpace(CalDavUrl))
            config["caldavUrl"] = CalDavUrl;
        if (!string.IsNullOrWhiteSpace(CardDavUrl))
            config["carddavUrl"] = CardDavUrl;

        if (!EnableCalendar)
            config.Remove("caldavUrl");
        if (!EnableContacts)
            config.Remove("carddavUrl");

        return config;
    }

    private Dictionary<string, string> BuildImapProviderConfig(PasswordProtector? passwordProtector)
    {
        var encryptedPassword = passwordProtector is not null
            ? passwordProtector.Protect(Password)
            : Password;

        return new Dictionary<string, string>
        {
            ["imapHost"] = ImapHost,
            ["imapPort"] = ImapPort.ToString(),
            ["smtpHost"] = SmtpHost,
            ["smtpPort"] = SmtpPort.ToString(),
            ["username"] = Username,
            ["password"] = encryptedPassword,
            ["inboxFolder"] = InboxFolder,
            ["sentFolder"] = SentFolder,
            ["trashFolder"] = TrashFolder,
            ["junkFolder"] = JunkFolder
        }.WithOptional("draftsFolder", DraftsFolder).WithOptional("senderAddress", SenderAddress);
    }

    private Dictionary<string, string> BuildJsonProviderConfig()
    {
        var config = new Dictionary<string, string> { ["source"] = JsonSource };

        if (JsonSource == "local")
        {
            config["filePath"] = FilePath;
            if (!string.IsNullOrWhiteSpace(ContactsPath))
                config["contactsFilePath"] = ContactsPath;
            if (!string.IsNullOrWhiteSpace(EmailsPath))
                config["emailsFilePath"] = EmailsPath;
        }
        else
        {
            config["oneDrivePath"] = OneDrivePath;
            if (!string.IsNullOrWhiteSpace(AuthAccountId))
                config["authAccountId"] = AuthAccountId;
            else if (!string.IsNullOrWhiteSpace(ClientId))
                config["clientId"] = ClientId;
            if (!string.IsNullOrWhiteSpace(TenantId))
                config["tenantId"] = TenantId;
            if (!string.IsNullOrWhiteSpace(ContactsPath))
                config["contactsOneDrivePath"] = ContactsPath;
            if (!string.IsNullOrWhiteSpace(EmailsPath))
                config["emailsOneDrivePath"] = EmailsPath;
        }

        config["cacheTtlMinutes"] = JsonCacheTtlMinutes.ToString();
        return config;
    }
}

/// <summary>The fields the Exchange (EWS) form section binds to, on both the add and edit models.</summary>
public interface IExchangeAccountForm
{
    string EwsUrl { get; set; }
    string Username { get; set; }
    string Password { get; set; }
}

/// <summary>
/// ProviderConfig for an on-premises Exchange (EWS) account, shared by the add and edit forms.
/// </summary>
internal static class ExchangeProviderConfig
{
    public static Dictionary<string, string> Build(
        string ewsUrl, string username, string password, PasswordProtector? passwordProtector) => new()
    {
        ["ewsUrl"] = ewsUrl.Trim(),
        ["username"] = username.Trim(),
        ["password"] = passwordProtector is not null ? passwordProtector.Protect(password) : password
    };
}

/// <summary>
/// Form model for editing an existing account (Id and Provider are read-only).
/// </summary>
public class EditAccountFormModel : AccountFormBase, IExchangeAccountForm
{
    public string Id { get; set; } = "";
    public string Provider { get; set; } = "";

    // Microsoft 365 / Outlook.com
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";

    // Google
    /// <summary>
    /// A new client secret. The form never loads the stored secret. An empty field keeps the
    /// stored secret.
    /// </summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>True when the account has a stored client secret.</summary>
    public bool HasStoredSecret { get; private set; }

    // ICS
    public string IcsUrl { get; set; } = "";
    public int CacheTtlMinutes { get; set; } = 5;

    // JSON
    public string JsonSource { get; set; } = "local";
    public string FilePath { get; set; } = "";
    public string OneDrivePath { get; set; } = "";
    public string AuthAccountId { get; set; } = "";
    public int JsonCacheTtlMinutes { get; set; } = 15;
    /// <summary>Local path or OneDrive path for contacts, depending on JsonSource.</summary>
    public string ContactsPath { get; set; } = "";
    /// <summary>Local path or OneDrive path for emails, depending on JsonSource.</summary>
    public string EmailsPath { get; set; } = "";

    // IMAP/SMTP
    public string SenderAddress { get; set; } = "";
    public string ImapHost { get; set; } = ImapProviderService.DefaultImapHost;
    public int ImapPort { get; set; } = ImapProviderService.DefaultImapPort;
    public string SmtpHost { get; set; } = ImapProviderService.DefaultSmtpHost;
    public int SmtpPort { get; set; } = ImapProviderService.DefaultSmtpPort;
    public string Username { get; set; } = "";
    /// <summary>
    /// Password as shown in the form. On load, decrypted via PasswordProtector.
    /// On save, re-encrypted before being persisted.
    /// </summary>
    public string Password { get; set; } = "";
    public string InboxFolder { get; set; } = ImapProviderService.DefaultInbox;
    public string SentFolder { get; set; } = ImapProviderService.DefaultSent;
    public string TrashFolder { get; set; } = ImapProviderService.DefaultTrash;
    public string JunkFolder { get; set; } = ImapProviderService.DefaultJunk;

    /// <summary>Optional Drafts folder for the draft tools; empty uses the server's SPECIAL-USE \Drafts folder.</summary>
    public string DraftsFolder { get; set; } = "";

    // On-premises Exchange (EWS). Username and Password are shared with IMAP/DAV.
    public string EwsUrl { get; set; } = "";

    // CalDAV / CardDAV
    public string DavPreset { get; set; } = DavHostPolicy.PresetIcloud;
    public string CalDavUrl { get; set; } = "";
    public string CardDavUrl { get; set; } = "";
    public bool EnableCalendar { get; set; } = true;
    public bool EnableContacts { get; set; } = true;

    // The ProviderConfig as stored, before the form changed it.
    private Dictionary<string, string> _storedConfig = new(StringComparer.OrdinalIgnoreCase);

    // Discovery overrides aren't on the form. They are carried through an edit unless the
    // connection they were discovered for (preset, username, service URL) changes.
    private string _calendarHomeSet = "";
    private string _addressbookHomeSet = "";
    private string _loadedDavPreset = "";
    private string _loadedUsername = "";
    private string _loadedCalDavUrl = "";
    private string _loadedCardDavUrl = "";

    /// <summary>
    /// Resets the service URLs to the selected preset's defaults (blank for presets without
    /// fixed endpoints), so credentials typed for the new preset never go to the old host.
    /// </summary>
    public void ApplyDavPresetDefaults()
    {
        var config = new Dictionary<string, string>();
        DavHostPolicy.ApplyPreset(DavPreset, config);
        CalDavUrl = config.GetValueOrDefault("caldavUrl", "");
        CardDavUrl = config.GetValueOrDefault("carddavUrl", "");
    }

    public static EditAccountFormModel FromAccountInfo(AccountInfo account, PasswordProtector? passwordProtector = null)
    {
        var model = new EditAccountFormModel
        {
            Id = account.Id,
            Owner = account.Owner,
            OrganizationId = account.OrganizationId,
            DisplayName = account.DisplayName,
            Provider = account.Provider,
            ProviderId = account.ProviderId ?? "",
            Domains = string.Join(", ", account.Domains),
            Enabled = account.Enabled,
            Priority = account.Priority,
            _storedConfig = new Dictionary<string, string>(account.ProviderConfig, StringComparer.OrdinalIgnoreCase)
        };

        model.LoadPermissions(account.Permissions);

        var config = account.ProviderConfig;
        var provider = account.Provider.ToLowerInvariant();

        switch (provider)
        {
            case "microsoft365" or "outlook.com":
                model.TenantId = GetConfigValue(config, "TenantId");
                model.ClientId = GetConfigValue(config, "ClientId");
                break;
            case "google":
                model.ClientId = GetConfigValue(config, "ClientId");
                // Do not put the stored secret into the form. The browser must not receive it.
                model.HasStoredSecret = GetConfigValue(config, "ClientSecret").Length > 0;
                break;
            case "ics":
                model.IcsUrl = GetConfigValue(config, "IcsUrl");
                if (int.TryParse(GetConfigValue(config, "CacheTtlMinutes"), out var icsTtl))
                    model.CacheTtlMinutes = icsTtl;
                break;
            case "json":
                model.JsonSource = GetConfigValue(config, "source");
                model.FilePath = GetConfigValue(config, "filePath");
                model.OneDrivePath = GetConfigValue(config, "oneDrivePath");
                model.AuthAccountId = GetConfigValue(config, "authAccountId");
                model.ClientId = GetConfigValue(config, "clientId");
                model.TenantId = GetConfigValue(config, "tenantId");
                // Load contacts/emails path from whichever key matches the source
                model.ContactsPath = model.JsonSource == "onedrive"
                    ? GetConfigValue(config, "contactsOneDrivePath")
                    : GetConfigValue(config, "contactsFilePath");
                model.EmailsPath = model.JsonSource == "onedrive"
                    ? GetConfigValue(config, "emailsOneDrivePath")
                    : GetConfigValue(config, "emailsFilePath");
                if (int.TryParse(GetConfigValue(config, "cacheTtlMinutes"), out var jsonTtl))
                    model.JsonCacheTtlMinutes = jsonTtl;
                break;
            case "imap":
                model.SenderAddress = GetConfigValue(config, "senderAddress");
                model.ImapHost = GetConfigValue(config, "imapHost");
                if (int.TryParse(GetConfigValue(config, "imapPort"), out var imapPort)) model.ImapPort = imapPort;
                model.SmtpHost = GetConfigValue(config, "smtpHost");
                if (int.TryParse(GetConfigValue(config, "smtpPort"), out var smtpPort)) model.SmtpPort = smtpPort;
                model.Username = GetConfigValue(config, "username");
                var storedPassword = GetConfigValue(config, "password");
                model.Password = passwordProtector is not null
                    ? passwordProtector.Unprotect(storedPassword)
                    : storedPassword;
                model.InboxFolder = GetConfigValue(config, "inboxFolder");
                if (string.IsNullOrEmpty(model.InboxFolder)) model.InboxFolder = ImapProviderService.DefaultInbox;
                model.SentFolder = GetConfigValue(config, "sentFolder");
                if (string.IsNullOrEmpty(model.SentFolder)) model.SentFolder = ImapProviderService.DefaultSent;
                model.TrashFolder = GetConfigValue(config, "trashFolder");
                if (string.IsNullOrEmpty(model.TrashFolder)) model.TrashFolder = ImapProviderService.DefaultTrash;
                model.JunkFolder = GetConfigValue(config, "junkFolder");
                if (string.IsNullOrEmpty(model.JunkFolder)) model.JunkFolder = ImapProviderService.DefaultJunk;
                model.DraftsFolder = GetConfigValue(config, "draftsFolder");
                break;
            case "dav" or "caldav" or "carddav":
                // Load what the provider uses: preset defaults fill any URL the account leaves out.
                var davConfig = new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase);
                DavHostPolicy.ApplyPreset(null, davConfig);
                model.DavPreset = GetConfigValue(davConfig, "preset");
                model.CalDavUrl = GetConfigValue(davConfig, "caldavUrl");
                model.CardDavUrl = GetConfigValue(davConfig, "carddavUrl");
                model.Username = GetConfigValue(config, "username");
                var davPassword = GetConfigValue(config, "password");
                model.Password = passwordProtector is not null
                    ? passwordProtector.Unprotect(davPassword)
                    : davPassword;
                model.EnableCalendar = DavHostPolicy.IsEnabled(
                    GetConfigValue(config, "enableCalendar"), defaultValue: model.CalDavUrl.Length > 0);
                model.EnableContacts = DavHostPolicy.IsEnabled(
                    GetConfigValue(config, "enableContacts"), defaultValue: model.CardDavUrl.Length > 0);
                model._calendarHomeSet = GetConfigValue(config, "calendarHomeSet");
                model._addressbookHomeSet = GetConfigValue(config, "addressbookHomeSet");
                model._loadedDavPreset = model.DavPreset;
                model._loadedUsername = model.Username;
                model._loadedCalDavUrl = model.CalDavUrl;
                model._loadedCardDavUrl = model.CardDavUrl;
                break;
            case var p when ExchangeEwsProviderService.IsExchangeAccountType(p):
                model.EwsUrl = GetConfigValue(config, "ewsUrl");
                model.Username = GetConfigValue(config, "username");
                var ewsPassword = GetConfigValue(config, "password");
                model.Password = passwordProtector is not null
                    ? passwordProtector.Unprotect(ewsPassword)
                    : ewsPassword;
                break;
        }

        return model;
    }

    public override AccountInfo ToAccountInfo(PasswordProtector? passwordProtector = null)
    {
        var providerConfig = BuildProviderConfig(passwordProtector);
        if (SelectedProvider is not null)
            providerConfig = KeepStoredProviderSettings(EffectiveProviderConfig.AccountOnly(providerConfig, SelectedProvider));

        return new AccountInfo
        {
            Id = Id,
            Owner = Owner,
            OrganizationId = OrganizationId,
            DisplayName = DisplayName,
            Provider = Provider,
            ProviderId = StoredProviderId,
            Domains = ParseDomains(),
            Enabled = Enabled,
            Priority = Priority,
            Permissions = ToPermissions(),
            ProviderConfig = providerConfig
        };
    }

    /// <summary>
    /// Sets <see cref="SelectedProvider"/>. The fields keep their loaded values: the record's
    /// values win where it sets a key, and the form hides those fields.
    /// </summary>
    public void SelectProviderRecord(ProviderDefinition? provider)
    {
        SelectedProvider = provider;
        ProviderId = provider?.Id ?? "";
    }

    /// <summary>
    /// Adds back the stored provider-level settings (for example the inline client ID that the
    /// upgrade to provider records kept). The record overrides them, but an older version that
    /// does not know provider records still reads them after a downgrade.
    /// </summary>
    private Dictionary<string, string> KeepStoredProviderSettings(Dictionary<string, string> accountOwn)
    {
        foreach (var (key, value) in _storedConfig)
        {
            if (!accountOwn.ContainsKey(key) && (IsSetByProvider(key) || !EffectiveProviderConfig.IsAccountKey(Provider, key)))
                accountOwn[key] = value;
        }
        return accountOwn;
    }

    private Dictionary<string, string> BuildProviderConfig(PasswordProtector? passwordProtector) => Provider.ToLowerInvariant() switch
    {
        "microsoft365" => new()
        {
            ["TenantId"] = TenantId,
            ["ClientId"] = ClientId
        },
        "outlook.com" => new()
        {
            ["TenantId"] = TenantId,
            ["ClientId"] = ClientId
        },
        "google" => new()
        {
            ["ClientId"] = ClientId,
            ["ClientSecret"] = string.IsNullOrWhiteSpace(ClientSecret)
                ? _storedConfig.GetValueOrDefault("ClientSecret", "")
                : ClientSecret.Trim()
        },
        "ics" => new()
        {
            ["IcsUrl"] = IcsUrl,
            ["CacheTtlMinutes"] = CacheTtlMinutes.ToString()
        },
        "json" => BuildJsonProviderConfig(),
        "imap" => BuildImapProviderConfig(passwordProtector),
        "dav" or "caldav" or "carddav" => BuildDavProviderConfig(passwordProtector),
        var p when ExchangeEwsProviderService.IsExchangeAccountType(p) =>
            ExchangeProviderConfig.Build(EwsUrl, Username, Password, passwordProtector),
        _ => []
    };

    private Dictionary<string, string> BuildDavProviderConfig(PasswordProtector? passwordProtector)
    {
        var encryptedPassword = passwordProtector is not null
            ? passwordProtector.Protect(Password)
            : Password;

        var config = new Dictionary<string, string>
        {
            ["preset"] = string.IsNullOrWhiteSpace(DavPreset) ? DavHostPolicy.PresetGeneric : DavPreset,
            ["username"] = Username,
            ["password"] = encryptedPassword,
            ["enableCalendar"] = EnableCalendar ? "true" : "false",
            ["enableContacts"] = EnableContacts ? "true" : "false"
        };

        DavHostPolicy.ApplyPreset(config["preset"], config);

        if (!string.IsNullOrWhiteSpace(CalDavUrl))
            config["caldavUrl"] = CalDavUrl;
        if (!string.IsNullOrWhiteSpace(CardDavUrl))
            config["carddavUrl"] = CardDavUrl;

        if (!EnableCalendar)
            config.Remove("caldavUrl");
        if (!EnableContacts)
            config.Remove("carddavUrl");

        var sameAccount = DavPreset == _loadedDavPreset && Username == _loadedUsername;
        if (EnableCalendar && sameAccount && CalDavUrl == _loadedCalDavUrl && _calendarHomeSet.Length > 0)
            config["calendarHomeSet"] = _calendarHomeSet;
        if (EnableContacts && sameAccount && CardDavUrl == _loadedCardDavUrl && _addressbookHomeSet.Length > 0)
            config["addressbookHomeSet"] = _addressbookHomeSet;

        return config;
    }

    private Dictionary<string, string> BuildImapProviderConfig(PasswordProtector? passwordProtector)
    {
        var encryptedPassword = passwordProtector is not null
            ? passwordProtector.Protect(Password)
            : Password;

        return new Dictionary<string, string>
        {
            ["imapHost"] = ImapHost,
            ["imapPort"] = ImapPort.ToString(),
            ["smtpHost"] = SmtpHost,
            ["smtpPort"] = SmtpPort.ToString(),
            ["username"] = Username,
            ["password"] = encryptedPassword,
            ["inboxFolder"] = InboxFolder,
            ["sentFolder"] = SentFolder,
            ["trashFolder"] = TrashFolder,
            ["junkFolder"] = JunkFolder
        }.WithOptional("draftsFolder", DraftsFolder).WithOptional("senderAddress", SenderAddress);
    }

    private Dictionary<string, string> BuildJsonProviderConfig()
    {
        var config = new Dictionary<string, string> { ["source"] = JsonSource };

        if (JsonSource == "local")
        {
            config["filePath"] = FilePath;
            if (!string.IsNullOrWhiteSpace(ContactsPath))
                config["contactsFilePath"] = ContactsPath;
            if (!string.IsNullOrWhiteSpace(EmailsPath))
                config["emailsFilePath"] = EmailsPath;
        }
        else
        {
            config["oneDrivePath"] = OneDrivePath;
            if (!string.IsNullOrWhiteSpace(AuthAccountId))
                config["authAccountId"] = AuthAccountId;
            else if (!string.IsNullOrWhiteSpace(ClientId))
                config["clientId"] = ClientId;
            if (!string.IsNullOrWhiteSpace(TenantId))
                config["tenantId"] = TenantId;
            if (!string.IsNullOrWhiteSpace(ContactsPath))
                config["contactsOneDrivePath"] = ContactsPath;
            if (!string.IsNullOrWhiteSpace(EmailsPath))
                config["emailsOneDrivePath"] = EmailsPath;
        }

        config["cacheTtlMinutes"] = JsonCacheTtlMinutes.ToString();
        return config;
    }

    /// <summary>
    /// Case-insensitive config value lookup.
    /// </summary>
    private static string GetConfigValue(Dictionary<string, string> config, string key)
    {
        var match = config.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        return match.Value ?? "";
    }
}

internal static class ProviderConfigExtensions
{
    /// <summary>Adds <paramref name="key"/> only when <paramref name="value"/> is set, so an empty optional field writes nothing.</summary>
    public static Dictionary<string, string> WithOptional(this Dictionary<string, string> config, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            config[key] = value.Trim();
        return config;
    }
}
