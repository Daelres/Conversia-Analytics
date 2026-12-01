using Conversia.Domain.Common;
using Conversia.Web.Authentication;
using Conversia.Web.Components;
using Conversia.Web.DataProtection;
using Conversia.Web.Dashboard;
using Conversia.Web.ErrorReporting;
using Conversia.Web.Endpoints;
using Conversia.Web.Http;
using Conversia.Web.Services;
using Conversia.Web.Time;
using Microsoft.AspNetCore.Localization;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents();
builder.Services.AddWebDataProtection(builder.Configuration);
builder.Services.AddWebAuthentication(builder.Environment, builder.Configuration);
builder.Services.AddTrustedProxyHeaders(builder.Configuration);
builder.Services.AddApiClient();
builder.Services.AddWebErrorReporting(builder.Configuration);
builder.Services.AddScoped<ShellState>();
builder.Services.AddTenantTimeZone(builder.Configuration);
// Optional contact line for the pending and suspended pages; an invalid value stops the start.
builder.Services.AddSingleton(SupportOptions.FromConfiguration(builder.Configuration));
builder.Services.AddScoped<DashboardLoader>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<OneTimeSubmissions>();
builder.Services.AddHealthChecks();
builder.Services.AddInboxPolling(builder.Configuration);
builder.Services.AddReportUnsubscribeRateLimiting();

var app = builder.Build();

// First: behind the TLS proxy, everything after this sees the browser's scheme and address (only when proxies are configured).
app.UseTrustedProxyHeaders();

// The interface is Spanish and the culture is fixed: no Accept-Language, cookie or query string selects another one.
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new RequestCulture(SpanishCulture.Info),
    SupportedCultures = [SpanishCulture.Info],
    SupportedUICultures = [SpanishCulture.Info],
    RequestCultureProviders = [],
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/status/{0}", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseNoStoreForDynamicResponses();
app.UseSecurityHeaders();

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.UseRateLimiter();
app.UseRejectedFormPage();

app.MapStaticAssets();

// Liveness only: anonymous, the status word and nothing else, no dependency checks. The container probe uses it (docs/DOCKER.md).
app.MapHealthChecks("/health");

app.MapLogout();
app.MapPermissionEndpoints();
app.MapInboxEndpoints();
app.MapMediaEndpoints();
app.MapReportEndpoints();
app.MapRazorComponents<App>();

app.Run();
