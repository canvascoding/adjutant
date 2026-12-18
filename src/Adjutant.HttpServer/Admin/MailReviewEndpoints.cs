using System.Net;
using Adjutant.Core.Models;
using Adjutant.Core.Providers.Dav;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.HttpServer.BlazorAdmin;
using Microsoft.AspNetCore.Antiforgery;

namespace Adjutant.HttpServer.Admin;

internal static class MailReviewEndpoints
{
    public static void MapMailReview(this WebApplication app)
    {
        app.MapMethods("/admin/ui/mail-review/{id:guid}", ["GET", "POST"], ReviewAsync);
        if (app.Services.GetService<CalendarApprovals>() is not null)
            app.MapMethods("/admin/ui/calendar-review/{id:guid}", ["GET", "POST"], CalendarAsync);
    }

    private static async Task<IResult> ReviewAsync(Guid id, HttpContext context, MailApprovals approvals,
        ConsoleAccess access, IAccountRegistry registry, IAntiforgery csrf)
    {
        var actor = access.Resolve(context.User);
        var review = approvals.Find(id);
        if (actor is null || review is null || review.Approved ||
            !(review.Account.Owner is null ? actor.IsInstanceAdmin : actor.Owns(review.Account)) ||
            await registry.GetAccountAsync(review.Account.Id) is not { } account ||
            !AccountActivity.IsActive(account) || !account.Permissions.EmailSend ||
            !review.Account.HasSameConnection(account))
            return Results.NotFound();

        return await ReviewPage(context, csrf, review.Account.Id, review.Expires, review.Preview,
            "Versand prüfen", "Prüfe alle Empfänger, den Nachrichtentext und die Anhänge. HTML wird als Quelltext angezeigt.",
            "Einmaligen Versand freigeben", "Freigegeben. Jetzt send_draft für diesen Entwurf erneut aufrufen.",
            approve => approvals.Decide(review, approve));
    }

    private static async Task<IResult> CalendarAsync(Guid id, HttpContext context, CalendarApprovals approvals,
        ConsoleAccess access, IAccountRegistry registry, IAntiforgery csrf)
    {
        var actor = access.Resolve(context.User);
        var review = approvals.Find(id);
        if (actor is null || review is null || review.Approved || !actor.Owns(review.Account) ||
            await registry.GetAccountAsync(review.Account.Id) is not { } account ||
            !AccountActivity.IsActive(account) || !account.Permissions.CalendarWrite || !account.Permissions.CalendarRead ||
            !review.Account.HasSameConnection(account))
            return Results.NotFound();

        var change = review.Change;
        var title = change.Before is null ? "Termin anlegen" : "Termin ändern";
        var preview = $"Kalender: {change.Calendar}\nZiel: {change.Target.AbsolutePath}\n\n" +
            (change.Before is null ? "" : $"Bisher\n{DescribeEvent(change.Before)}\n\n") +
            $"Vorgeschlagen\n{DescribeEvent(change.After)}";
        return await ReviewPage(context, csrf, account.Id, review.Expires, preview, title,
            "Prüfe Datum, Zeitzone, Inhalt und Teilnehmer. Der Kalenderanbieter kann Einladungen oder Änderungen versenden.",
            "Einmalige Änderung freigeben", "Freigegeben. Jetzt apply_calendar_change für diesen Vorschlag aufrufen.",
            approve => approvals.Decide(review, approve));
    }

    private static string DescribeEvent(string ics)
    {
        if (IcalMapper.LoadCalendar(ics) is not { } calendar ||
            IcalMapper.GetPrimaryEvent(calendar) is not { } item) return ics;
        static string Time(Ical.Net.DataTypes.IDateTime? date) => date switch
        {
            null => "–",
            { HasTime: false } => date.Value.ToString("dd.MM.yyyy") + " (ganztägig, Ende exklusiv)",
            _ => $"{date.Value:dd.MM.yyyy HH:mm} {date.TzId ?? "(lokale Zeit)"}"
        };
        var attendees = string.Join(", ", item.Attendees.Select(a => a.Value?.OriginalString));
        return $"""
            Betreff: {item.Summary}
            Beginn: {Time(item.DtStart)}
            Ende: {Time(item.DtEnd)}
            Ort: {item.Location}
            Teilnehmer: {attendees}
            Beschreibung: {item.Description}

            Vollständige Kalenderdaten
            {ics}
            """;
    }

    private static async Task<IResult> ReviewPage(HttpContext context, IAntiforgery csrf, string accountId,
        DateTimeOffset expires, string preview, string title, string hint, string button, string success,
        Func<bool, bool> decide)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
        context.Response.Headers["Referrer-Policy"] = "same-origin";
        if (HttpMethods.IsPost(context.Request.Method))
        {
            if (!await csrf.IsRequestValidAsync(context)) return Results.BadRequest();
            var action = (await context.Request.ReadFormAsync())["decision"].ToString();
            if (action is not ("approve" or "deny")) return Results.BadRequest();
            if (!decide(action == "approve")) return Results.Conflict();
            return Results.Text(action == "approve"
                ? success : "Abgelehnt. Keine Aktion ausgeführt.");
        }

        var token = csrf.GetAndStoreTokens(context);
        return Results.Content($$"""
            <!doctype html><html lang="de"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>{{title}}</title>
            <style>
              body { margin: 3rem auto; max-width: 48rem; padding: 0 1rem; font: 1rem/1.5 system-ui; color: #172433 }
              pre { white-space: pre-wrap; overflow-wrap: anywhere; padding: 1rem; background: #f0f4f7 }
              button { padding: .8rem 1rem; font: inherit; border: 1px solid #536474; border-radius: .4rem; cursor: pointer }
              button:last-child { background: #115c4b; color: white }
              form { display: flex; gap: .75rem; flex-wrap: wrap }
            </style>
            <h1>{{title}}</h1>
            <p>Konto <strong>{{WebUtility.HtmlEncode(accountId)}}</strong> · gültig bis {{expires:u}}</p>
            <p>{{hint}}</p>
            <pre dir="ltr">{{WebUtility.HtmlEncode(preview)}}</pre>
            <form method="post">
              <input type="hidden" name="{{token.FormFieldName}}" value="{{token.RequestToken}}">
              <button name="decision" value="deny">Ablehnen</button>
              <button name="decision" value="approve">{{button}}</button>
            </form></html>
            """, "text/html; charset=utf-8");
    }
}
