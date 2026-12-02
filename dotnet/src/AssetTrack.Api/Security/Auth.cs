using System.Net;
using System.Text;
using AssetTrack.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AssetTrack.Api.Security;

public class ServerOptions
{
    public string JwtSecret { get; set; } = "";
    public int TokenHours { get; set; } = 12;
    public int MaxFailedLogins { get; set; } = 5;
    public int LockMinutes { get; set; } = 30;
    public string AdminUser { get; set; } = "admin";
    public string AdminPass { get; set; } = "Admin@123";
    public string MinClient { get; set; } = "1.6.0";
    public string PicklistSource { get; set; } = "BENCH";
}

/// <summary>Signed-in user with permissions and plant scope (same rules as security.Principal).</summary>
public class Principal(User user, HashSet<string> perms)
{
    public User User { get; } = user;
    public HashSet<string> Perms { get; } = perms;
    public string? Plant { get; set; } = user.PlantCode;
    public bool Has(string p) => Perms.Contains(p);
    public string? ScopePlant(string? requested) => Plant ?? requested;
    public bool Hht { get; set; }
    /// <summary>hht(perm): only from a registered HHT (x-device: HHT + x-device-id), with the permission.</summary>
    public void RequireHht(string? perm = null)
    {
        if (!Hht) throw new ApiError(403, "Operations are allowed only from the HHT app. The web / server is for masters, uploads, reports, dashboard, live view and challan printing.");
        if (perm != null) Require(perm);
    }
    public void RequireAny(params string[] ps) { if (!ps.Any(Has)) throw new ApiError(403, $"Permission {string.Join(" / ", ps)} required"); }
    public void Require(string p) { if (!Perms.Contains(p)) throw new ApiError(403, $"Permission {p} required"); }
    public void RequirePlant(string? plant) { if (Plant != null && plant != Plant) throw new ApiError(403, "Plant restriction: not your plant"); }
}

/// <summary>Tokens are compatible with the Python server: HS256, same secret.key, same claims (sub, uid, exp, pv, typ).
/// A sign-in made on one server works on the other during the parallel run.</summary>
public class AuthService(AppDb db, ServerOptions opt)
{
    static readonly string Dummy = BCrypt.Net.BCrypt.HashPassword("not-a-user-password");
    SymmetricSecurityKey Key => new(Encoding.UTF8.GetBytes(opt.JwtSecret));

    public static string HashPw(string p) => BCrypt.Net.BCrypt.HashPassword(p);
    public static bool CheckPw(string p, string? h)
    {
        try { return h != null && BCrypt.Net.BCrypt.Verify(p, h); } catch { return false; }
    }
    public static void BurnTime(string p) => CheckPw(p, Dummy);

    public static void PwRule(string? pw)
    {
        if (pw is null || pw.Length < 8 || !pw.Any(char.IsDigit) || !pw.Any(char.IsLetter))
            throw new ApiError(400, "Password must be at least 8 characters with letters and digits");
    }

    static string Pv(User u) => (u.PasswordHash ?? "") is var h && h.Length > 10 ? h[^10..] : h;

