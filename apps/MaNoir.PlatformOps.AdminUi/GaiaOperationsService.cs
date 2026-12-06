using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Docker.DotNet;
using Docker.DotNet.Models;
using Home.Common;
using Home.Common.Messages;
using Microsoft.Extensions.Logging;
using MaNoir.PlatformOps.Core;
using PluginCatalogEntry = MaNoir.PlatformOps.Core.PluginCatalogEntry;
using MaNoir.PlatformOps.Provider.Docker;

namespace MaNoir.PlatformOps.AdminUi;

public sealed class GaiaOperationsService
{
	private readonly GaiaOptions _options;
	private readonly ILogger<GaiaOperationsService> _logger;
	private readonly GaiaRuntimeStateStore _runtimeStateStore;
	private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
	private DockerFirstRunStatus _lastStatus;
	private DateTimeOffset? _lastInspectionUtc;
	private DateTimeOffset? _lastEnsureUtc;
	private string _lastError;
	private IReadOnlyList<AdminUiDeploymentProjection> _lastAdminUiDeployments = Array.Empty<AdminUiDeploymentProjection>();
	private IReadOnlyList<AdminUiDeploymentDiff> _lastAdminUiDeploymentDiffs = Array.Empty<AdminUiDeploymentDiff>();
	private IReadOnlyList<GaiaManagedPluginRepositoryState> _managedPluginRepositories = Array.Empty<GaiaManagedPluginRepositoryState>();
	// The plugins installed here, by repository URL. Kept in the runtime state so that a plugin whose containers
	// disappeared (removed by hand, failed recreation) is still known as installed and gets redeployed.
	private readonly HashSet<string> _installedPluginRepositoryUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
	private DateTimeOffset? _lastCatalogSyncUtc;
	private string _lastCatalogSyncError;
	private int? _catalogPluginCount;

	// A catalog update requested over NATS gives up waiting for a running operation after this delay.
	private static readonly TimeSpan CatalogSyncGateTimeout = TimeSpan.FromSeconds(10);

	public GaiaOperationsService(GaiaOptions options, ILogger<GaiaOperationsService> logger)
	{
		_options = options ?? throw new ArgumentNullException(nameof(options));
		_logger = logger ?? throw new ArgumentNullException(nameof(logger));
		_runtimeStateStore = new GaiaRuntimeStateStore(ResolveRuntimeStatePath());
		TryLoadPersistedRuntimeState();
	}

	public async Task<GaiaDashboardState> GetStateAsync(CancellationToken cancellationToken = default)
	{
		if (_lastStatus == null)
			return await InspectAsync(cancellationToken);

		return CreateSnapshot();
	}

	public async Task<IReadOnlyList<AdminUiDeploymentProjection>> GetAdminUiDeploymentsAsync(CancellationToken cancellationToken = default)
	{
		if (_lastStatus == null)
			await InspectAsync(cancellationToken);

		return _lastAdminUiDeployments;
	}

	public async Task<IReadOnlyList<AdminUiDeploymentDiff>> GetAdminUiDeploymentDiffsAsync(CancellationToken cancellationToken = default)
	{
		if (_lastStatus == null)
			await InspectAsync(cancellationToken);

		return _lastAdminUiDeploymentDiffs;
	}

