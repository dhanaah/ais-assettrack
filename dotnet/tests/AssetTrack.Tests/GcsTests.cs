using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AssetTrack.Api.Data;
using AssetTrack.Api.Gcs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetTrack.Tests;

/// <summary>GCS file reading - same results as the Python server (audit section 32 + real ERP files). Developed by RYZ Systems</summary>
public class GcsTests : IDisposable
{
    readonly string dbFile = Path.Combine(Path.GetTempPath(), $"atg_{Guid.NewGuid():N}.db");
    readonly WebApplicationFactory<Program> app;
    readonly HttpClient c;
    string tok = "";

    public GcsTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:AssetTrack", $"Data Source={dbFile}");
            b.UseSetting("Database:Provider", "Sqlite");
            b.UseSetting("AssetTrack:JwtSecret", new string('G', 40));
        });
        c = app.CreateClient();
        using var s = app.Services.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDb>();
        db.Plants.Add(new Plant { Code = "AAC", Name = "Chennai", GcsPlantName = "Chennai" });
        db.SaveChanges();
    }
    public void Dispose() { c.Dispose(); app.Dispose(); try { File.Delete(dbFile); } catch { } }
    static async Task<JsonElement> J(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Theory]
    [InlineData("21-OCT-26")] [InlineData("21-Oct-2026 11:03")] [InlineData("2026-10-21T11:03:52")] [InlineData("21/10/2026")]
    [InlineData("21-10-26")] [InlineData("20261021")] [InlineData("46316")] [InlineData("2026-10-21 00:00:00")] [InlineData("21.10.2026")]
    [InlineData("21 Oct 2026")] [InlineData("10/21/2026")]
    public void Every_erp_date_layout(string s) => Assert.Equal(new DateTime(2026, 10, 21), GcsReader.Date(s));

    [Fact]
    public void Dates_two_digit_year_blanks_cancel_lpn()
    {
        Assert.Equal(new DateTime(2026, 10, 9), GcsReader.Date("09/10/26"));
        Assert.All(new[] { "", "-", "NA", null, "garbage" }, x => Assert.Null(GcsReader.Date(x)));
        Assert.False(GcsReader.IsCancelled(new() { ["cancelled_date"] = "01-JAN-1900" }));
        Assert.True(GcsReader.IsCancelled(new() { ["cancelled_date"] = "21-OCT-26" }));
        Assert.False(GcsReader.IsCancelled(new() { ["status"] = "NOT CANCELLED" }));
        Assert.Equal(("P10266528972", "F.2948"), GcsReader.LpnParts("F.2948.P10266528972"));
        Assert.Equal("21-OCT-26", GcsReader.Lookup([new("TRX_DATE", "21-OCT-26")])["invoice_date"]);
    }

    async Task Admin()
    {
        var t = (await J(await c.PostAsJsonAsync("/api/v1/auth/login", new { user_id = "admin", password = "Admin@123" }))).GetProperty("token").GetString();
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/change-password") { Content = JsonContent.Create(new { old_password = "Admin@123", new_password = "Admin@2026x" }) };
        r.Headers.Authorization = new("Bearer", t);
        tok = (await J(await c.SendAsync(r))).GetProperty("token").GetString()!;
    }
    async Task<JsonElement> Upload(string name, byte[] data)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(data), "file", name }, { new StringContent("AAC"), "plant" } };
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/v1/integrations/gcs-inbox/upload") { Content = form };
        r.Headers.Authorization = new("Bearer", tok);
        return await J(await c.SendAsync(r));
    }
    async Task<JsonElement> Get(string url)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, url); r.Headers.Authorization = new("Bearer", tok);
        return await J(await c.SendAsync(r));
    }
    static byte[] Fx(string n) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", n));

    [Fact]
    public async Task Erp_file_9671_makes_loading_sheet_with_invoice_dates()
    {
        await Admin();
        var r = await Upload("FGCHN2627_9671.csv", Fx("FGCHN2627_9671.csv"));
        Assert.Equal(1, r.GetProperty("created").GetInt32());
        var k = await Get("/api/v1/picklists/GCS-AAC-FGCHN26279671");
        Assert.Equal("TN87F1098", k.GetProperty("vehicle_no").GetString());
        Assert.Equal("604113950 +1", k.GetProperty("invoice_no").GetString());
        Assert.Equal(5, k.GetProperty("gcs_lpns").GetArrayLength());
        Assert.Equal(5, k.GetProperty("qty").GetInt32());                    // 5 pallet refs
        Assert.All(k.GetProperty("items").EnumerateArray(), it => Assert.StartsWith("2026-08-28", it.GetProperty("invoice_date").GetString()));
        Assert.StartsWith("2026-08-28T17:46:55", k.GetProperty("gp_date").GetString());
    }

    [Fact]
    public async Task Excel_saved_file_dates_and_auto_customer_transporter()
    {
        await Admin();
        await Upload("RARBGJF.CSV", Fx("RARBGJF.CSV"));
        var k = await Get("/api/v1/picklists/GCS-AAC-FGCHN2627098789");
        Assert.All(k.GetProperty("items").EnumerateArray(), it => Assert.StartsWith("2026-10-21", it.GetProperty("invoice_date").GetString()));
        Assert.Equal("HYUNDAI", k.GetProperty("customer_code").GetString());
        Assert.Equal("SRIRAGAVENDR", k.GetProperty("transporter_code").GetString());
    }

    [Fact]
    public async Task Cancel_then_resend_opens_again()
    {
        await Admin();
        var hdr = "GATE_PASS_NUMBER,VEHICLE_NUM,CUSTOMER_NAME,INVOICE_NO,ITEM_CODE,LINE_QUANTITY,STATUS,CANCELLED_DATE\n";
        await Upload("a.csv", Encoding.UTF8.GetBytes(hdr + "FGCHN2627/1,TN01AB1234,ACME LTD,6001,P1,10,,\n"));
        var r = await Upload("b.csv", Encoding.UTF8.GetBytes(hdr + "FGCHN2627/1,TN01AB1234,ACME LTD,6001,P1,10,CANCELLED,21-OCT-2026\n"));
        Assert.Equal(1, r.GetProperty("cancelled").GetInt32());
        Assert.Equal("CANCELLED", (await Get("/api/v1/picklists/GCS-AAC-FGCHN26271")).GetProperty("status").GetString());
        await Upload("c.csv", Encoding.UTF8.GetBytes(hdr + "FGCHN2627/1,TN01AB1234,ACME LTD,6001,P1,10,,\n"));
        Assert.Equal("OPEN", (await Get("/api/v1/picklists/GCS-AAC-FGCHN26271")).GetProperty("status").GetString());
    }
}