    string Make(User u, TimeSpan life, bool ticket)
    {
        var claims = new Dictionary<string, object> { ["sub"] = u.UserId, ["uid"] = u.Id, ["pv"] = Pv(u) };
        if (ticket) claims["typ"] = "tkt";
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims, Expires = DateTime.UtcNow.Add(life), NotBefore = null, IssuedAt = null,
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256)
        });
    }
    public string MakeToken(User u) => Make(u, TimeSpan.FromHours(opt.TokenHours), false);
    public string MakeTicket(User u) => Make(u, TimeSpan.FromMinutes(2), true);

    /// <summary>Customer staff sign-in on a paired customer HHT (typ "cust", never valid on the AIS API).</summary>
    public string MakeCustToken(User u, string cust, int days) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Claims = new Dictionary<string, object> { ["sub"] = u.UserId, ["typ"] = "cust", ["cust"] = cust, ["pv"] = Pv(u) },
        Expires = DateTime.UtcNow.AddDays(days), NotBefore = null, IssuedAt = null, SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
    });

    /// <summary>Staff user id of a customer-HHT sign-in, or null (missing / expired / other customer / password changed / disabled).</summary>
    public async Task<string?> CustStaff(string? tok, Customer c)
    {
        if (string.IsNullOrEmpty(tok)) return null;
        var r = await new JsonWebTokenHandler().ValidateTokenAsync(tok, new TokenValidationParameters
        {
            IssuerSigningKey = Key, ValidateIssuer = false, ValidateAudience = false, ValidateLifetime = true, ClockSkew = TimeSpan.Zero, ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
        });
        if (!r.IsValid || (r.Claims.TryGetValue("typ", out var ty) ? ty as string : null) != "cust" || (r.Claims.TryGetValue("cust", out var cu) ? cu as string : null) != $"{c.PlantCode}/{c.Code}") return null;
        var sub = r.Claims["sub"] as string;
        var u = await db.Users.FirstOrDefaultAsync(x => x.UserId == sub);
        if (u is null || !u.Active || u.CustomerCode != c.Code) return null;
        if (r.Claims.TryGetValue("pv", out var pv) && pv as string != Pv(u)) return null;
        return sub;
    }

    public string Sign(string body) => Gcs.Loading.Sig(body, opt.JwtSecret);
    public string DeviceSignKey(int id) => Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(opt.JwtSecret), Encoding.UTF8.GetBytes($"DEVSIGN|{id}"))).ToLowerInvariant()[..32];

    public async Task<User> DecodeUser(string raw, bool ticket)
    {
        var r = await new JsonWebTokenHandler().ValidateTokenAsync(raw, new TokenValidationParameters
        {
            IssuerSigningKey = Key, ValidateIssuer = false, ValidateAudience = false, ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero, ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
        });
        if (!r.IsValid)
            throw new ApiError(401, r.Exception is SecurityTokenExpiredException
                ? (ticket ? "Link expired - open it again" : "Session expired, login again") : "Invalid token");
        var c = r.Claims;
        if ((c.TryGetValue("typ", out var t) && (t as string) == "tkt") != ticket || (t as string) == "cust" || !c.ContainsKey("uid")) throw new ApiError(401, "Invalid token");
        var uid = Convert.ToInt32(c["uid"]);
        var user = await db.Users.Include(x => x.Roles).FirstOrDefaultAsync(x => x.Id == uid);
        if (user is null || !user.Active) throw new ApiError(401, "User inactive");
        if (!c.TryGetValue("pv", out var pv) || (pv as string) != Pv(user)) throw new ApiError(401, "Password changed - login again");
        return user;
    }

    public async Task<HashSet<string>> LoadPerms(User u)
    {
        if (u.PermsOverride != null)
            return u.PermsOverride.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        var codes = u.Roles.Select(r => r.RoleCode).ToList();
        if (codes.Count == 0) return [];
        var rows = await db.RolePermissions.Where(x => codes.Contains(x.RoleCode)).Select(x => x.Perm).ToListAsync();
        return rows.ToHashSet();
    }

    public async Task<List<string>> AllowedPlants(User u)
    {
        if (u.CustomerCode != null) return u.PlantCode != null ? [u.PlantCode] : [];
        if (u.PlantCode == null)
            return await db.Plants.Where(x => x.Active != false).OrderBy(x => x.Code).Select(x => x.Code).ToListAsync();
        var extra = (u.ExtraPlants ?? "").Replace(',', ';').Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToUpperInvariant()).Where(x => x != u.PlantCode).ToList();
        var known = await db.Plants.Where(x => extra.Contains(x.Code)).Select(x => x.Code).ToListAsync();
        return [u.PlantCode, .. extra.Where(known.Contains)];
    }

    public static bool IsHht(HttpRequest r) =>
        string.Equals(r.Headers["x-device"], "HHT", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(r.Headers["x-device-id"]);

    // loopback = on the server PC itself (also through IIS on the same server); no address = in-process test host only
    // also the server's own address (e.g. http://aischnawip2:8101 opened on the server) and IPv4 written as IPv6 (::ffff:127.0.0.1)
    public static bool IsLocal(HttpContext ctx)
    {
        if (ctx.Connection.RemoteIpAddress is not { } ip) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        var local = ctx.Connection.LocalIpAddress is { } l && l.IsIPv4MappedToIPv6 ? l.MapToIPv4() : ctx.Connection.LocalIpAddress;
        return local != null && ip.Equals(local);
    }

    static readonly string[] PwFreeGets = ["/api/v1/roles", "/api/v1/perm-groups", "/api/v1/plants"];

    /// <summary>current_user(): sign-in token (Bearer) or a 2-minute link ticket (?tok=) for GET prints / downloads.</summary>
    public async Task<Principal> Current(HttpContext ctx)
    {
        var req = ctx.Request;
        var auth = req.Headers.Authorization.ToString();
        var bearer = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
        var raw = bearer ?? req.Query["tok"].ToString();
        if (string.IsNullOrEmpty(raw)) throw new ApiError(401, "Login required");
        var path = req.Path.Value ?? "";
        if (bearer is null && (req.Method != "GET" || path.StartsWith("/api/v1/auth/"))) throw new ApiError(401, "Login required");
        var user = await DecodeUser(raw, ticket: bearer is null);
        if (user.MustChangePw && (user.UserId == opt.AdminUser || !IsHht(req)) && !path.StartsWith("/api/v1/auth/")
            && !(req.Method == "GET" && PwFreeGets.Contains(path)))
            throw new ApiError(403, "Change your password first (Users > My account)");
        var p = new Principal(user, await LoadPerms(user)) { Hht = IsHht(req) };
        var want = req.Headers["x-plant"].ToString().Trim().ToUpperInvariant();
        if (want.Length > 0 && want != (user.PlantCode ?? ""))
        {
            if (!(await AllowedPlants(user)).Contains(want)) throw new ApiError(403, $"User {user.UserId} is not allowed for plant {want}");
            p.Plant = want;
        }
        return p;
    }

    public void Audit(Principal? p, string action, string? entity = null, string? entityId = null, HttpContext? ctx = null, string? plant = null,
                      object? oldValue = null, object? newValue = null) =>
        db.AuditLog.Add(new AuditLog
        {
            UserId = p?.User.UserId, PlantCode = plant ?? p?.Plant, Action = action, Entity = entity, EntityId = entityId,
            Ip = ctx?.Connection.RemoteIpAddress?.ToString(),
            OldValue = oldValue is null ? null : System.Text.Json.JsonSerializer.Serialize(oldValue),
            NewValue = newValue is null ? null : System.Text.Json.JsonSerializer.Serialize(newValue)
        });

    public static bool ClientOk(string? v, string min) => string.IsNullOrWhiteSpace(v) || Ver(v).CompareTo(Ver(min)) >= 0;
    static Version Ver(string? v) => Version.TryParse((v ?? "0").Split('-')[0] is var s && s.Contains('.') ? s : s + ".0", out var x) ? x : new Version(0, 0);
}