	public async Task<IReadOnlyList<GaiaAdminUiRouteDiagnostic>> GetAdminUiRouteDiagnosticsAsync(CancellationToken cancellationToken = default)
	{
		if (_lastStatus == null)
			await InspectAsync(cancellationToken);

		string localProxyBaseUrl = ResolveLocalProxyBaseUrl(_lastStatus);
		string pluginRepositoriesRootPath = ResolvePluginRepositoriesRootPath();
		IReadOnlyList<PluginDeploymentDescriptor> catalogPlugins = PlatformCoreCatalogPluginLoader.LoadAvailablePlugins(pluginRepositoriesRootPath);
		List<GaiaAdminUiRouteDiagnostic> diagnostics = new List<GaiaAdminUiRouteDiagnostic>();

		foreach (PluginDeploymentDescriptor descriptor in catalogPlugins)
		{
			try
			{
				GaiaAdminUiRouteDiagnostic diagnostic = CreateAdminUiRouteDiagnostic(descriptor, localProxyBaseUrl, descriptor.RepositoryRootPath);
				if (diagnostic != null)
					diagnostics.Add(diagnostic);
			}
			catch (Exception exception)
			{
				diagnostics.Add(new GaiaAdminUiRouteDiagnostic()
				{
					RepositoryRootPath = descriptor.RepositoryRootPath,
					Error = exception.Message
				});
			}
		}

		bool hasPlatformDiagnostic = diagnostics.Any(diagnostic => string.Equals(diagnostic.PluginId, PlatformCoreCatalogPluginLoader.PlatformPluginId, StringComparison.OrdinalIgnoreCase));
		string platformError = null;
		if (!hasPlatformDiagnostic
			&& PlatformCoreCatalogPluginLoader.TryLoad(pluginRepositoriesRootPath, out PluginDeploymentDescriptor platformDescriptor, out platformError))
		{
			GaiaAdminUiRouteDiagnostic diagnostic = CreateAdminUiRouteDiagnostic(platformDescriptor, localProxyBaseUrl, platformDescriptor.RepositoryRootPath);
			if (diagnostic != null)
				diagnostics.Add(diagnostic);
		}
		else if (!hasPlatformDiagnostic
			&& !string.IsNullOrWhiteSpace(platformError))
		{
			diagnostics.Add(new GaiaAdminUiRouteDiagnostic()
			{
				PluginId = PlatformCoreCatalogPluginLoader.PlatformPluginId,
				PluginDisplayName = "Platform Core",
				RepositoryRootPath = pluginRepositoriesRootPath,
				Error = platformError
			});
		}

		return diagnostics
			.OrderBy(diagnostic => diagnostic.PluginId ?? diagnostic.RepositoryRootPath, StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	public bool IsMinimumVitalReady => _lastStatus?.HasMinimumVital == true;

	public Task InitializePluginRepositoriesAsync(CancellationToken cancellationToken = default)
	{
		return InitializePluginRepositoriesCoreAsync(cancellationToken);
	}

	private async Task InitializePluginRepositoriesCoreAsync(CancellationToken cancellationToken)
	{
		await _gate.WaitAsync(cancellationToken);
		try
		{
			IReadOnlyList<string> errors = await SyncPluginCatalogUnderGateAsync(cancellationToken);
			if (errors.Count > 0)
				throw new InvalidOperationException(string.Join(" | ", errors));
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// The plugins the local catalog offers. With <paramref name="refresh"/>, the catalog repositories are pulled first;
	/// when another operation (a deployment) keeps running, the current catalog is returned with a busy notice instead of waiting.
	/// </summary>
	public async Task<GaiaPluginCatalogSnapshot> GetPluginCatalogAsync(bool refresh, CancellationToken cancellationToken = default)
	{
		if (refresh)
		{
			if (await _gate.WaitAsync(CatalogSyncGateTimeout, cancellationToken))
			{
				try
				{
					await SyncPluginCatalogUnderGateAsync(cancellationToken);
				}
				finally
				{
					_gate.Release();
				}
			}
			else
			{
				return new GaiaPluginCatalogSnapshot()
				{
					Plugins = PluginCatalogReader.Read(ResolvePluginRepositoriesRootPath()),
					SyncedAtUtc = _lastCatalogSyncUtc,
					SyncError = "Gaia is busy with another operation; the catalog was not updated."
				};
			}
		}

		return new GaiaPluginCatalogSnapshot()
		{
			Plugins = PluginCatalogReader.Read(ResolvePluginRepositoriesRootPath()),
			SyncedAtUtc = _lastCatalogSyncUtc,
			SyncError = _lastCatalogSyncError
		};
	}

	/// <summary>Pulls the catalog repositories: new plugins and versions become available, nothing is deployed.</summary>
	public async Task<GaiaDashboardState> RefreshPluginCatalogAsync(CancellationToken cancellationToken = default)
	{
		await _gate.WaitAsync(cancellationToken);
		try
		{
			_logger.LogInformation("Gaia plugin catalog update started.");
			await SyncPluginCatalogUnderGateAsync(cancellationToken);
			return CreateSnapshot();
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>Pulls the catalog repositories. The caller holds the gate.</summary>
	private async Task<IReadOnlyList<string>> SyncPluginCatalogUnderGateAsync(CancellationToken cancellationToken)
	{
		string pluginRepositoriesRootPath = ResolvePluginRepositoriesRootPath();
		GaiaPluginRepositoryManager repositoryManager = new GaiaPluginRepositoryManager();
		GaiaPluginRepositoryConfiguration configuration = repositoryManager.ResolveConfiguration(
			_managedPluginRepositories.Select(repository => repository.RepositoryUrl).ToArray());
		GaiaPluginRepositorySyncResult syncResult;
		try
		{
			syncResult = await repositoryManager.SyncAsync(
				pluginRepositoriesRootPath,
				configuration.RepositoryUrls,
				_managedPluginRepositories,
				cancellationToken);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			_lastCatalogSyncError = exception.Message;
			_logger.LogWarning(exception, "Gaia could not synchronize the plugin catalog.");
			return new[] { exception.Message };
		}

		_lastCatalogSyncUtc = DateTimeOffset.UtcNow;
		_lastCatalogSyncError = syncResult.Errors.Count > 0 ? string.Join(" | ", syncResult.Errors) : null;
		_catalogPluginCount = PluginCatalogReader.Read(pluginRepositoriesRootPath).Count;
		_managedPluginRepositories = syncResult.ManagedRepositories;
		TryPersistRuntimeState();
		foreach (string message in syncResult.Messages)
			_logger.LogInformation("{RepositoryMessage}", message);
		foreach (string error in syncResult.Errors)
			_logger.LogWarning("{RepositoryError}", error);

		return syncResult.Errors;
	}

	public async Task<GaiaDashboardState> InspectAsync(CancellationToken cancellationToken = default)
	{
		await _gate.WaitAsync(cancellationToken);
		try
		{
			_logger.LogInformation("Gaia inspection started.");
			using DockerFirstRunBootstrapper bootstrapper = new DockerFirstRunBootstrapper(_options.SharedServicesRootPath);
			DockerFirstRunStatus status = await bootstrapper.InspectAsync(cancellationToken);
			ApplyStatus(status, isEnsureOperation: false);
			PublishPluginRuntimeStates();
			_logger.LogInformation(
				"Gaia inspection completed. DockerAvailable={DockerAvailable}, NeedsMinimumVitalDeployment={NeedsMinimumVitalDeployment}, OperationErrors={OperationErrors}.",
				status.IsDockerAvailable,
				status.NeedsMinimumVitalDeployment,
				status.OperationErrors.Count);
			return CreateSnapshot();
		}
		catch (Exception exception)
		{
			_lastError = exception.Message;
			_logger.LogError(exception, "Gaia could not inspect the local Docker runtime.");
			throw;
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task<GaiaDashboardState> EnsureSharedServicesAsync(CancellationToken cancellationToken = default)
	{
		return await EnsureMinimumVitalAsync(cancellationToken);
	}

	public async Task<GaiaDashboardState> EnsureMinimumVitalAsync(CancellationToken cancellationToken = default)
	{
		await _gate.WaitAsync(cancellationToken);
		try
		{
			_logger.LogInformation("Gaia ensure cycle started.");
			using DockerFirstRunBootstrapper bootstrapper = new DockerFirstRunBootstrapper(_options.SharedServicesRootPath);
			DockerFirstRunStatus status = await bootstrapper.EnsureMinimumVitalAsync(cancellationToken);
			if (status.HasMinimumVital)
				await EnsureInstalledPluginsDeployedAsync(status, cancellationToken);

			ApplyStatus(status, isEnsureOperation: true);
			PublishPluginRuntimeStates();

			if (status.OperationMessages.Count > 0)
			{
				foreach (string operationMessage in status.OperationMessages)
					_logger.LogInformation("{OperationMessage}", operationMessage);
			}

			if (status.OperationErrors.Count > 0)
			{
				foreach (string operationError in status.OperationErrors)
					_logger.LogWarning("{OperationError}", operationError);
			}

			_logger.LogInformation(
				"Gaia ensure cycle completed. DeployedSharedServices={DeployedSharedServices}, DeployedCoreServices={DeployedCoreServices}, HasMinimumVital={HasMinimumVital}, OperationErrors={OperationErrors}.",
				status.DeployedSharedServices.Count,
				status.DeployedCoreServices.Count,
				status.HasMinimumVital,
				status.OperationErrors.Count);
			return CreateSnapshot();
		}
		catch (Exception exception)
		{
			_lastError = exception.Message;
			_logger.LogError(exception, "Gaia could not ensure the minimum vital services.");
			throw;
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task<GaiaDashboardState> ResetSharedServicesAsync(bool wipeData = false, CancellationToken cancellationToken = default)
	{
		await _gate.WaitAsync(cancellationToken);
		try
		{
			_logger.LogWarning("Gaia shared services reset started. WipeData={WipeData}.", wipeData);
			using DockerFirstRunBootstrapper bootstrapper = new DockerFirstRunBootstrapper(_options.SharedServicesRootPath);
			DockerFirstRunStatus status = await bootstrapper.ResetSharedServicesAsync(wipeData, cancellationToken);
			ApplyStatus(status, isEnsureOperation: true);

			foreach (string operationMessage in status.OperationMessages)
				_logger.LogInformation("{OperationMessage}", operationMessage);

			foreach (string operationError in status.OperationErrors)
				_logger.LogWarning("{OperationError}", operationError);

			_logger.LogWarning(
				"Gaia shared services reset completed. RemovedSharedServices={RemovedSharedServices}, RemovedDataVolumes={RemovedDataVolumes}, HasMinimumVital={HasMinimumVital}, OperationErrors={OperationErrors}.",
				status.RemovedSharedServices.Count,
				status.RemovedDataVolumes.Count,
				status.HasMinimumVital,
				status.OperationErrors.Count);
			return CreateSnapshot();
		}
		catch (Exception exception)
		{
			_lastError = exception.Message;
			_logger.LogError(exception, "Gaia could not reset the shared services.");
			throw;
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task<GaiaDashboardState> RefreshAndRestartAllPluginsAsync(CancellationToken cancellationToken = default)
	{
		await _gate.WaitAsync(cancellationToken);
		try
		{
			_logger.LogInformation("Gaia plugin refresh cycle started.");

			using DockerFirstRunBootstrapper bootstrapper = new DockerFirstRunBootstrapper(_options.SharedServicesRootPath);
			DockerFirstRunStatus status = await bootstrapper.EnsureMinimumVitalAsync(cancellationToken);

			List<string> operationMessages = new List<string>(status.OperationMessages ?? Array.Empty<string>());
			List<string> operationErrors = new List<string>(status.OperationErrors ?? Array.Empty<string>());
			List<string> deployedPlugins = new List<string>();
			List<AdminUiDeploymentProjection> currentAdminUiDeployments = new List<AdminUiDeploymentProjection>();

			// Only the plugins already installed here are redeployed: the catalog also lists plugins nobody installed.
			string pluginRepositoriesRootPath = ResolvePluginRepositoriesRootPath();
			IReadOnlyList<PluginDeploymentDescriptor> catalogPlugins = await GetInstalledPluginsAsync(pluginRepositoriesRootPath, cancellationToken);

			if (catalogPlugins.Count > 0)
			{
				using DockerDeploymentExecutor deploymentExecutor = new DockerDeploymentExecutor();

				foreach (PluginDeploymentDescriptor descriptor in catalogPlugins)
				{
					try
					{
						DockerDeploymentPlan plan = await DockerDeploymentPlanFactory.CreateAsync(descriptor, cancellationToken);
						await deploymentExecutor.ApplyAsync(plan, cancellationToken);
						currentAdminUiDeployments.Add(AdminUiDeploymentProjectionFactory.Create(descriptor));
						deployedPlugins.Add(descriptor.PluginId);
						operationMessages.Add("Plugin '" + descriptor.PluginId + "' refreshed and restarted.");
					}
					catch (Exception exception)
					{
						operationErrors.Add("Plugin '" + descriptor.PluginId + "' could not be refreshed: " + exception.Message);
					}
				}
			}
			else
			{
				operationMessages.Add("No plugin repository was found under '" + pluginRepositoriesRootPath + "'.");
			}

			DockerFirstRunStatus refreshedStatus = await bootstrapper.InspectAsync(cancellationToken);
			refreshedStatus.DeployedSharedServices = status.DeployedSharedServices;
			refreshedStatus.DeployedCoreServices = status.DeployedCoreServices;
			refreshedStatus.DeployedPlugins = deployedPlugins;
			refreshedStatus.OperationMessages = operationMessages;
			refreshedStatus.OperationErrors = operationErrors;
			_lastAdminUiDeploymentDiffs = BuildAdminUiDeploymentDiffs(_lastAdminUiDeployments, currentAdminUiDeployments);
			_lastAdminUiDeployments = currentAdminUiDeployments;

			ApplyStatus(refreshedStatus, isEnsureOperation: true);
			PublishPluginRuntimeStates();
			TryPersistRuntimeState();

			foreach (string operationMessage in refreshedStatus.OperationMessages)
				_logger.LogInformation("{OperationMessage}", operationMessage);

			foreach (string operationError in refreshedStatus.OperationErrors)
				_logger.LogWarning("{OperationError}", operationError);

			_logger.LogInformation(
				"Gaia plugin refresh cycle completed. DeployedPlugins={DeployedPlugins}, DeployedCoreServices={DeployedCoreServices}, OperationErrors={OperationErrors}.",
				refreshedStatus.DeployedPlugins.Count,
				refreshedStatus.DeployedCoreServices.Count,
				refreshedStatus.OperationErrors.Count);

			return CreateSnapshot();
		}
		catch (Exception exception)
		{
			_lastError = exception.Message;
			_logger.LogError(exception, "Gaia could not refresh and restart all plugins.");
			throw;
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task InstallPluginAsync(string repositoryUrl, CancellationToken cancellationToken = default, Action<string, string, string> reportProgress = null)
	{
		if (string.IsNullOrWhiteSpace(repositoryUrl))
			throw new ArgumentException("A plugin repository URL is required.", nameof(repositoryUrl));

		await _gate.WaitAsync(cancellationToken);
		try
		{
			reportProgress?.Invoke("running", "bootstrap", "Preparing shared services.");
			using DockerFirstRunBootstrapper bootstrapper = new DockerFirstRunBootstrapper(_options.SharedServicesRootPath);
			DockerFirstRunStatus status = await bootstrapper.EnsureMinimumVitalAsync(cancellationToken);
			if (status.OperationErrors.Count > 0)
				throw new InvalidOperationException(string.Join(" | ", status.OperationErrors));

			string pluginRepositoriesRootPath = ResolvePluginRepositoriesRootPath();
			reportProgress?.Invoke("running", "sync-catalog", "Synchronizing the plugin catalog.");
			GaiaPluginRepositoryManager repositoryManager = new GaiaPluginRepositoryManager();
			GaiaPluginRepositoryConfiguration configuration = repositoryManager.ResolveConfiguration(Array.Empty<string>());
			GaiaPluginRepositorySyncResult syncResult = await repositoryManager.SyncAsync(
				pluginRepositoriesRootPath,
				configuration.RepositoryUrls,
				_managedPluginRepositories,
				cancellationToken);
			if (syncResult.Errors.Count > 0)
				throw new InvalidOperationException(string.Join(" | ", syncResult.Errors));

			_managedPluginRepositories = syncResult.ManagedRepositories;
			TryPersistRuntimeState();
			PluginDeploymentDescriptor descriptor = ResolvePluginDescriptor(
				pluginRepositoriesRootPath,
				repositoryUrl);

			reportProgress?.Invoke("running", "resolve-manifest", "Resolving the plugin manifest.");
			DockerDeploymentPlan plan = await DockerDeploymentPlanFactory.CreateAsync(descriptor, cancellationToken);
			reportProgress?.Invoke("running", "deploy", "Deploying plugin containers.");
			using DockerDeploymentExecutor deploymentExecutor = new DockerDeploymentExecutor();
			await deploymentExecutor.ApplyAsync(plan, cancellationToken);
			reportProgress?.Invoke("running", "runtime-state", "Publishing plugin runtime state.");
			RememberInstalled(descriptor);
			PublishPluginRuntimeState(descriptor.PluginId);
			_logger.LogInformation("Plugin {PluginId} installed from repository {RepositoryUrl}.", descriptor.PluginId, repositoryUrl);
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// The catalog plugins installed here: the Platform Core, the required plugins (the Today home), the plugins recorded at installation, and the plugins that
	/// have containers (installed before the record existed; they are recorded now).
	/// </summary>
	private async Task<IReadOnlyList<PluginDeploymentDescriptor>> GetInstalledPluginsAsync(string pluginRepositoriesRootPath, CancellationToken cancellationToken)
	{
		IReadOnlySet<string> deployedPluginIds = await GetDeployedPluginIdsAsync(cancellationToken);
		List<PluginDeploymentDescriptor> installed = new List<PluginDeploymentDescriptor>();
		bool recordedNewPlugin = false;
		foreach (PluginDeploymentDescriptor descriptor in PlatformCoreCatalogPluginLoader.LoadAvailablePlugins(pluginRepositoriesRootPath))
		{
			string repositoryUrl = NormalizeRepositoryUrl(descriptor.RepoUrl);
			bool isRecorded = repositoryUrl != null && _installedPluginRepositoryUrls.Contains(repositoryUrl);
			if (!isRecorded && !IsInstalled(descriptor, deployedPluginIds))
				continue;

			if (!isRecorded && repositoryUrl != null)
				recordedNewPlugin |= _installedPluginRepositoryUrls.Add(repositoryUrl);

			installed.Add(descriptor);
		}

		if (recordedNewPlugin)
			TryPersistRuntimeState();

		return installed;
	}

	/// <summary>
	/// Redeploys the installed plugins that lost one of their containers (removed by hand, or a recreation that failed half way).
	/// Containers that exist but stopped are left to their restart policy. The caller holds the gate.
	/// </summary>
	private async Task EnsureInstalledPluginsDeployedAsync(DockerFirstRunStatus status, CancellationToken cancellationToken)
	{
		List<string> messages = new List<string>(status.OperationMessages ?? Array.Empty<string>());
		List<string> errors = new List<string>(status.OperationErrors ?? Array.Empty<string>());
		try
		{
			await RedeployMissingInstalledPluginsAsync(messages, errors, cancellationToken);
		}
		finally
		{
			status.OperationMessages = messages;
			status.OperationErrors = errors;
		}
	}

	private async Task RedeployMissingInstalledPluginsAsync(List<string> messages, List<string> errors, CancellationToken cancellationToken)
	{
		IReadOnlyList<PluginDeploymentDescriptor> installedPlugins;
		HashSet<string> containerNames;
		try
		{
			installedPlugins = await GetInstalledPluginsAsync(ResolvePluginRepositoriesRootPath(), cancellationToken);
			using DockerClient dockerClient = DockerClientFactory.CreateClient();
			IList<ContainerListResponse> containers = await dockerClient.Containers.ListContainersAsync(new ContainersListParameters() { All = true }, cancellationToken);
			containerNames = containers
				.SelectMany(container => container.Names ?? Array.Empty<string>())
				.Select(name => name.TrimStart('/'))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			errors.Add("The installed plugins could not be checked: " + exception.Message);
			return;
		}

		foreach (string requiredRepositoryUrl in PlatformCoreCatalogPluginLoader.RequiredPluginRepositoryUrls)
		{
			if (!installedPlugins.Any(descriptor => string.Equals(NormalizeRepositoryUrl(descriptor.RepoUrl), requiredRepositoryUrl, StringComparison.OrdinalIgnoreCase)))
				errors.Add("The required plugin '" + requiredRepositoryUrl + "' is not in the plugin catalog: update the catalog to install it.");
		}

		using DockerDeploymentExecutor deploymentExecutor = new DockerDeploymentExecutor();
		foreach (PluginDeploymentDescriptor descriptor in installedPlugins)
		{
			// The Platform Core services are ensured with the core services.
			if (string.Equals(descriptor.PluginId, PlatformCoreCatalogPluginLoader.PlatformPluginId, StringComparison.OrdinalIgnoreCase))
				continue;

			try
			{
				DockerDeploymentPlan plan = await DockerDeploymentPlanFactory.CreateAsync(descriptor, cancellationToken);
				List<string> missingContainers = plan.Services
					.Where(service => service != null)
					.Select(service => DockerRuntimeSpecFactory.ResolveContainerName(plan.PluginId, service))
					.Where(name => !containerNames.Contains(name))
					.ToList();
				if (missingContainers.Count == 0)
					continue;

				messages.Add("Plugin '" + descriptor.PluginId + "' is missing " + string.Join(", ", missingContainers) + ": redeploying it.");
				await deploymentExecutor.ApplyAsync(plan, cancellationToken);
				messages.Add("Plugin '" + descriptor.PluginId + "' redeployed.");
			}
			catch (Exception exception) when (exception is not OperationCanceledException)
			{
				errors.Add("Plugin '" + descriptor.PluginId + "' could not be redeployed: " + exception.Message);
			}
		}
	}

	/// <summary>Records a plugin as installed and shows its admin UI in the deployments list.</summary>
	private void RememberInstalled(PluginDeploymentDescriptor descriptor)
	{
		string repositoryUrl = NormalizeRepositoryUrl(descriptor?.RepoUrl);
		if (repositoryUrl != null)
			_installedPluginRepositoryUrls.Add(repositoryUrl);

		try
		{
			AdminUiDeploymentProjection projection = AdminUiDeploymentProjectionFactory.Create(descriptor);
			List<AdminUiDeploymentProjection> deployments = _lastAdminUiDeployments
				.Where(deployment => !string.Equals(deployment?.PluginId, descriptor.PluginId, StringComparison.OrdinalIgnoreCase))
				.ToList();
			deployments.Add(projection);
			_lastAdminUiDeploymentDiffs = BuildAdminUiDeploymentDiffs(_lastAdminUiDeployments, deployments);
			_lastAdminUiDeployments = deployments;
		}
		catch (Exception exception)
		{
			_logger.LogWarning(exception, "Gaia could not describe the admin UI of plugin {PluginId}.", descriptor?.PluginId);
		}

		TryPersistRuntimeState();
	}

	private static string NormalizeRepositoryUrl(string repositoryUrl)
	{
		string value = repositoryUrl?.Trim().TrimEnd('/');
		return string.IsNullOrWhiteSpace(value) ? null : value;
	}

	public static bool IsInstalled(PluginDeploymentDescriptor descriptor, IReadOnlySet<string> installedPluginIds)
	{
		// The Platform Core and the required plugins are always part of the installation.
		return string.Equals(descriptor?.PluginId, PlatformCoreCatalogPluginLoader.PlatformPluginId, StringComparison.OrdinalIgnoreCase)
			|| PlatformCoreCatalogPluginLoader.IsRequiredPlugin(descriptor?.RepoUrl)
			|| (descriptor?.PluginId != null && installedPluginIds.Contains(descriptor.PluginId));
	}

	/// <summary>The plugins that have at least one container here, running or not.</summary>
	private static async Task<IReadOnlySet<string>> GetDeployedPluginIdsAsync(CancellationToken cancellationToken)
	{
		using DockerClient dockerClient = DockerClientFactory.CreateClient();
		IList<ContainerListResponse> containers = await dockerClient.Containers.ListContainersAsync(new ContainersListParameters() { All = true }, cancellationToken);
		return containers
			.Select(container => container.Labels != null && container.Labels.TryGetValue("manoir.plugin-id", out string value) ? value : null)
			.Where(value => !string.IsNullOrWhiteSpace(value))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
	}

	private void PublishPluginRuntimeStates()
	{
		try
		{
			using DockerClient dockerClient = DockerClientFactory.CreateClient();
			IList<ContainerListResponse> containers = dockerClient.Containers.ListContainersAsync(new ContainersListParameters() { All = true }).GetAwaiter().GetResult();
			foreach (string pluginId in containers
				.SelectMany(container => container.Labels ?? new Dictionary<string, string>())
				.Where(pair => string.Equals(pair.Key, "manoir.plugin-id", StringComparison.OrdinalIgnoreCase))
				.Select(pair => pair.Value)
				.Where(value => !string.IsNullOrWhiteSpace(value))
				.Distinct(StringComparer.OrdinalIgnoreCase))
				PublishPluginRuntimeState(pluginId, containers);
		}
		catch (Exception exception)
		{
			_logger.LogWarning(exception, "Gaia could not publish plugin runtime states.");
		}
	}

	private void PublishPluginRuntimeState(string pluginId)
	{
		using DockerClient dockerClient = DockerClientFactory.CreateClient();
		IList<ContainerListResponse> containers = dockerClient.Containers.ListContainersAsync(new ContainersListParameters() { All = true }).GetAwaiter().GetResult();
		PublishPluginRuntimeState(pluginId, containers);
	}

	private static void PublishPluginRuntimeState(string pluginId, IList<ContainerListResponse> containers)
	{
		if (string.IsNullOrWhiteSpace(pluginId))
			return;

		DateTimeOffset observedAtUtc = DateTimeOffset.UtcNow;
		List<DeployedComponent> components = containers
			.Where(container => container.Labels != null
				&& container.Labels.TryGetValue("manoir.plugin-id", out string value)
				&& string.Equals(value, pluginId, StringComparison.OrdinalIgnoreCase))
			.Select(container => new DeployedComponent()
			{
				Type = "docker",
				Name = container.Names?.FirstOrDefault()?.TrimStart('/') ?? container.ID,
				Status = ResolveContainerStatus(container),
				ObservedAtUtc = observedAtUtc
			})
			.ToList();

		NatsInterprocess.Push(new PluginRuntimeStateMessage()
		{
			PluginId = pluginId,
			Components = components
		});
	}

	private static DeployedComponentStatus ResolveContainerStatus(ContainerListResponse container)
	{
		if (!string.Equals(container?.State, "running", StringComparison.OrdinalIgnoreCase))
			return DeployedComponentStatus.Failed;

		return string.Equals(container.Status, "healthy", StringComparison.OrdinalIgnoreCase)
			|| container.Status?.Contains("(healthy)", StringComparison.OrdinalIgnoreCase) == true
			? DeployedComponentStatus.Healthy
			: DeployedComponentStatus.Running;
	}

	private static string ContributionRepositoryUrl(PluginDeploymentDescriptor descriptor)
	{
		return descriptor?.RepoUrl?.Trim().TrimEnd('/');
	}

	private static PluginDeploymentDescriptor ResolvePluginDescriptor(string pluginRepositoriesRootPath, string repositoryUrl)
	{
		if (PlatformCoreCatalogPluginLoader.TryLoadAvailablePlugin(pluginRepositoriesRootPath, repositoryUrl, out PluginDeploymentDescriptor descriptor, out string error))
			return descriptor;

		throw new InvalidOperationException(error);
	}

	private void ApplyStatus(DockerFirstRunStatus status, bool isEnsureOperation)
	{
		_lastStatus = status;
		_lastInspectionUtc = DateTimeOffset.UtcNow;
		if (isEnsureOperation)
			_lastEnsureUtc = _lastInspectionUtc;

		if (status?.OperationErrors?.Count > 0)
			_lastError = string.Join(" | ", status.OperationErrors);
		else
			_lastError = status?.DockerError;
	}

	private GaiaDashboardState CreateSnapshot()
	{
		return new GaiaDashboardState()
		{
			Options = _options,
			LastStatus = _lastStatus,
			AdminUiDeployments = _lastAdminUiDeployments,
			AdminUiDeploymentDiffs = _lastAdminUiDeploymentDiffs,
			LastInspectionUtc = _lastInspectionUtc,
			LastEnsureUtc = _lastEnsureUtc,
			LastError = _lastError,
			CatalogSyncedAtUtc = _lastCatalogSyncUtc,
			CatalogSyncError = _lastCatalogSyncError,
			CatalogPluginCount = _catalogPluginCount
		};
	}

	private void TryLoadPersistedRuntimeState()
	{
		try
		{
			GaiaPersistedRuntimeState state = _runtimeStateStore.Load();
			if (state == null)
				return;

			_lastInspectionUtc = state.LastInspectionUtc;
			_lastEnsureUtc = state.LastEnsureUtc;
			_lastAdminUiDeployments = state.AdminUiDeployments ?? Array.Empty<AdminUiDeploymentProjection>();
			_lastAdminUiDeploymentDiffs = state.AdminUiDeploymentDiffs ?? Array.Empty<AdminUiDeploymentDiff>();
			_managedPluginRepositories = state.ManagedPluginRepositories ?? Array.Empty<GaiaManagedPluginRepositoryState>();
			foreach (string repositoryUrl in state.InstalledPluginRepositoryUrls ?? Array.Empty<string>())
			{
				string normalizedRepositoryUrl = NormalizeRepositoryUrl(repositoryUrl);
				if (normalizedRepositoryUrl != null)
					_installedPluginRepositoryUrls.Add(normalizedRepositoryUrl);
			}
			_logger.LogInformation("Gaia runtime state restored from {StateFilePath}.", _runtimeStateStore.StateFilePath);
		}
		catch (Exception exception)
		{
			_logger.LogWarning(exception, "Gaia could not restore the persisted runtime state from {StateFilePath}.", _runtimeStateStore.StateFilePath);
		}
	}

	private void TryPersistRuntimeState()
	{
		try
		{
			_runtimeStateStore.Save(new GaiaPersistedRuntimeState()
			{
				LastInspectionUtc = _lastInspectionUtc,
				LastEnsureUtc = _lastEnsureUtc,
				AdminUiDeployments = _lastAdminUiDeployments?.ToArray() ?? Array.Empty<AdminUiDeploymentProjection>(),
				AdminUiDeploymentDiffs = _lastAdminUiDeploymentDiffs?.ToArray() ?? Array.Empty<AdminUiDeploymentDiff>()
				,ManagedPluginRepositories = _managedPluginRepositories?.ToArray() ?? Array.Empty<GaiaManagedPluginRepositoryState>()
				,InstalledPluginRepositoryUrls = _installedPluginRepositoryUrls.OrderBy(url => url, StringComparer.OrdinalIgnoreCase).ToArray()
			});
		}
		catch (Exception exception)
		{
			_logger.LogWarning(exception, "Gaia could not persist the runtime state to {StateFilePath}.", _runtimeStateStore.StateFilePath);
		}
	}

	private string ResolvePluginRepositoriesRootPath()
	{
		if (!string.IsNullOrWhiteSpace(_options.PluginRepositoriesRootPath))
			return _options.PluginRepositoriesRootPath;

		if (!string.IsNullOrWhiteSpace(_options.SharedServicesRootPath))
		{
			string homeAutomationRootPath = Path.GetDirectoryName(_options.SharedServicesRootPath.TrimEnd('/'));
			if (!string.IsNullOrWhiteSpace(homeAutomationRootPath))
				return Path.Combine(homeAutomationRootPath, "plugins");
		}

		return Path.Combine(DockerSharedServicesCatalog.HomeAutomationRootContainerPath, "plugins");
	}

	private string ResolveRuntimeStatePath()
	{
		if (!string.IsNullOrWhiteSpace(_options.RuntimeStatePath))
			return _options.RuntimeStatePath;

		if (!string.IsNullOrWhiteSpace(_options.SharedServicesRootPath))
			return Path.Combine(_options.SharedServicesRootPath, "gaia", "runtime-state.json");

		return Path.Combine(AppContext.BaseDirectory, "data", "gaia-runtime-state.json");
	}

	private static GaiaAdminUiRouteDiagnostic CreateAdminUiRouteDiagnostic(PluginDeploymentDescriptor descriptor, string localProxyBaseUrl, string repositoryRootPath)
	{
		DockerAdminUiRoutePlan routePlan = DockerDeploymentPlanFactory.CreateAdminUiRoutePlan(descriptor);
		if (routePlan == null)
			return null;

		return new GaiaAdminUiRouteDiagnostic()
		{
			PluginId = descriptor.PluginId,
			PluginDisplayName = descriptor.DisplayName,
			RepositoryRootPath = repositoryRootPath,
			PublicBasePath = routePlan.PublicBasePath,
			ComposeServiceName = routePlan.ComposeServiceName,
			ServicePort = routePlan.ServicePort,
			TraefikResourceName = routePlan.TraefikResourceName,
			RouterRule = routePlan.RouterRule,
			LocalUrl = CombineLocalUrl(localProxyBaseUrl, routePlan.PublicBasePath),
			Labels = routePlan.Labels
		};
	}

	private static string ResolveLocalProxyBaseUrl(DockerFirstRunStatus status)
	{
		DockerSharedServiceStatus traefikService = status?.SharedServices?
			.FirstOrDefault(service => string.Equals(service?.ServiceName, "traefik", StringComparison.OrdinalIgnoreCase) && service.IsRunning);

		int? hostPort = TryResolveTcpHostPort(traefikService?.PublishedPorts);
		if (!hostPort.HasValue)
			return null;

		return hostPort.Value == 80 ? "http://127.0.0.1" : "http://127.0.0.1:" + hostPort.Value;
	}

	private static int? TryResolveTcpHostPort(IReadOnlyList<string> publishedPorts)
	{
		foreach (string publishedPort in publishedPorts ?? Array.Empty<string>())
		{
			if (string.IsNullOrWhiteSpace(publishedPort))
				continue;

			string[] protocolParts = publishedPort.Split('/');
			if (protocolParts.Length != 2 || !string.Equals(protocolParts[1], "tcp", StringComparison.OrdinalIgnoreCase))
				continue;

			string[] bindingParts = protocolParts[0].Split(':');
			if (bindingParts.Length == 2 && int.TryParse(bindingParts[0], out int hostPort) && hostPort > 0)
				return hostPort;
		}

		return null;
	}

	private static string CombineLocalUrl(string baseUrl, string publicBasePath)
	{
		if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(publicBasePath))
			return null;

		return baseUrl.TrimEnd('/') + publicBasePath;
	}

	private static IReadOnlyList<AdminUiDeploymentDiff> BuildAdminUiDeploymentDiffs(IReadOnlyList<AdminUiDeploymentProjection> previousDeployments, IReadOnlyList<AdminUiDeploymentProjection> currentDeployments)
	{
		Dictionary<string, AdminUiDeploymentProjection> previousByPluginId = (previousDeployments ?? Array.Empty<AdminUiDeploymentProjection>())
			.Where(deployment => !string.IsNullOrWhiteSpace(deployment?.PluginId))
			.ToDictionary(deployment => deployment.PluginId, StringComparer.Ordinal);

		return (currentDeployments ?? Array.Empty<AdminUiDeploymentProjection>())
			.Select(current => AdminUiDeploymentDiffFactory.Create(previousByPluginId.TryGetValue(current.PluginId, out AdminUiDeploymentProjection previous) ? previous : null, current))
			.OrderBy(diff => diff.PluginId, StringComparer.Ordinal)
			.ToArray();
	}
}

public sealed class GaiaPluginCatalogSnapshot
{
	public IReadOnlyList<PluginCatalogEntry> Plugins { get; set; } = Array.Empty<PluginCatalogEntry>();

	public DateTimeOffset? SyncedAtUtc { get; set; }

	public string SyncError { get; set; }
}

public sealed class GaiaDashboardState
{
	public GaiaOptions Options { get; set; }

	public DockerFirstRunStatus LastStatus { get; set; }

	public IReadOnlyList<AdminUiDeploymentProjection> AdminUiDeployments { get; set; } = Array.Empty<AdminUiDeploymentProjection>();

	public IReadOnlyList<AdminUiDeploymentDiff> AdminUiDeploymentDiffs { get; set; } = Array.Empty<AdminUiDeploymentDiff>();

	public DateTimeOffset? LastInspectionUtc { get; set; }

	public DateTimeOffset? LastEnsureUtc { get; set; }

	public string LastError { get; set; }

	public DateTimeOffset? CatalogSyncedAtUtc { get; set; }

	public string CatalogSyncError { get; set; }

	/// <summary>Plugins the catalog offered at its last update; null before the first one.</summary>
	public int? CatalogPluginCount { get; set; }
}

public sealed class GaiaAdminUiRouteDiagnostic
{
	public string PluginId { get; set; }

	public string PluginDisplayName { get; set; }

	public string RepositoryRootPath { get; set; }

	public string PublicBasePath { get; set; }

	public string ComposeServiceName { get; set; }

	public int ServicePort { get; set; }

	public string TraefikResourceName { get; set; }

	public string RouterRule { get; set; }

	public string LocalUrl { get; set; }

	public IReadOnlyDictionary<string, string> Labels { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

	public string Error { get; set; }
}