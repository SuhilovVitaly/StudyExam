using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using StudyExam.Data;

var builder = WebApplication.CreateBuilder(args);
const int localPort = 7443;
var appServiceHost = builder.Configuration["WEBSITE_DEFAULT_HOSTNAME"] ?? builder.Configuration["WEBSITE_HOSTNAME"];
var hosted = !string.IsNullOrWhiteSpace(appServiceHost);
var expectedHost = hosted ? appServiceHost! : $"localhost:{localPort}";
var origin = $"https://{expectedHost}";
if (hosted)
{
    if (Uri.CheckHostName(expectedHost) != UriHostNameType.Dns ||
        !expectedHost.EndsWith(".azurewebsites.net", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Expected the default Azure App Service hostname.");
    builder.Configuration["AllowedHosts"] = expectedHost;
    var connectionString = builder.Configuration.GetConnectionString("StudyExam");
    if (string.IsNullOrWhiteSpace(connectionString))
        throw new InvalidOperationException("The StudyExam Azure SQL connection string is required.");
    builder.Services.AddDbContext<ApplicationDbContext>(options =>
    {
        var connection = new SqlConnection(connectionString)
        {
            RetryLogicProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(new SqlRetryLogicOption
            {
                NumberOfTries = 8,
                DeltaTime = TimeSpan.FromSeconds(10),
                TransientErrors = [40613] // Azure SQL serverless may be resuming.
            })
        };
        options.UseSqlServer(connection, contextOwnsConnection: true);
    });
}
else
{
    var state = Environment.GetEnvironmentVariable("YAEL_STATE_DIR") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StudyExam", "YAEL2");
    Directory.CreateDirectory(state);
    var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(state, "study.db")
    }.ToString();
    builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connectionString));
}
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = 65536;
    server.AddServerHeader = false;
    if (!hosted)
        server.Listen(IPAddress.Loopback, localPort, listener => listener.UseHttps());
});
builder.Services.Configure<Microsoft.AspNetCore.Builder.IISServerOptions>(options => options.MaxRequestBodySize = 65536);
builder.Services.AddAuthentication(o =>
{
    o.DefaultScheme = IdentityConstants.ApplicationScheme;
    o.DefaultSignInScheme = IdentityConstants.ExternalScheme;
}).AddIdentityCookies();
builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "__Host-Yael";
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.HttpOnly = true;
    o.ExpireTimeSpan = TimeSpan.FromMinutes(45);
    o.SlidingExpiration = false;
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
});
builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);
builder.Services.AddIdentityCore<ApplicationUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
    .AddEntityFrameworkStores<ApplicationDbContext>().AddSignInManager();
// Separate the token sessions cryptographically from older hardware-key cookies.
builder.Services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
    .Configure<IDataProtectionProvider>((options, provider) =>
        options.TicketDataFormat = new TicketDataFormat(provider.CreateProtector("StudyExam.TokenSession.v1")));
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddFixedWindowLimiter("login", limit => { limit.PermitLimit = 40; limit.Window = TimeSpan.FromMinutes(1); });
});
var app = builder.Build();
const string tokenProvider = "StudyExam.StringToken.v1";
const string tokenPrefix = "yael_";
static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    if (!hosted)
        await db.Database.EnsureCreatedAsync();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    if (builder.Configuration["revoke"] is { } revoke)
    {
        var user = await users.FindByNameAsync(revoke) ?? throw new Exception("Пользователь не найден.");
        user.LockoutEnabled = true;
        user.LockoutEnd = DateTimeOffset.MaxValue;
        if (!(await users.UpdateSecurityStampAsync(user)).Succeeded) throw new Exception("Ошибка блокировки.");
        Console.WriteLine("Доступ отозван.");
        return;
    }
    var rotate = builder.Configuration["rotate-token"];
    var issue = builder.Configuration["issue-token"];
    var name = rotate ?? issue ?? builder.Configuration["ensure-token"];
    if (name != null)
    {
        using var tx = await db.Database.BeginTransactionAsync();
        var user = await users.FindByNameAsync(name);
        if (user == null)
        {
            if (rotate != null) throw new InvalidOperationException("Пользователь не найден.");
            user = new ApplicationUser { UserName = name };
            if (!(await users.CreateAsync(user)).Succeeded) throw new InvalidOperationException("Недопустимое имя пользователя.");
        }
        if (await users.IsLockedOutAsync(user)) throw new InvalidOperationException("Доступ профиля отозван.");
        var existing = (await users.GetLoginsAsync(user)).SingleOrDefault(login => login.LoginProvider == tokenProvider);
        if (existing == null || rotate != null)
        {
            if (existing != null && !(await users.RemoveLoginAsync(user, tokenProvider, existing.ProviderKey)).Succeeded)
                throw new InvalidOperationException("Не удалось заменить токен.");
            var token = tokenPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (!(await users.AddLoginAsync(user, new UserLoginInfo(tokenProvider, Digest(token), null))).Succeeded ||
                !(await users.UpdateSecurityStampAsync(user)).Succeeded)
                throw new InvalidOperationException("Не удалось выдать токен.");
            await tx.CommitAsync();
            Console.WriteLine($"Токен для {name} (сохраните в менеджере паролей): {token}");
        }
        if (rotate != null || issue != null) return;
    }
}
app.Use(async (context, next) =>
{
    var request = context.Request;
    var headers = context.Response.Headers;
    headers.CacheControl = "no-store";
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    if (!string.Equals(request.Host.Value, expectedHost, StringComparison.OrdinalIgnoreCase) ||
        !request.IsHttps ||
        (request.Method == "POST" && (request.Headers.Origin != origin || request.Headers["X-Study-Request"] != "1")))
    { context.Response.StatusCode = 403; return; }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

var auth = app.MapGroup("/auth").RequireRateLimiting("login");
auth.MapPost("/login", async (TokenLogin body, UserManager<ApplicationUser> users, SignInManager<ApplicationUser> sign) =>
{
    var token = body.Token;
    if (token == null || token.Length != tokenPrefix.Length + 64 || !token.StartsWith(tokenPrefix, StringComparison.Ordinal) ||
        token.AsSpan(tokenPrefix.Length).ContainsAnyExcept("0123456789ABCDEF"))
        return Results.Unauthorized();
    var user = await users.FindByLoginAsync(tokenProvider, Digest(token));
    if (user == null || await users.IsLockedOutAsync(user)) return Results.Unauthorized();
    await sign.SignInAsync(user, isPersistent: false);
    return Results.NoContent();
});
auth.MapPost("/logout", async (SignInManager<ApplicationUser> sign) => { await sign.SignOutAsync(); return Results.Ok(); });
ExamEndpoints.Map(app);
await app.RunAsync();

record TokenLogin(string? Token);
