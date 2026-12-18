using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Adjutant.HttpServer.Endpoints;

/// <summary>Adapt the upstream text tools only at the public ChatGPT boundary.</summary>
internal static class ChatGptReadResults
{
    private sealed record Contract(JsonElement Schema, string? Collection, string Label);
    private static readonly Dictionary<string, Contract> Contracts = BuildContracts();

    public static IMcpServerBuilder WithChatGptReadResults(this IMcpServerBuilder builder) =>
        builder.WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(next => async (request, ct) =>
            {
                var result = await next(request, ct);
                // SDK tools can be shared across requests. Only modify response copies.
                result.Tools = result.Tools.Select(tool =>
                {
                    if (!Contracts.TryGetValue(tool.Name, out var contract)) return tool;
                    return new Tool
                    {
                        Name = tool.Name, Title = tool.Title, Description = tool.Description,
                        Annotations = tool.Annotations, InputSchema = tool.InputSchema,
                        Icons = tool.Icons, Meta = tool.Meta, OutputSchema = contract.Schema
                    };
                }).ToList();
                return result;
            });
            filters.AddCallToolFilter(next => async (request, ct) =>
                Format(request.Params?.Name, await next(request, ct)));
        });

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
            id = str, accountId = str, subject = str, from = str, receivedDateTime = str,
            isRead = flag, hasAttachments = flag, isDraft = flag, draftId = optional
        }));
        var mailList = Result(new { emails, warnings }, "emails", "messages");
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
            ["list_accounts"] = Result(new { accounts }, "accounts", "accounts"),
            ["get_emails"] = mailList,
            ["list_mail_folders"] = Result(new { accountId = str, folders = ArrayOf(ObjectOf(new
                { path = str, name = str, separator = str, selectable = flag, included = flag })) }, "folders", "folders"),
            ["search_emails"] = Result(new { emails = ArrayOf(ObjectOf(new
            {
                id = str, accountId = str, folder = optional, subject = str, from = str, receivedDateTime = str,
                isRead = flag, hasAttachments = flag, isDraft = flag, draftId = optional
            })), warnings }, "emails", "messages"),
            ["list_calendars"] = Result(new { calendars, warnings }, "calendars", "calendars"),
            ["get_calendar_events"] = Result(new { timezone = str, events, warnings }, "events", "events"),
            ["get_email_details"] = Result(new
            {
                id = str, accountId = str, subject = str, from = str, fromName = str,
                to = strings, cc = strings, body = str, bodyFormat = str, receivedDateTime = str,
                isRead = flag, hasAttachments = flag, isDraft = flag, draftId = optional,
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
