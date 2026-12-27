using System.Net;
using MenuX.Notifications.Contracts;

namespace MenuX.Notifications.Infrastructure;

/// <summary>The text of the invitation email: English and Arabic in one message, because the person's language isn't known.</summary>
internal static class InvitationEmailContent
{
    public static (string Subject, string Text, string Html) Build(InvitationEmail email, string adminUrl)
    {
        // After '#', so the code is never sent to a web server or written to its logs.
        var link = $"{adminUrl.TrimEnd('/')}/invitation#{email.Token}";
        var business = OneLine(email.BusinessName);
        var inviter = email.InvitedBy is { } name ? OneLine(name) : null;
        var (roleEn, roleAr) = RoleNames(email.RoleKey);

        var en = inviter is null
            ? $"You're invited to join {business} on MenuX. Your role: {roleEn}."
            : $"{inviter} invited you to join {business} on MenuX. Your role: {roleEn}.";
        var ar = inviter is null
            ? $"أنت مدعو للانضمام إلى {business} على MenuX. دورك: {roleAr}."
            : $"دعاك {inviter} للانضمام إلى {business} على MenuX. دورك: {roleAr}.";
        const string HowEn = "Open the link, then sign in or create an account with this email address. You join only after you accept. The link works for 7 days.";
        const string HowAr = "افتح الرابط، ثم سجّل الدخول أو أنشئ حسابًا بعنوان البريد الإلكتروني هذا. لن تنضم إلا بعد قبول الدعوة. الرابط صالح لمدة 7 أيام.";
        const string IgnoreEn = "Didn't expect this? Ignore this email and nothing happens. MenuX never asks for your password by email.";
        const string IgnoreAr = "لم تكن تتوقع هذه الرسالة؟ تجاهلها ولن يحدث شيء. لا تطلب MenuX كلمة مرورك عبر البريد الإلكتروني أبدًا.";

        var text = $"{en}\n\n{HowEn}\n\n{link}\n\n{IgnoreEn}\n\n----\n\n{ar}\n\n{HowAr}\n\n{link}\n\n{IgnoreAr}\n";
        var html = $"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"></head>
            <body style="margin:0;padding:24px;background:#f5f6f8;font-family:Arial,sans-serif;color:#1c2430">
            <div style="max-width:520px;margin:0 auto;background:#ffffff;border-radius:12px;padding:32px;font-size:16px;line-height:1.55">
            {Part("en", "ltr", en, HowEn, "Open the invitation", link, IgnoreEn)}
            <hr style="border:0;border-top:1px solid #dfe3e8;margin:32px 0">
            {Part("ar", "rtl", ar, HowAr, "فتح الدعوة", link, IgnoreAr)}
            </div></body></html>
            """;
        return ($"Invitation to join {business} | دعوة للانضمام", text, html);
    }

    private static string Part(string language, string direction, string intro, string how, string button, string link, string ignore) => $"""
        <div lang="{language}" dir="{direction}">
        <p style="margin:0 0 16px;font-size:18px;font-weight:bold">{WebUtility.HtmlEncode(intro)}</p>
        <p style="margin:0 0 24px">{WebUtility.HtmlEncode(how)}</p>
        <p style="margin:0 0 24px"><a href="{WebUtility.HtmlEncode(link)}" style="display:inline-block;background:#1f6f5c;color:#ffffff;text-decoration:none;font-weight:bold;padding:12px 24px;border-radius:8px">{WebUtility.HtmlEncode(button)}</a></p>
        <p style="margin:0;font-size:14px;color:#5a6675">{WebUtility.HtmlEncode(ignore)}</p>
        </div>
        """;

    private static (string En, string Ar) RoleNames(string key) => key switch
    {
        "owner" => ("Owner", "المالك"),
        "admin" => ("Admin", "مسؤول"),
        "editor" => ("Menu editor", "محرر القوائم"),
        "staff" => ("Location staff", "موظف فرع"),
        _ => (key, key),
    };

    /// <summary>Names typed by people: no line breaks or control characters in the subject or text.</summary>
    private static string OneLine(string value) => string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
}
