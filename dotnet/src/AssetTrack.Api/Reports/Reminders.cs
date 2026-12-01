using System.Globalization;
using System.Net;
using System.Net.Mail;
using AssetTrack.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Reports;

/// <summary>Customer pallet reminders and internal escalation by e-mail - same rules as reminders.py. Every customer holding pallets
/// past its holding limit gets a mail with the pallet list (throttled by reminder_every_days); escalation_days after the limit the
/// plant admins / logistics are copied. SMTP: appsettings "Smtp" (Host, Port, User, Password, From, Tls) or the PALLET_SMTP_* variables;
/// without a host every run is a dry run (prepared and logged, not sent). Daily after RunHour. Developed by RYZ Systems</summary>
public class Reminders(AppDb db, IConfiguration conf)
{
    const int DefaultEvery = 7, SlipStaleDays = 3;
    string? C(string key, string env) => conf[$"Smtp:{key}"] is { Length: > 0 } v ? v : Environment.GetEnvironmentVariable(env) is { Length: > 0 } e ? e : null;
    public string? Host => C("Host", "PALLET_SMTP_HOST");
    public string? Sender => C("From", "PALLET_SMTP_FROM") ?? C("User", "PALLET_SMTP_USER");
    public int RunHour => int.TryParse(C("RunHour", "PALLET_REMINDER_HOUR"), out var h) ? h : 9;
    public bool Configured => Host != null && Sender != null;

    static List<string> Addrs(string? s) => (s ?? "").Replace(',', ';').Split(';').Select(a => a.Trim()).Where(a => a.Contains('@')).ToList();

    public record PRow(string PalletNo, string? Tag, string? Type, string? Challan, DateTime? Dispatched, int Days, bool Overdue, int OverBy);
    public record Item(string Plant, string Customer, string Name, int Limit, int Every, List<string> To, List<string> Cc, string Kind, List<PRow> Pallets,
        int OverdueN, int Total, DateTime? LastSent, bool Due, string? Contact, string Subject);

