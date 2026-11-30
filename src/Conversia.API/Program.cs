using System.Text;
using Conversia.API.Authorization;
using Conversia.API.Configuration;
using Conversia.API.Localization;
using Conversia.API.Middleware;
using Conversia.API.RateLimiting;
using Conversia.Application.Interfaces;
using Conversia.Application.Services;
using Conversia.Domain.Enums;
using Conversia.Domain.Interfaces;
using Conversia.Infrastructure.Administration;
using Conversia.Infrastructure.Authorization;
using Conversia.Infrastructure.Configuration;
using Conversia.Infrastructure.Persistence;
using Conversia.Infrastructure.Repositories;
using Conversia.Infrastructure.Sandbox;
using Conversia.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers().AddSpanishMessages();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

builder.Services.AddHttpContextAccessor();

builder.Services.AddLoginRateLimiting(builder.Configuration);
builder.Services.AddAdminLoginRateLimiting(builder.Configuration);
builder.Services.AddRegistrationRateLimiting(builder.Configuration);
builder.Services.AddWebClientAddress(builder.Configuration);
builder.Services.AddErrorLogging(builder.Configuration);
builder.Services.AddWebhookIngestion(builder.Configuration);
builder.Services.AddConversations(builder.Configuration);
builder.Services.AddClassification(builder.Configuration, builder.Environment);
builder.Services.AddMetrics(builder.Configuration);
builder.Services.AddMessaging(builder.Configuration);
builder.Services.AddMedia(builder.Configuration, builder.Environment);
builder.Services.AddPlatformAdministration(builder.Configuration);
builder.Services.AddPrivacy(builder.Configuration, builder.Environment);
builder.Services.AddTenantLifecycle(builder.Configuration);
builder.Services.AddBilling(builder.Configuration);
builder.Services.AddReports(builder.Configuration, builder.Environment);
builder.Services.AddAssistant(builder.Configuration, builder.Environment);
builder.Services.AddOptionalForwardedHeaders(builder.Configuration);

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddScoped<ITenantRepository, TenantRepository>();
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IUserPermissionRepository, UserPermissionRepository>();
builder.Services.AddScoped<IBranchRepository, BranchRepository>();
builder.Services.AddScoped<IAdvisorRepository, AdvisorRepository>();
builder.Services.AddScoped<IWhatsAppChannelRepository, WhatsAppChannelRepository>();
builder.Services.AddScoped<IPasswordHasherService, PasswordHasherService>();
builder.Services.AddScoped<IJwtTokenService, JwtTokenService>();
// Per-account brake of the companies' sign-in (the per-address limit cannot stop a guesser who changes address); its own state, apart
// from the administrator's.
builder.Services.AddSingleton<ITenantLoginThrottle, TenantLoginThrottle>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IPermissionService, PermissionService>();
builder.Services.AddScoped<IUserManagementService, UserManagementService>();
builder.Services.AddScoped<IOrganizationService, OrganizationService>();
builder.Services.AddScoped<ITenantService, TenantService>();
builder.Services.AddScoped<ISandboxService, SandboxService>();
builder.Services.AddSingleton<ISandboxCustomerNumbers, RandomSandboxCustomerNumbers>();
builder.Services.AddScoped<ISandboxDataStore, SandboxDataStore>();
// One instance per scope under both interfaces: the tenant a webhook request or the worker sets is the one the DbContext filters by.
builder.Services.AddScoped<CurrentTenantService>();
builder.Services.AddScoped<ICurrentTenantService>(sp => sp.GetRequiredService<CurrentTenantService>());
builder.Services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<CurrentTenantService>());
builder.Services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();

