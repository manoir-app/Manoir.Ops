using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MaNoir.PlatformOps.AdminUi;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

GaiaOptions gaiaOptions = new GaiaOptions();
builder.Configuration.GetSection("Gaia").Bind(gaiaOptions);

builder.Services.AddSingleton(gaiaOptions);
builder.Services.AddSingleton<GaiaOperationsService>();
builder.Services.AddSingleton<GaiaAgentRuntime>();
builder.Services.AddSingleton<GaiaAgentLifecycleService>();
builder.Services.AddSingleton<GaiaMessageRouter>();
builder.Services.AddHostedService<GaiaAgentLifecycleService>(serviceProvider => serviceProvider.GetRequiredService<GaiaAgentLifecycleService>());
builder.Services.AddHostedService<GaiaMessagePumpService>();
builder.Services.AddHostedService<GaiaHostedService>();

WebApplication app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/api/ops/gaia/state", async (GaiaOperationsService gaia, CancellationToken cancellationToken) => Results.Ok(await gaia.GetStateAsync(cancellationToken)));
app.MapGet("/api/ops/gaia/admin-ui-deployments", async (GaiaOperationsService gaia, CancellationToken cancellationToken) => Results.Ok(await gaia.GetAdminUiDeploymentsAsync(cancellationToken)));
app.MapGet("/api/ops/gaia/admin-ui-deployment-diffs", async (GaiaOperationsService gaia, CancellationToken cancellationToken) => Results.Ok(await gaia.GetAdminUiDeploymentDiffsAsync(cancellationToken)));
app.MapGet("/api/ops/gaia/admin-ui-route-diagnostics", async (GaiaOperationsService gaia, CancellationToken cancellationToken) => Results.Ok(await gaia.GetAdminUiRouteDiagnosticsAsync(cancellationToken)));
app.MapGet("/api/ops/gaia/plugin-installations", (GaiaMessageRouter router) => Results.Ok(router.GetPluginInstallations()));
// Long operations must outlive the HTTP request: reloading the page or losing the connection used to cancel
// them half way (image pulls, container restarts). They only stop when Gaia itself stops.
app.MapPost("/api/ops/gaia/inspect", async (GaiaOperationsService gaia, CancellationToken cancellationToken) => Results.Ok(await gaia.InspectAsync(cancellationToken)));
app.MapPost("/api/ops/gaia/ensure-minimum-vital", async (GaiaOperationsService gaia, IHostApplicationLifetime lifetime) => Results.Ok(await gaia.EnsureMinimumVitalAsync(lifetime.ApplicationStopping)));
app.MapPost("/api/ops/gaia/ensure-shared-services", async (GaiaOperationsService gaia, IHostApplicationLifetime lifetime) => Results.Ok(await gaia.EnsureSharedServicesAsync(lifetime.ApplicationStopping)));
app.MapPost("/api/ops/gaia/refresh-and-restart-all-plugins", async (GaiaOperationsService gaia, IHostApplicationLifetime lifetime) => Results.Ok(await gaia.RefreshAndRestartAllPluginsAsync(lifetime.ApplicationStopping)));
app.MapPost("/api/ops/gaia/reset-shared-services", async (GaiaOperationsService gaia, ResetSharedServicesRequest request, IHostApplicationLifetime lifetime) => Results.Ok(await gaia.ResetSharedServicesAsync(request?.WipeData == true, lifetime.ApplicationStopping)));

// Pulls the plugin catalog: new plugins and versions become available, nothing is deployed.
app.MapPost("/api/ops/gaia/refresh-plugin-catalog", async (GaiaOperationsService gaia) => Results.Ok(await gaia.RefreshPluginCatalogAsync(app.Lifetime.ApplicationStopping)));

app.MapFallbackToFile("index.html");

app.Run();

public sealed class ResetSharedServicesRequest
{
	public bool WipeData { get; set; }
}