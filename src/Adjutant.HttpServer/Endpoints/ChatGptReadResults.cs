using System.Text.Json;
using Adjutant.HttpServer.Security;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Adjutant.HttpServer.Endpoints;

/// <summary>Adapt the upstream text tools only at the public ChatGPT boundary.</summary>
internal static class ChatGptReadResults
{
    private sealed record Contract(JsonElement Schema, string? Collection, string Label);
    private static readonly Dictionary<string, Contract> Contracts = BuildContracts();

    private static bool ContactTool(string? name) =>
        name is "list_address_books" or "get_contacts" or "resolve_contact" or "search_contacts" or "get_contact_details";

    public static IMcpServerBuilder WithChatGptReadResults(this IMcpServerBuilder builder, PublicProfile profile) =>
        builder.WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(next => async (request, ct) =>
            {
                var result = await next(request, ct);
                // SDK tools can be shared across requests. Only modify response copies.
                var contacts = request.User?.HasClaim(Identity.AuthorizationEndpoint.ContactsClaim, "yes") == true;
                var direct = profile.IsNative(request.User);
                result.Tools = result.Tools.Where(t => contacts || !ContactTool(t.Name))
                    .Select(tool => Describe(tool, direct)).ToList();
                return result;
            });
            filters.AddCallToolFilter(next => async (request, ct) =>
            {
                if (ContactTool(request.Params?.Name) &&
                    request.User?.HasClaim(Identity.AuthorizationEndpoint.ContactsClaim, "yes") != true)
                    throw new McpException("Reconnect and explicitly authorize reading contacts.");
                var prior = Adjutant.Core.Tools.PageCaller.Id;
                try
                {
                    Adjutant.Core.Tools.PageCaller.Id = System.Text.Json.JsonSerializer.Serialize(
                        request.User?.Claims.Where(c => c.Type is "sub" or "client_id" or "azp" or "oi_au_id"
                            or System.Security.Claims.ClaimTypes.NameIdentifier).OrderBy(c => c.Type).Select(c => c.Value));
                    return Format(request.Params?.Name, await next(request, ct));
                }
                finally { Adjutant.Core.Tools.PageCaller.Id = prior; }
            });
        });

    private static Tool Describe(Tool tool, bool direct)
    {
        // Only narrow the scope for known, bounded operations. Unknown tools retain
        // their original hints. A review proposal cannot itself notify attendees.
        var source = tool.Annotations ?? throw new InvalidOperationException("Missing MCP annotations.");
        var preview = !direct && tool.Name is "create_event" or "update_event";
        var external = tool.Name switch
        {
            "list_accounts" or "list_mail_folders" or "get_emails" or "search_email_contacts" or "search_emails" or "get_email_details"
                or "list_calendars" or "get_calendar_events" or "get_calendar_event_details"
                or "list_address_books" or "get_contacts" or "resolve_contact" or "search_contacts" or "get_contact_details"
                or "create_contact" or "update_contact" or "delete_contact"
                or "create_draft" or "create_response_draft" or "update_draft"
                or "get_email_attachment" or "import_chatgpt_file" => false,
            "create_event" or "update_event" => direct,
            _ => source.OpenWorldHint ?? true
        };
        var destructive = !preview && (tool.Name == "create_event" || (source.DestructiveHint ?? true));
        var action = source.ReadOnlyHint == true ? "Lesen" : destructive ? "Schreiben, potenziell irreversibel" : "Schreiben";
        var scope = external ? "Open World" : "Kontointern";
        var description = tool.Name switch
        {
            "send_draft" when direct => "Immediately send the stored draft from its account. Only after explicit user instruction. Never retry on uncertain delivery.",
            "create_event" when direct => "Immediately create a CalDAV event. Use local ISO times and an IANA time zone. All-day end is exclusive. May send invitations. Require explicit user intent.",
            "update_event" when direct => "Immediately modify a CalDAV event. Omit unchanged fields. Supply both local ISO times and IANA time zone when rescheduling. Attendees replace the full list and may be notified. Require explicit user intent.",
            "get_email_attachment" => "Fetch one original attachment using the IDs from get_email_details. Default stash mode stores it temporarily and returns an attachmentId for export_attachment or an authorized draft. Inline mode returns base64 up to 1 MB. Does not send or share a link.",
            "export_attachment" => "Only on explicit request, return a single-use HTTPS link to the original stashed attachment. Anyone with the link can download it once within five minutes. Do not send the link to third parties.",
            "create_draft" => "Save a new unsent draft in the explicitly selected mailbox. Use attachment IDs from import_chatgpt_file or get_email_attachment. Returns draftId for subsequent edits or authorized sending. Does not send mail.",
            _ => tool.Description
        };
        return new Tool
        {
            Name = tool.Name, Title = tool.Title,
            Description = $"[{action} · {scope}] {description}",
            Annotations = new ToolAnnotations
            {
                Title = source.Title, ReadOnlyHint = source.ReadOnlyHint, IdempotentHint = source.IdempotentHint,
                OpenWorldHint = external, DestructiveHint = destructive
            },
            InputSchema = tool.InputSchema, Icons = tool.Icons, Meta = tool.Meta,
            OutputSchema = Contracts.TryGetValue(tool.Name, out var contract) ? contract.Schema : tool.OutputSchema
        };
    }

    internal static CallToolResult Format(string? name, CallToolResult result)
    {
        if (result.IsError == true || name is null || !Contracts.TryGetValue(name, out var contract))
            return result;

        // Never echo raw mail, event content or parser errors in the summary.
        try
        {
            var data = result.StructuredContent ?? (result.Content is [TextContentBlock text]
                ? JsonSerializer.Deserialize<JsonElement>(text.Text) : default);
            if (data.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            var summary = contract.Label;
            if (name == "send_draft" && data.TryGetProperty("reviewUrl", out _))
                summary = "Not sent. Human approval required. Share the private review URL.";
            if (contract.Collection is { } key)
            {
                if (!data.TryGetProperty(key, out var items) || items.ValueKind != JsonValueKind.Array)
                    throw new JsonException();
                summary = $"{items.GetArrayLength()} {contract.Label} returned.";
            }
            if (data.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array
                && warnings.GetArrayLength() > 0)
                summary += " Results may be incomplete. See warnings.";

            if (data.TryGetProperty("hasMore", out var more) && more.ValueKind == JsonValueKind.True)
                summary += " More available. Continue only if needed.";

            result.StructuredContent = data;
            result.Content = [new TextContentBlock { Text = summary }];
            return result;
        }
        catch (JsonException)
        {
            throw new McpException("The tool returned an invalid response.");
        }
    }

    private static Dictionary<string, Contract> BuildContracts()
    {
        var str = new { type = "string" };
        var optional = new { type = new[] { "string", "null" } };
        var flag = new { type = "boolean" };
        static object ArrayOf(object items) => new { type = "array", items };
        static object ObjectOf(object properties) => new
        {
            type = "object", properties,
            required = properties.GetType().GetProperties().Select(p => p.Name).ToArray()
        };
        static Contract Result(object fields, string? collection, string label) =>
            new(JsonSerializer.SerializeToElement(ObjectOf(fields)), collection, label);

        var strings = ArrayOf(str);
        var warnings = new
        {
            type = new[] { "array", "null" },
            items = new { type = "object", properties = new { accountId = str, error = str, warning = str } }
        };
        var accounts = ArrayOf(ObjectOf(new
        {
            accountId = str, provider = str, senderAddress = optional, displayName = str, domains = strings,
            enabled = flag, status = str, capabilities = ArrayOf(ObjectOf(new { name = str, readOnly = flag })),
            permissions = ObjectOf(new { emailRead = flag, emailDraft = flag, emailSend = flag,
                calendarRead = flag, calendarWrite = flag, contactsRead = flag, contactsWrite = flag })
        }));
        var emails = ArrayOf(ObjectOf(new
        {
            id = str, accountId = str, folder = optional, subject = str, from = str, receivedDateTime = str,
            isRead = flag, hasAttachments = flag, isDraft = flag, draftId = optional
        }));
        var number = new { type = "integer" };
        var totalMatches = new { type = new[] { "integer", "null" } };
        var mailList = Result(new { emails, warnings, totalMatches, returned = number, hasMore = flag, nextCursor = optional, searchComplete = flag }, "emails", "messages");
        var contacts = ArrayOf(ObjectOf(new
        {
            id = str, accountId = str, displayName = str, addressBookName = optional, emailAddresses = strings,
            phoneNumbers = strings, companyName = str, jobTitle = str
        }));
        var history = Result(new
        {
            contacts = ArrayOf(ObjectOf(new
            {
                name = str, email = str, company = str, source = str,
                inAddressBook = new { type = new[] { "boolean", "null" } },
                messageCount = number, lastContact = optional, sentTo = number, receivedFrom = number,
                cc = number, replyTo = number, differentReplyTo = flag
            })),
            returned = number, totalMatches, nextCursor = optional, hasMore = flag, ambiguous = flag, searchComplete = flag, warnings
        }, "contacts", "candidate addresses");
        var contactList = Result(new { contacts, warnings, returned = number, totalMatches, hasMore = flag, nextCursor = optional, searchComplete = flag }, "contacts", "contacts");
        var calendars = ArrayOf(ObjectOf(new
            { id = str, accountId = str, name = str, owner = str, canEdit = flag, isDefault = flag }));
        var attendee = ObjectOf(new { email = str, name = str, responseStatus = str, type = str, isOrganizer = flag });
        var events = ArrayOf(ObjectOf(new
        {
            id = str, accountId = str, calendarId = str, subject = str,
            start_utc = str, start_local = str, end_utc = str, end_local = str,
            start_date = optional, end_date = optional, location = str, attendees = strings,
            isAllDay = flag, organizer = str, responseStatus = str,
            attendeeDetails = new { type = new[] { "array", "null" }, items = attendee }
        }));
        var draft = Result(new { success = flag, accountId = str, draftId = str, emailId = str,
            webLink = optional, threaded = flag }, null, "Draft saved. Nothing sent.");
        return new()
        {
            ["create_draft"] = draft,
            ["create_response_draft"] = draft,
            ["update_draft"] = draft,
            ["send_email"] = Result(new { success = flag, accountUsed = str, messageId = str }, null, "Email sent."),
            ["send_draft"] = new(JsonSerializer.SerializeToElement(new
            {
                type = "object", properties = new { success = flag, accountUsed = str, messageId = optional,
                    reviewUrl = str, status = str }, required = new[] { "success", "accountUsed" }
            }), null, "Draft sent."),
            ["import_chatgpt_file"] = Result(new { attachmentId = str, name = str, contentType = str,
                size = new { type = "integer" }, sha256 = str, expiresAt = str }, null, "File imported."),
            ["create_contact"] = Result(new { success = flag, accountId = str, contactId = str }, null, "Contact created."),
            ["end_recurring_event"] = Result(new { saved = flag, subject = str, firstRemovedUtc = str,
                confirmationToken = optional, status = str }, null, "Check saved and status for the series change."),
            ["delete_contact"] = Result(new { success = flag, accountId = str, contactId = str }, null, "Contact deleted."),
            ["update_contact"] = Result(new { success = flag, accountId = str, contactId = str }, null, "Contact updated."),
            ["list_address_books"] = Result(new { accountId = str, addressBooks = strings, warnings, returned = number, totalMatches, hasMore = flag, nextCursor = optional, searchComplete = flag }, "addressBooks", "address books"),
            ["get_contacts"] = contactList,
            ["search_contacts"] = contactList,
            ["search_email_contacts"] = history,
            ["resolve_contact"] = history,
            ["get_contact_details"] = Result(new
            {
                id = str, accountId = str, displayName = str, addressBookName = optional, givenName = str, surname = str,
                emailAddresses = ArrayOf(ObjectOf(new { Address = str, Label = str })),
                phoneNumbers = ArrayOf(ObjectOf(new { Number = str, Label = str })),
                jobTitle = str, companyName = str, department = str,
                addresses = ArrayOf(ObjectOf(new { Street = optional, City = optional, State = optional,
                    PostalCode = optional, Country = optional, Label = optional })),
                birthday = optional, notes = str, groups = strings, etag = optional,
                createdDateTime = optional, lastModifiedDateTime = optional
            }, null, "Contact retrieved."),
            ["list_accounts"] = Result(new { accounts }, "accounts", "accounts"),
            ["get_emails"] = mailList,
            ["list_mail_folders"] = Result(new { accountId = str, folders = ArrayOf(ObjectOf(new
                { path = str, name = str, separator = str, selectable = flag, included = flag })), warnings, returned = number, totalMatches, hasMore = flag, nextCursor = optional, searchComplete = flag }, "folders", "folders"),
            ["search_emails"] = mailList,
            ["list_calendars"] = Result(new { calendars, warnings, returned = number, totalMatches, hasMore = flag, nextCursor = optional, searchComplete = flag }, "calendars", "calendars"),
            ["get_calendar_events"] = Result(new { timezone = str, events, warnings, returned = number, totalMatches, hasMore = flag, nextCursor = optional, searchComplete = flag }, "events", "events"),
            ["get_email_details"] = Result(new
            {
                id = str, accountId = str, subject = str, from = str, fromName = str,
                mode = str, offset = number, hasMore = flag, nextOffset = new { type = new[] { "integer", "null" } },
                to = strings, cc = strings, body = str, bodyFormat = str, receivedDateTime = str,
                isRead = flag, hasAttachments = flag, isDraft = flag, draftId = optional,
                nextAttachmentCursor = optional, totalAttachments = number,
                attachments = ArrayOf(ObjectOf(new { name = str, size = new { type = "integer" },
                    contentType = str, attachmentId = optional }))
            }, null, "Message details retrieved."),
            ["get_calendar_event_details"] = Result(new
            {
                id = str, accountId = str, calendarId = str, subject = str,
                start_utc = str, start_local = str, end_utc = str, end_local = str,
                start_date = optional, end_date = optional, timezone = str,
                location = str, body = str, bodyFormat = str, organizer = str, organizerName = str,
                attendees = strings, attendeeDetails = ArrayOf(attendee), isAllDay = flag,
                responseStatus = str, showAs = str, sensitivity = str, isCancelled = flag,
                isOnlineMeeting = flag, onlineMeetingUrl = optional, onlineMeetingProvider = optional,
                isRecurring = flag, recurrencePattern = optional, categories = strings,
                importance = str, createdDateTime = optional, lastModifiedDateTime = optional
            }, null, "Calendar event details retrieved.")
        };
    }
}
