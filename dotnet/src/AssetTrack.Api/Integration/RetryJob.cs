using AssetTrack.Api.Data;
using AssetTrack.Api.Pallets;
using Microsoft.EntityFrameworkCore;

namespace AssetTrack.Api.Integration;

/// <summary>Every 5 minutes: EBS sub-inventory transfers not yet confirmed, then the retry queue (sales order, GCS inward create / close)
/// - same as integration.run_retries. Off with AssetTrack:RetryJob = 0. Developed by RYZ Systems</summary>
public class RetryJob(IServiceScopeFactory scopes, ILogger<RetryJob> log, IConfiguration cfg) : BackgroundService
{
    public static async Task<object> RunOnce(IServiceProvider sp, int maxAttempts = 50)
    {
        var db = sp.GetRequiredService<AppDb>(); var ebs = sp.GetRequiredService<Ebs>(); var pdi = sp.GetRequiredService<Pdi>();
        await pdi.ProcessTxns();
        int done = 0, failed = 0;
        foreach (var q in await db.RetryQueue.Where(x => x.Status == "PENDING").ToListAsync())
        {
            q.Attempts++; var ok = false; var msg = "";
            switch (q.Kind)
            {
                case "EBS_SO":
                    if (await db.PickLists.FindAsync(q.Ref) is { Status: "SO_PENDING" } k)
                    {
                        string? so; (ok, so, msg) = await ebs.PostSaleOrder(k);
                        if (ok) await pdi.OnSoCreated(k, so!);
                    }
                    else ok = true;
                    break;
                case "GCS_IN_GE":
                    if (await db.GateEntries.FindAsync(q.Ref) is { } ge)
                    {
                        string? g; (ok, g, msg) = await ebs.CreateGcsInward(ge.RefNo, ge.PlantCode, ge.VehicleNo, ge.Qty, ge.FromParty);
                        if (ok) { ge.GcsInNo = g; if (await db.ReturnSlips.FindAsync(ge.RefNo) is { } sl) sl.GcsInNo = g; }
                    }
                    else ok = true;
                    break;
                case "GCS_IN_CLOSE":
                    if (await db.ReturnSlips.FindAsync(q.Ref) is { } sl2)
                    {
                        ok = await ebs.CloseGcsInward(sl2, await db.ReturnSlipLines.CountAsync(x => x.SlipNo == sl2.SlipNo && x.Received), queueOnFail: false);
                        if (!ok) msg = "GCS inward close failed - see the integration log";
                    }
                    else ok = true;
                    break;
                default: ok = ebs.ModeName != "OFF"; msg = "noted"; break;
            }
            if (ok) { q.Status = "DONE"; done++; }
            else { q.LastError = msg.Length > 500 ? msg[..500] : msg; if (q.Attempts >= maxAttempts) { q.Status = "FAILED"; failed++; } }
        }
        await db.SaveChangesAsync();
        return new { done, failed };
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (cfg["AssetTrack:RetryJob"] == "0") return;
        await Task.Delay(TimeSpan.FromSeconds(30), stop);
        while (!stop.IsCancellationRequested)
        {
            try { using var s = scopes.CreateScope(); await RunOnce(s.ServiceProvider); }
            catch (Exception e) { log.LogWarning("retry job: {E}", e.Message); }
            try                                  // customer reminder mails: once a day after the run hour
            {
                using var s = scopes.CreateScope();
                if (await s.ServiceProvider.GetRequiredService<AssetTrack.Api.Reports.Reminders>().DailyTick() is { } res) log.LogInformation("daily reminders: {R}", res);
            }
            catch (Exception e) { log.LogWarning("reminders: {E}", e.Message); }
            await Task.Delay(TimeSpan.FromMinutes(5), stop);
        }
    }
}