    public async Task<List<Item>> Build(string? plant = null, bool force = false)
    {
        var now = DateTime.UtcNow; var stale = now.AddDays(-SlipStaleDays);
        var plants = await db.Plants.Where(x => x.Active).ToDictionaryAsync(x => x.Code);
        var q = db.Pallets.Where(x => x.Status == "AT_CUSTOMER" || x.Status == "IN_RETURN" && x.UpdatedAt < stale);
        if (plant != null) q = q.Where(x => x.HomePlant == plant);
        var o = new List<Item>();
        foreach (var grp in (await q.ToListAsync()).Where(x => x.CustomerCode is null || !plants.ContainsKey(x.CustomerCode)).GroupBy(x => (x.HomePlant, Cust: x.CustomerCode ?? "")).OrderBy(g => g.Key))
        {
            var (pl, cc) = grp.Key;
            var c = await db.Customers.FirstOrDefaultAsync(x => x.PlantCode == pl && x.Code == cc);
            if (c is null || !c.Active) continue;
            var limit = c.HoldingLimitDays is > 0 ? c.HoldingLimitDays.Value : plants.GetValueOrDefault(pl)?.HoldingDaysDefault ?? 30;
            var every = c.ReminderEveryDays is > 0 ? c.ReminderEveryDays.Value : DefaultEvery;
            var rows = grp.OrderBy(x => x.DispatchDate ?? now).Select(x =>
            {
                var d = x.DispatchDate is { } dd ? (int)Math.Floor((now - dd).TotalDays) : 0;
                return new PRow(x.PalletNo, x.CurrentTag, x.PalletType, x.ChallanRef, x.DispatchDate, d, d > limit, Math.Max(0, d - limit));
            }).ToList();
            var od = rows.Where(r => r.Overdue).ToList();
            if (od.Count == 0) continue;
            var last = (await db.Settings.FindAsync($"reminder_last:{pl}:{cc}"))?.Value;
            DateTime? lastDt = DateTime.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ld) ? ld : null;
            var due = force || lastDt is null || (now - lastDt.Value).TotalDays >= every;
            var escalate = c.EscalationDays is > 0 && od.Max(r => r.OverBy) > c.EscalationDays;
            var ccList = Addrs(c.EmailCc);
            if (escalate)
                ccList.AddRange((await db.Users.Include(u => u.Roles).Where(u => u.PlantCode == pl && u.Active && u.Email != null).ToListAsync())
                    .Where(u => u.RoleCodes.Contains("PADMIN") || u.RoleCodes.Contains("LOG")).Select(u => u.Email!));
            o.Add(new Item(pl, cc, c.Name, limit, every, Addrs(c.EmailTo), ccList.Distinct().Order().ToList(), escalate ? "ESCALATION" : "REMINDER", rows, od.Count, rows.Count,
                lastDt, due, c.ContactName, $"{(escalate ? "ESCALATION - " : "")}AIS Glass returnable pallets due for return - {c.Name} ({cc}) - {od.Count} pallet(s) overdue"));
        }
        return o;
    }

    public static string Render(Item i)
    {
        static string E(object? v) => WebUtility.HtmlEncode(v?.ToString() ?? "");
        var rows = string.Concat(i.Pallets.Where(r => r.Dispatched != null).Select(r =>
            $"<tr style='background:{(r.Overdue ? "#fff5f5" : "#fff")}'><td>{E(r.PalletNo)}</td><td>{E(r.Type)}</td><td>{E(r.Challan)}</td>" +
            $"<td>{r.Dispatched!.Value.ToString("dd-MMM-yy", CultureInfo.InvariantCulture)}</td><td style='text-align:right'>{r.Days}</td>" +
            $"<td style='text-align:right;color:{(r.Overdue ? "#b91c1c" : "#555")}'>{(r.OverBy > 0 ? r.OverBy : "")}</td></tr>"));
        return $"""
<html><body style="font-family:Arial,Helvetica,sans-serif;font-size:13px;color:#222">
<p>Dear {E(i.Contact ?? i.Name)},</p>
<p>As per our records, <b>{i.Total}</b> returnable pallet(s) of AIS Glass plant <b>{E(i.Plant)}</b> are with <b>{E(i.Name)}</b>,
of which <b style="color:#b91c1c">{i.OverdueN}</b> have exceeded the agreed holding period of <b>{i.Limit} days</b>.
Kindly arrange their return at the earliest and share the return slip / vehicle details.</p>
<table style="border-collapse:collapse;width:100%" border="1" cellpadding="4">
<tr style="background:#1e3a8a;color:#fff"><th>Pallet</th><th>Type</th><th>Our challan</th><th>Dispatched</th><th>Days</th><th>Over by</th></tr>{rows}</table>
<p>{(i.Kind == "ESCALATION" ? "<b style=\"color:#b91c1c\">This is an escalation: the plant management is copied.</b>" : "")}</p>
<p>Regards,<br>AIS Glass - plant {E(i.Plant)}<br><span style="color:#777;font-size:11px">Automatic message from AIS AssetTrack - Developed by RYZ Systems</span></p>
</body></html>
""";
    }

    async Task Send(Item i, string body)
    {
        using var m = new MailMessage { From = new MailAddress(Sender!), Subject = i.Subject, Body = body, IsBodyHtml = true };
        foreach (var a in i.To) m.To.Add(a);
        foreach (var a in i.Cc) m.CC.Add(a);
        using var smtp = new SmtpClient(Host!, int.TryParse(C("Port", "PALLET_SMTP_PORT"), out var port) ? port : 587)
        {
            EnableSsl = (C("Tls", "PALLET_SMTP_TLS") ?? "1") is "1" or "true" or "True", Timeout = 30000,
        };
        if (C("User", "PALLET_SMTP_USER") is { } u) smtp.Credentials = new NetworkCredential(u, C("Password", "PALLET_SMTP_PASS") ?? "");
        await smtp.SendMailAsync(m);
    }

    public async Task<Dictionary<string, object?>> Run(string? plant = null, bool force = false, bool? dry = null)
    {
        var isDry = dry ?? !Configured;
        int sent = 0, nDry = 0, failed = 0, skipped = 0;
        foreach (var i in await Build(plant, force))
        {
            var body = Render(i);
            var e = new EmailLog { PlantCode = i.Plant, CustomerCode = i.Customer, Kind = i.Kind, To = string.Join(";", i.To), Cc = string.Join(";", i.Cc),
                Subject = i.Subject, Pallets = i.Total, Overdue = i.OverdueN, Body = body };
            if (!i.Due) { (e.Status, e.Error) = ("SKIPPED", $"sent {i.LastSent:dd-MMM-yy}, every {i.Every} days"); skipped++; }
            else if (i.To.Count == 0) { (e.Status, e.Error) = ("SKIPPED", "no email address on the customer master"); skipped++; }
            else if (isDry) { e.Status = "DRY"; nDry++; }
            else
            {
                try { await Send(i, body); e.Status = "SENT"; sent++; }
                catch (Exception x) { (e.Status, e.Error) = ("FAILED", x.Message.Length > 300 ? x.Message[..300] : x.Message); failed++; }
            }
            if (e.Status == "SENT")              // a dry run (no SMTP yet) must not delay the first real reminder
            {
                var key = $"reminder_last:{i.Plant}:{i.Customer}";
                var row = await db.Settings.FindAsync(key); if (row is null) { row = new Setting { Key = key }; db.Settings.Add(row); }
                (row.Value, row.UpdatedAt) = (DateTime.UtcNow.ToString("o"), DateTime.UtcNow);
            }
            db.EmailLogs.Add(e);
        }
        await db.SaveChangesAsync();
        return new() { ["sent"] = sent, ["dry"] = nDry, ["failed"] = failed, ["skipped"] = skipped, ["dry_run"] = isDry };
    }

    /// <summary>Once a day after RunHour (server local time).</summary>
    public async Task<object?> DailyTick()
    {
        var now = DateTime.Now; if (now.Hour < RunHour) return null;
        var row = await db.Settings.FindAsync("reminders_last_run");
        if (row?.Value is { Length: >= 10 } v && v[..10] == now.ToString("yyyy-MM-dd")) return null;
        if (row is null) { row = new Setting { Key = "reminders_last_run" }; db.Settings.Add(row); }
        (row.Value, row.UpdatedAt) = (now.ToString("s"), DateTime.UtcNow);
        await db.SaveChangesAsync();
        return await Run();
    }
}