// The platform administrator: global, outside every company (docs/PLATFORM_ADMIN.md).
var platformAdminOptions = PlatformAdminOptionsValidator.GetValidatedOptions(builder.Configuration);
// The bootstrap password lives in the options object until the bootstrapper has used it; the configuration must not keep a second copy.
builder.Configuration[PlatformAdminOptions.PasswordKey] = null;
builder.Services.AddSingleton(Options.Create(platformAdminOptions));
builder.Services.AddScoped<IPlatformAdminRepository, PlatformAdminRepository>();
builder.Services.AddScoped<IPlatformAdminQueries, PlatformAdminQueries>();
builder.Services.AddScoped<ITenantUnitOfWork, TenantUnitOfWork>();
builder.Services.AddScoped<IPlatformAdminTokenService, PlatformAdminTokenService>();
// Built now, not on the first unknown email: every failed sign-in (administrator or company user) must cost the same (see AdminLoginDecoy).
builder.Services.AddSingleton(AdminLoginDecoy.Create(new PasswordHasherService()));
builder.Services.AddSingleton<IAdminLoginThrottle, AdminLoginThrottle>();
builder.Services.AddScoped<IPlatformAdminAuthService, PlatformAdminAuthService>();
builder.Services.AddScoped<IPlatformAdminService, PlatformAdminService>();
builder.Services.AddScoped<IAuthorizationHandler, PlatformAdminAuthorizationHandler>();
builder.Services.AddHostedService<PlatformAdminBootstrapper>();

var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
jwtOptions.SigningKey = JwtSigningKeyValidator.GetValidatedSigningKey(builder.Configuration);
builder.Services.AddSingleton(Options.Create(jwtOptions));

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Without this, the JWT bearer handler remaps the "sub" claim to the
        // legacy ClaimTypes.NameIdentifier URI on authentication, breaking
        // every JwtRegisteredClaimNames.Sub lookup downstream (controllers,
        // PermissionAuthorizationHandler) even though the token itself is
        // valid — a well-known ASP.NET Core JWT bearer gotcha.
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = jwtOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey))
        };
    })
    // A second, separate scheme for the platform administrator: another audience and another (derived) key, so neither kind of token
    // validates as the other. Only the PlatformAdmin policy names it; every company endpoint keeps the default scheme above.
    .AddJwtBearer(PlatformAdminTokens.Scheme, options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = PlatformAdminTokens.AudienceOf(jwtOptions),
            IssuerSigningKey = PlatformAdminTokens.KeyOf(jwtOptions),
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    });

// One policy per Permission enum value, named after the enum
// (docs/USERS_TENANTS_PERMISSIONS.md, "Authorization").
builder.Services.AddAuthorization(options =>
{
    foreach (var permission in Enum.GetValues<Permission>())
    {
        options.AddPolicy(permission.ToString(), policy =>
            policy.Requirements.Add(new PermissionRequirement(permission)));
    }

    options.AddPolicy(PlatformAdminTokens.PolicyName, policy => policy
        .AddAuthenticationSchemes(PlatformAdminTokens.Scheme)
        .RequireAuthenticatedUser()
        .Requirements.Add(new PlatformAdminRequirement()));
});

var app = builder.Build();

// Must be the first middleware so it wraps the entire pipeline — nothing
// unhandled should ever reach the caller as a raw 500 (docs/WORKFLOW.md).
app.UseMiddleware<ExceptionHandlingMiddleware>();
app.UseSpanishCulture();

// Before everything that reads the client address (the rate limiters); does nothing unless proxies are configured.
app.UseOptionalForwardedHeaders();
// Then the browser's address the Web vouches for on its sign-in calls (only with the shared key; see WebClientAddress).
app.UseWebClientAddress();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

// The limiter runs after authentication because the heavy-query policy tells users apart by their token (the login and error-report policies
// key on the client address and are unaffected). Authentication only validates a token's signature: no database, no hashing, so a throttled
// login still costs nothing, and it is still before authorization and model binding.
app.UseAuthentication();
app.UseRateLimiter();
app.UseMiddleware<ActiveTenantMiddleware>();
// Before authorization: a token that claims ownership is checked against the user's record (see OwnerFlagMiddleware).
app.UseMiddleware<OwnerFlagMiddleware>();
app.UseAuthorization();

// Anonymous and minimal on purpose: the status word only (Healthy, Degraded or Unhealthy), nothing about tenants, events or errors.
app.MapHealthChecks("/health");

app.MapControllers();

app.Run();

// Exposed so WebApplicationFactory<Program> in the integration test project
// can boot this API in-process (see docs/WORKFLOW.md, Role A test rules).
public partial class Program
{
}
