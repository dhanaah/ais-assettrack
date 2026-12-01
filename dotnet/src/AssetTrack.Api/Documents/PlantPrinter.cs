using System.Diagnostics;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using AssetTrack.Api.Data;

namespace AssetTrack.Api.Documents;

/// <summary>Gate pass (GCS) + pallet challan PDFs: kept in gcs_docs\ beside the site and printed on the plant printer in the
/// background (the HHT is not held up). Plant master: gcs_print_mode OFF / RAW9100 (printer IP[:port], PDF sent direct) /
/// WINDOWS (printer name; silent print with tools\SumatraPDF.exe, else the Windows "printto" verb). Same as gcsprint.py.
/// Developed by RYZ Systems</summary>
public class PlantPrinter(IServiceScopeFactory scopes, IWebHostEnvironment env, ILogger<PlantPrinter> log)
{
    public string DocsDir
    {
        get { var d = Path.Combine(env.ContentRootPath, "gcs_docs"); Directory.CreateDirectory(d); return d; }
    }
    static string Safe(string s) => Regex.Replace(s, "[^A-Za-z0-9]+", "_");
    public string GcsPath(PickList k) => Path.Combine(DocsDir, $"GCS_{Safe(k.PlantCode + "_" + (k.GcsNo ?? k.PicklistNo))}.pdf");
    public string ChallanPath(PickList k) => Path.Combine(DocsDir, $"CHALLAN_{Safe(k.ChallanNo ?? k.PicklistNo)}.pdf");

    /// <summary>Returns "off" or "queued on PRINTER"; builds and prints in the background.</summary>
    public string Queue(string picklistNo, int? userPk, string qr, Plant plant, bool doPrint = true)
    {
        var mode = (plant.GcsPrintMode ?? "OFF").ToUpperInvariant(); var printer = plant.GcsPrinter?.Trim();
        var on = doPrint && mode != "OFF" && !string.IsNullOrEmpty(printer);
        if (!on) return "off";                 // the PDFs are built on demand by gcs.pdf / challan.pdf
        _ = Task.Run(async () =>
        {
            try
            {
                using var sc = scopes.CreateScope();
                var db = sc.ServiceProvider.GetRequiredService<AppDb>();
                var k = (await db.PickLists.FindAsync(picklistNo))!;
                var user = userPk is null ? null : await db.Users.FindAsync(userPk.Value);
                var gp = GcsPath(k);
                await File.WriteAllBytesAsync(gp, await sc.ServiceProvider.GetRequiredService<GatePassPdf>().Build(k, user, qr));
                string? cp = null;
                if (k.ChallanNo != null) { cp = ChallanPath(k); await File.WriteAllBytesAsync(cp, await sc.ServiceProvider.GetRequiredService<ChallanPdf>().Build(k, user)); }
                if (!on) return;
                var pl = (await db.Plants.FindAsync(k.PlantCode))!;
                var (ok, msg) = await Print(gp, pl);
                Log(db, "GCS", picklistNo, ok, msg);
                if (cp != null) { var (ok2, msg2) = await Print(cp, pl, 1); Log(db, "CHALLAN", picklistNo, ok2, msg2); }   // copies are inside the challan PDF
                await db.SaveChangesAsync();
                log.LogInformation("GCS print {No}: {Msg}", picklistNo, msg);
            }
            catch (Exception e) { log.LogError(e, "GCS print {No} failed", picklistNo); }
        });
        return on ? $"queued on {printer}" : "off";
    }

    public string QueueChallan(string picklistNo, int? userPk, Plant plant)
    {
        var mode = (plant.GcsPrintMode ?? "OFF").ToUpperInvariant(); var printer = plant.GcsPrinter?.Trim();
        var on = mode != "OFF" && !string.IsNullOrEmpty(printer);
        if (!on) return "off";
        _ = Task.Run(async () =>
        {
            try
            {
                using var sc = scopes.CreateScope();
                var db = sc.ServiceProvider.GetRequiredService<AppDb>();
                var k = (await db.PickLists.FindAsync(picklistNo))!;
                var user = userPk is null ? null : await db.Users.FindAsync(userPk.Value);
                var cp = ChallanPath(k);
                await File.WriteAllBytesAsync(cp, await sc.ServiceProvider.GetRequiredService<ChallanPdf>().Build(k, user));
                if (!on) return;
                var (ok, msg) = await Print(cp, (await db.Plants.FindAsync(k.PlantCode))!, 1);
                Log(db, "CHALLAN", picklistNo, ok, msg); await db.SaveChangesAsync();
            }
            catch (Exception e) { log.LogError(e, "Challan print {No} failed", picklistNo); }
        });
        return on ? $"queued on {printer}" : "off";
    }

    static void Log(AppDb db, string op, string reference, bool ok, string msg) =>
        db.IntegrationLogs.Add(new IntegrationLog { System = "PRINT", Op = op, Ref = reference, Ok = ok ? 1 : 0, Message = msg.Length > 500 ? msg[..500] : msg });

    public async Task<(bool Ok, string Msg)> Print(string path, Plant plant, int? copies = null)
    {
        var mode = (plant.GcsPrintMode ?? "OFF").ToUpperInvariant(); var target = (plant.GcsPrinter ?? "").Trim();
        var n = Math.Max(1, copies ?? plant.GcsCopies ?? 1);
        if (mode == "OFF" || target.Length == 0) return (false, "automatic printing is OFF for this plant (Masters > Plants > GCS printer)");
        try
        {
            if (mode == "RAW9100")
            {
                var parts = target.Split(':'); var port = parts.Length > 1 && int.TryParse(parts[1], out var pt) ? pt : 9100;
                var data = await File.ReadAllBytesAsync(path);
                for (var i = 0; i < n; i++)
                {
                    using var tc = new TcpClient(); using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await tc.ConnectAsync(parts[0], port, cts.Token);
                    await tc.GetStream().WriteAsync(data, cts.Token);
                }
                return (true, $"sent to {target} (raw)");
            }
            if (mode == "WINDOWS")
            {
                if (!OperatingSystem.IsWindows()) return (false, "Windows printing only works on the Windows server");
                var exe = new[] { Path.Combine(env.ContentRootPath, "tools", "SumatraPDF.exe"), Path.Combine(AppContext.BaseDirectory, "tools", "SumatraPDF.exe") }.FirstOrDefault(File.Exists);
                for (var i = 0; i < n; i++)
                {
                    var psi = exe != null
                        ? new ProcessStartInfo(exe) { ArgumentList = { "-print-to", target, "-silent", "-exit-when-done", path }, CreateNoWindow = true, UseShellExecute = false }
                        : new ProcessStartInfo(path) { Verb = "printto", Arguments = $"\"{target}\"", UseShellExecute = true, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
                    using var pr = Process.Start(psi);
                    if (pr == null) return (false, "Windows could not print - put SumatraPDF.exe in the tools folder or set a default PDF app");
                    if (exe != null && !pr.WaitForExit(90_000)) { try { pr.Kill(); } catch { } return (false, "printing timed out after 90 s"); }
                }
                return (true, exe != null ? $"printed on {target} (SumatraPDF)" : $"sent to {target} (Windows print)");
            }
            return (false, $"unknown print mode {mode}");
        }
        catch (Exception e) { var m = e.Message; return (false, m.Length > 200 ? m[..200] : m); }
    }
}
