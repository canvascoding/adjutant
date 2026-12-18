using System.Net;
using Adjutant.Core.Models;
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
    }

    private static async Task<IResult> ReviewAsync(Guid id, HttpContext context, MailApprovals approvals,
        ConsoleAccess access, IAccountRegistry registry, IAntiforgery csrf)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        var actor = access.Resolve(context.User);
        var review = approvals.Find(id);
        if (actor is null || review is null || review.Approved ||
            !(review.Account.Owner is null ? actor.IsInstanceAdmin : actor.Owns(review.Account)) ||
            await registry.GetAccountAsync(review.Account.Id) is not { } account ||
            !AccountActivity.IsActive(account) || !account.Permissions.EmailSend ||
            !review.Account.HasSameConnection(account))
            return Results.NotFound();

        if (HttpMethods.IsPost(context.Request.Method))
        {
            if (!await csrf.IsRequestValidAsync(context)) return Results.BadRequest();
            var action = (await context.Request.ReadFormAsync())["decision"].ToString();
            if (action is not ("approve" or "deny")) return Results.BadRequest();
            if (!approvals.Decide(review, action == "approve")) return Results.Conflict();
            return Results.Text(action == "approve"
                ? "Freigegeben. Jetzt send_draft für diesen Entwurf erneut aufrufen."
                : "Abgelehnt. Die Nachricht wurde nicht gesendet.");
        }

        var token = csrf.GetAndStoreTokens(context);
        return Results.Content($$"""
            <!doctype html><html lang="de"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Versand prüfen</title>
            <style>
              body { margin: 3rem auto; max-width: 48rem; padding: 0 1rem; font: 1rem/1.5 system-ui; color: #172433 }
              pre { white-space: pre-wrap; overflow-wrap: anywhere; padding: 1rem; background: #f0f4f7 }
              button { padding: .8rem 1rem; font: inherit; border: 1px solid #536474; border-radius: .4rem; cursor: pointer }
              button:last-child { background: #115c4b; color: white }
              form { display: flex; gap: .75rem; flex-wrap: wrap }
            </style>
            <h1>Versand prüfen</h1>
            <p>Konto <strong>{{WebUtility.HtmlEncode(review.Account.Id)}}</strong> · gültig bis {{review.Expires:u}}</p>
            <p>Prüfe alle Empfänger, den Nachrichtentext und die Anhänge. HTML wird als Quelltext angezeigt.</p>
            <pre dir="ltr">{{WebUtility.HtmlEncode(review.Preview)}}</pre>
            <form method="post">
              <input type="hidden" name="{{token.FormFieldName}}" value="{{token.RequestToken}}">
              <button name="decision" value="deny">Ablehnen</button>
              <button name="decision" value="approve">Einmaligen Versand freigeben</button>
            </form></html>
            """, "text/html; charset=utf-8");
    }
}
