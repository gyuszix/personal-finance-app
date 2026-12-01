using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using PersonalFinance.Api.Data;
using PersonalFinance.Api.Entities;
using Going.Plaid;
using PersonalFinance.Api.Authorization;
using Microsoft.AspNetCore.Authorization;
using PersonalFinance.Api.Services;
using PersonalFinance.Api.Services.Auth;
using PersonalFinance.Api.Services.Webhooks;
using PersonalFinance.Api.Services.Encryption;
using Asp.Versioning;

namespace PersonalFinance.Api.Extensions;

public static class ServiceExtensions
{
    public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        services.AddHttpContextAccessor();

        // Postgres everywhere, tests included (Testcontainers, #111) - SQLite
        // didn't enforce numeric precision, run our migrations, or support
        // the Postgres features later issues rely on (RLS, row locks).
        // The API connects as pf_app, which row-level security applies to;
        // schema changes need the owner, so EF tooling (dotnet ef) uses
        // ConnectionStrings:Migrations when it's set (#119).
        // Read when the options are built, not here, so configuration added
        // after registration (WebApplicationFactory) is honoured.
        services.AddSingleton<RlsSessionInterceptor>();
        services.AddDbContext<AppDbContext>((sp, options) =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var connectionString = EF.IsDesignTime
                ? configuration.GetConnectionString("Migrations") ?? configuration.GetConnectionString("Default")
                : configuration.GetConnectionString("Default");
            options.UseNpgsql(connectionString).AddInterceptors(sp.GetRequiredService<RlsSessionInterceptor>());
        });

        return services;
    }

    public static IServiceCollection AddIdentityServices(this IServiceCollection services)
    {
        services.AddIdentityApiEndpoints<User>(options =>
            {
                // Counted on wrong passwords and wrong MFA codes in /auth/login
                // (#117): 5 tries per 15 minutes makes guessing a 6-digit TOTP
                // (1 in a million per try) hopeless.
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                options.Lockout.AllowedForNewUsers = true;
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<AppDbContext>();
        services.AddScoped<TotpVerifier>();
        // TOTP secrets and recovery codes envelope-encrypted at rest (#120).
        services.Replace(ServiceDescriptor.Scoped<IUserStore<User>, ProtectedUserStore>());

        return services;
    }

    public static IServiceCollection AddJwtAuthentication(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<JwtOptions>(config.GetSection("Jwt"));
        services.AddScoped<TokenService>();
        services.AddScoped<AuditLog>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                // The default 5 minutes would stretch a 10-minute token to 15.
                ClockSkew = TimeSpan.FromSeconds(30),
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = config["Jwt:Issuer"],
                ValidAudience = config["Jwt:Audience"],
                IssuerSigningKey = new SymmetricSecurityKey(
                    Encoding.UTF8.GetBytes(config["Jwt:Key"]!))
            };

            // SignalR clients can't easily set a custom Authorization header on
            // the WebSocket handshake, so accept the token via query string
            // specifically for hub connections (?access_token=...). Everything
            // else still needs a real Authorization: Bearer header.
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var accessToken = context.Request.Query["access_token"];
                    if (!string.IsNullOrEmpty(accessToken) &&
                        context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                    {
                        context.Token = accessToken;
                    }

                    return Task.CompletedTask;
                }
            };
        });

        services.AddAuthorization(options =>
        {
            options.AddPolicy("ResourceOwner", policy => policy.Requirements.Add(new ResourceOwnerRequirement()));
        });

        services.AddScoped<IAuthorizationHandler, TransactionOwnerHandler>();

        return services;
    }

    public static IServiceCollection AddApiVersioningSetup(this IServiceCollection services)
    {
        services.AddApiVersioning(options =>
        {
            options.DefaultApiVersion = new Asp.Versioning.ApiVersion(1.0);
            options.AssumeDefaultVersionWhenUnspecified = true;
            options.ReportApiVersions = true;
            options.ApiVersionReader = new UrlSegmentApiVersionReader();
        });

        return services;
    }

    public static IServiceCollection AddRateLimitingSetup(this IServiceCollection services, IWebHostEnvironment env)
    {
        // Integration tests hammer /auth/register and /auth/login in rapid
        // succession from the same test-host "IP" as normal, correct behavior -
        // that's not what this is meant to catch, so use effectively-unlimited
        // limits in Testing rather than fighting the test suite. The policies
        // still exist structurally (RequireRateLimiting("auth") needs the named
        // policy registered either way), just not restrictive.
        var isTesting = env.IsEnvironment("Testing");
        var authPermitLimit = isTesting ? int.MaxValue : 10;
        var globalPermitLimit = isTesting ? int.MaxValue : 200;

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // Stricter policy for auth endpoints (login/register) - guards
            // against credential brute-forcing and mass account creation.
            // Partitioned per client IP so one abusive caller doesn't affect others.
            options.AddPolicy("auth", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: GetClientIp(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = authPermitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));

            // General-purpose limiter for everything else, also per client IP.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: GetClientIp(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = globalPermitLimit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
        });

        return services;
    }

    private static string GetClientIp(HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString() ?? IPAddress.None.ToString();

    public static IServiceCollection AddRealtimeUpdates(this IServiceCollection services)
    {
        services.AddSignalR();
        services.AddSingleton<SyncNotifier>();

        return services;
    }

    public static IServiceCollection AddPlaidIntegration(this IServiceCollection services, IConfiguration config)
    {
        services.AddScoped<PlaidSyncService>();
        services.AddScoped<BalanceSnapshotService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<PlaidInstitutionService>();
        services.Configure<PlaidOptions>(config.GetSection("Plaid"));
        services.AddHttpClient();
        // Through IHttpClientFactory, so handler lifetimes are managed and
        // tests can put a fake Plaid behind the real SDK (#114).
        services.AddSingleton<PlaidClient>(sp => new PlaidClient(
            sp.GetRequiredService<IOptions<PlaidOptions>>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILogger<PlaidClient>>()));
        // Data Protection encrypts the stored Plaid access tokens, so its key
        // ring must outlive the process and be shared by every instance -
        // lose it and every token stops decrypting (#57). The framework
        // default (~/.aspnet/DataProtection-Keys) is fine on a dev machine;
        // a container or multi-instance host should set DataProtection:KeysPath
        // to a persistent, shared directory.
        // Read when options are built, not here, so configuration added after
        // registration (e.g. by WebApplicationFactory) is honoured too.
        services.AddDataProtection();
        services.AddOptions<KeyManagementOptions>()
            .Configure<IConfiguration, ILoggerFactory>((options, configuration, loggerFactory) =>
            {
                var keysPath = configuration["DataProtection:KeysPath"];
                if (!string.IsNullOrEmpty(keysPath))
                {
                    options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(keysPath), loggerFactory);
                }
            });
        // Envelope encryption (#120): the KEK provider is the one piece to swap
        // for a managed KMS in production - see docs/KEY_MANAGEMENT.md.
        services.AddSingleton<IKeyEncryptionKeyProvider, LocalKeyEncryptionKeyProvider>();
        services.AddSingleton<EnvelopeEncryptor>();
        services.AddSingleton<PlaidTokenProtector>();
        services.AddSingleton<TransactionCursor>();
        services.AddScoped<SecretRewrapper>();

        // Webhooks (#118): verification keys are cached in memory; syncs are
        // queued and run by the worker, in every environment (tests too).
        services.AddMemoryCache();
        services.AddSingleton<PlaidWebhookVerifier>();
        services.AddSingleton<PlaidItemSyncQueue>();
        services.AddHostedService<PlaidWebhookSyncWorker>();

        return services;
    }

    public static IServiceCollection AddSummaryCaching(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddSingleton<SummaryCache>();

        return services;
    }
}
