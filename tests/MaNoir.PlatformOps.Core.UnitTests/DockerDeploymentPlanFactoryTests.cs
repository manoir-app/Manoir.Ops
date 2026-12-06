using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaNoir.PlatformOps.Core;
using MaNoir.PlatformOps.Provider.Docker;

namespace MaNoir.PlatformOps.Core.UnitTests;

[TestClass]
public sealed class DockerDeploymentPlanFactoryTests
{
	[TestMethod]
	public void Create_ShouldProjectPlanFromAvailablePluginDescriptor()
	{
		string repositoryRootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		try
		{
			Directory.CreateDirectory(repositoryRootPath);
			Directory.CreateDirectory(Path.Combine(repositoryRootPath, "deploy"));

			PluginDeploymentDescriptor descriptor = new PluginDeploymentDescriptor()
			{
				PluginId = "sarah",
				RepoUrl = "https://github.com/manoir-app/manoir-plugin-sarah",
				DisplayName = "Sarah Home Agent",
				Version = "2.3.1",
				DeploymentGroup = "home-automation",
				ComposeArtifactFullPath = Path.Combine(repositoryRootPath, "deploy", "docker-compose.yml"),
				EnvironmentVariables =
				[
					new PluginEnvironmentVariable() { Name = "PLUGIN_ID", ValueKind = PluginEnvironmentValueKind.Literal, LiteralValue = "sarah" },
					new PluginEnvironmentVariable() { Name = "API_KEY", ValueKind = PluginEnvironmentValueKind.SecretReference, SecretName = "SARAH_API_KEY" }
				]
			};
			File.WriteAllText(Path.Combine(repositoryRootPath, "deploy", "docker-compose.yml"), @"
services:
  api:
    image: manoir/sarah-api:2.3.1
    ports:
      - 8080:8080
    environment:
      SARAH_PLUGIN_ID: ${SARAH_PLUGIN_ID}
  worker:
    build: .
    depends_on:
      api:
        condition: service_started
");
			File.WriteAllText(Path.Combine(repositoryRootPath, "deploy", ".env.template"), "SARAH_PLUGIN_ID=sarah\nSARAH_API_KEY=${{ secrets.SARAH_API_KEY }}\n");

			DockerDeploymentPlan plan = DockerDeploymentPlanFactory.Create(descriptor);

			Assert.AreEqual("sarah", plan.PluginId);
			Assert.AreEqual("home-automation", plan.DeploymentGroup);
			Assert.AreEqual(2, plan.SharedEnvironmentVariables.Count);
			Assert.AreEqual(2, plan.Services.Count);
			Assert.AreEqual("api", plan.Services[0].Name);
			Assert.AreEqual("manoir/sarah-api:2.3.1", plan.Services[0].Image);
			Assert.AreEqual(DockerImagePullPolicy.Always, plan.Services[0].ImagePullPolicy);
			Assert.AreEqual(DockerImagePullPolicy.Always, plan.Services[1].ImagePullPolicy);
			Assert.AreEqual("api", plan.Services[1].DependsOn[0]);
		}
		finally
		{
			if (Directory.Exists(repositoryRootPath))
				Directory.Delete(repositoryRootPath, true);
		}
	}

	[TestMethod]
	public void Create_ShouldRejectDescriptorWithoutComposePath()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		ArgumentException exception = Assert.ThrowsException<ArgumentException>(() => DockerDeploymentPlanFactory.Create(new PluginDeploymentDescriptor()
		{
			PluginId = "sarah"
		}));

		Assert.AreEqual("The deployment descriptor does not declare a resolved Docker Compose artifact path. (Parameter 'descriptor')", exception.Message);
	}

	[TestMethod]
	public void Create_ShouldRejectOperationsWhenSecretRuntimeConfigurationIsMissing()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, null);
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, null);
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, null);
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		PlatformOpsSecretsRuntimeConfigurationException exception = Assert.ThrowsException<PlatformOpsSecretsRuntimeConfigurationException>(() => DockerDeploymentPlanFactory.Create(new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml"
		}));

		CollectionAssert.Contains((System.Collections.ICollection)exception.Errors, "HOMEAUTOMATION_APIKEY is required for PlatformOps secret operations.");
		CollectionAssert.Contains((System.Collections.ICollection)exception.Errors, "HOMEAUTOMATION_SECRETS_SALT is required for PlatformOps secret operations.");
		CollectionAssert.Contains((System.Collections.ICollection)exception.Errors, "HOMEAUTOMATION_AUTH_JWT_SIGNING_KEY is required for PlatformOps secret operations.");
	}

	[TestMethod]
	public async Task CreateAsync_ShouldResolveSharedSecretsIntoPlan()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		PluginDeploymentDescriptor descriptor = new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml",
			EnvironmentVariables =
			[
				new PluginEnvironmentVariable() { Name = "PLUGIN_ID", ValueKind = PluginEnvironmentValueKind.Literal, LiteralValue = "sarah" },
				new PluginEnvironmentVariable() { Name = "API_KEY", ValueKind = PluginEnvironmentValueKind.SecretReference, SecretName = "SARAH_API_KEY" }
			]
		};

		DockerComposeFile composeFile = DockerComposeParser.Parse("services:\n  api:\n    image: manoir/sarah-api:2.3.1\n    environment:\n      PLUGIN_ID: ${PLUGIN_ID}\n      API_KEY: ${API_KEY}\n      MQTT_HOST: broker.internal\n");

		DockerDeploymentPlan plan = await DockerDeploymentPlanFactory.CreateAsync(
			descriptor,
			composeFile,
			(secretName, cancellationToken) => Task.FromResult(secretName == "SARAH_API_KEY" ? "resolved-secret" : null),
			default);

		Assert.AreEqual(2, plan.ResolvedSharedEnvironmentVariables.Count);
		Assert.AreEqual("sarah", plan.ResolvedSharedEnvironmentVariables[0].Value);
		Assert.AreEqual(PluginEnvironmentValueKind.SecretReference, plan.ResolvedSharedEnvironmentVariables[1].ValueKind);
		Assert.AreEqual("resolved-secret", plan.ResolvedSharedEnvironmentVariables[1].Value);
		Assert.AreEqual(3, plan.Services[0].ResolvedEnvironment.Count);
		Assert.AreEqual("sarah", plan.Services[0].ResolvedEnvironment[0].Value);
		Assert.AreEqual("resolved-secret", plan.Services[0].ResolvedEnvironment[1].Value);
		Assert.AreEqual("broker.internal", plan.Services[0].ResolvedEnvironment[2].Value);
	}

	[TestMethod]
	public async Task CreateAsync_ShouldResolveAutomaticPlatformVariablesInComposeEnvironment()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		PluginDeploymentDescriptor descriptor = new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml",
			EnvironmentVariables = Array.Empty<PluginEnvironmentVariable>()
		};

		DockerComposeFile composeFile = DockerComposeParser.Parse(@"
services:
  api:
    image: manoir/sarah-api:2.3.1
    environment:
      MONGO_HOST: ${MONGODB_SERVICE_HOST}
      REDIS_PORT: ${REDIS_SERVICE_PORT}
");

		DockerDeploymentPlan plan = await DockerDeploymentPlanFactory.CreateAsync(
			descriptor,
			composeFile,
			(secretName, cancellationToken) => Task.FromResult<string>(null),
			default);

		Assert.AreEqual(2, plan.Services[0].ResolvedEnvironment.Count);
		Assert.AreEqual("mongo", plan.Services[0].ResolvedEnvironment[0].Value);
		Assert.AreEqual("6379", plan.Services[0].ResolvedEnvironment[1].Value);
	}

	[TestMethod]
	public async Task CreateAsync_ShouldRejectWhenComposeReferencesMissingVariable()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		PluginDeploymentDescriptor descriptor = new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml",
			EnvironmentVariables =
			[
				new PluginEnvironmentVariable() { Name = "PLUGIN_ID", ValueKind = PluginEnvironmentValueKind.Literal, LiteralValue = "sarah" }
			]
		};

		DockerComposeFile composeFile = DockerComposeParser.Parse(@"
services:
  api:
    image: manoir/sarah-api:2.3.1
    environment:
      API_KEY: ${API_KEY}
");

		DockerComposeEnvironmentResolutionException exception = await Assert.ThrowsExceptionAsync<DockerComposeEnvironmentResolutionException>(() => DockerDeploymentPlanFactory.CreateAsync(
			descriptor,
			composeFile,
			(secretName, cancellationToken) => Task.FromResult<string>(null),
			default));

		CollectionAssert.Contains((System.Collections.ICollection)exception.Errors, "services.api.environment.API_KEY references missing variable 'API_KEY'.");
	}

	[TestMethod]
	public void Create_ShouldFallbackDeploymentGroupToPluginId()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		DockerDeploymentPlan plan = DockerDeploymentPlanFactory.Create(new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml"
		}, DockerComposeParser.Parse("services:\n  api:\n    image: manoir/sarah-api:2.3.1\n"));

		Assert.AreEqual("sarah", plan.DeploymentGroup);
	}

	[TestMethod]
	public void Create_ShouldAddTraefikLabelsToAdminUiService()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		DockerDeploymentPlan plan = DockerDeploymentPlanFactory.Create(new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml",
			AdminUiPathPrefix = "/sarah",
			AdminUiServiceName = "api",
			AdminUiServicePort = 8080
		}, DockerComposeParser.Parse(@"
services:
  api:
    image: manoir/sarah-api:2.3.1
  worker:
    image: manoir/sarah-worker:2.3.1
"));

		Assert.AreEqual("true", plan.Services[0].Labels["traefik.enable"]);
		Assert.AreEqual(DockerRuntimeSpecFactory.SharedNetworkName, plan.Services[0].Labels["traefik.docker.network"]);
		Assert.AreEqual("PathPrefix(`/sarah`)", plan.Services[0].Labels["traefik.http.routers.sarah-api-admin-ui.rule"]);
		Assert.AreEqual("sarah-api-admin-ui-strip-prefix", plan.Services[0].Labels["traefik.http.routers.sarah-api-admin-ui.middlewares"]);
		Assert.AreEqual("sarah-api-admin-ui", plan.Services[0].Labels["traefik.http.routers.sarah-api-admin-ui.service"]);
		Assert.AreEqual("/sarah", plan.Services[0].Labels["traefik.http.middlewares.sarah-api-admin-ui-strip-prefix.stripprefix.prefixes"]);
		Assert.AreEqual("8080", plan.Services[0].Labels["traefik.http.services.sarah-api-admin-ui.loadbalancer.server.port"]);
		Assert.AreEqual(0, plan.Services[1].Labels.Count);
	}

	[TestMethod]
	public async Task CreateAsync_ShouldInjectAdminUiPublicBasePathIntoAdminUiServiceEnvironment()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		PluginDeploymentDescriptor descriptor = new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml",
			AdminUiPathPrefix = "/sarah",
			AdminUiServiceName = "api",
			AdminUiServicePort = 8080,
			EnvironmentVariables = Array.Empty<PluginEnvironmentVariable>()
		};

		DockerComposeFile composeFile = DockerComposeParser.Parse(@"
services:
  api:
    image: manoir/sarah-api:2.3.1
    environment:
      PLUGIN_ID: sarah
  worker:
    image: manoir/sarah-worker:2.3.1
");

		DockerDeploymentPlan plan = await DockerDeploymentPlanFactory.CreateAsync(
			descriptor,
			composeFile,
			(secretName, cancellationToken) => Task.FromResult<string>(null),
			default);

		CollectionAssert.Contains((System.Collections.ICollection)plan.Services[0].ResolvedEnvironment.Select(entry => entry.Name + "=" + entry.Value).ToArray(), "MANOIR_ADMINUI_PUBLIC_BASE_PATH=/sarah");
		Assert.AreEqual(0, plan.Services[1].ResolvedEnvironment.Count(entry => string.Equals(entry.Name, "MANOIR_ADMINUI_PUBLIC_BASE_PATH", StringComparison.Ordinal)));
	}

	[TestMethod]
	public async Task CreateAsync_ShouldKeepAdminUiPathPrefixConsistentBetweenDescriptorLabelsAndEnvironment()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, null);

		PluginDeploymentDescriptor descriptor = new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml",
			AdminUiPathPrefix = "/sarah",
			AdminUiServiceName = "api",
			AdminUiServicePort = 8080,
			EnvironmentVariables = Array.Empty<PluginEnvironmentVariable>()
		};

		DockerComposeFile composeFile = DockerComposeParser.Parse(@"
services:
  api:
    image: manoir/sarah-api:2.3.1
");

		DockerDeploymentPlan plan = await DockerDeploymentPlanFactory.CreateAsync(
			descriptor,
			composeFile,
			(secretName, cancellationToken) => Task.FromResult<string>(null),
			default);

		DockerAdminUiRoutePlan routePlan = DockerDeploymentPlanFactory.CreateAdminUiRoutePlan(descriptor);
		string labelPathPrefix = plan.Services[0].Labels[$"traefik.http.routers.{routePlan.TraefikResourceName}.rule"]
			.Replace("PathPrefix(`", string.Empty)
			.Replace("`)", string.Empty);
		string injectedEnvironmentValue = plan.Services[0].ResolvedEnvironment
			.Single(entry => string.Equals(entry.Name, "MANOIR_ADMINUI_PUBLIC_BASE_PATH", StringComparison.Ordinal))
			.Value;

		// Guards against the manifest pathPrefix, the generated Traefik label, and the injected env var drifting apart.
		Assert.AreEqual(descriptor.AdminUiPathPrefix, labelPathPrefix);
		Assert.AreEqual(descriptor.AdminUiPathPrefix, injectedEnvironmentValue);
	}

	[TestMethod]
	public void CreateAdminUiRoutePlan_ShouldLeadTheRootToDailyLifeAheadOfThePlatformFallback()
	{
		PluginDeploymentDescriptor dailyLife = new PluginDeploymentDescriptor()
		{
			PluginId = "Manoir.DailyLife",
			RepoUrl = "https://github.com/manoir-app/Manoir.DailyLife",
			AdminUiPathPrefix = "/today",
			AdminUiServiceName = "admin-ui",
			AdminUiServicePort = 8080
		};

		DockerAdminUiRoutePlan routePlan = DockerDeploymentPlanFactory.CreateAdminUiRoutePlan(dailyLife);
		string root = "traefik.http.routers." + routePlan.TraefikResourceName + "-root";
		string redirect = "traefik.http.middlewares." + routePlan.TraefikResourceName + "-root-redirect.redirectregex";

		Assert.AreEqual("Path(`/`)", routePlan.Labels[root + ".rule"]);
		Assert.AreEqual(DockerDeploymentPlanFactory.RootRouterPriority, routePlan.Labels[root + ".priority"]);
		Assert.AreEqual("/today", routePlan.Labels[redirect + ".replacement"]);
		Assert.IsTrue(int.Parse(DockerDeploymentPlanFactory.RootRouterPriority) > int.Parse(DockerDeploymentPlanFactory.FallbackRootRouterPriority));
	}

	[TestMethod]
	public void CreateAdminUiRoutePlan_ShouldNotTakeTheRootForOtherModules()
	{
		DockerAdminUiRoutePlan routePlan = DockerDeploymentPlanFactory.CreateAdminUiRoutePlan(new PluginDeploymentDescriptor()
		{
			PluginId = "Manoir.Inventory",
			RepoUrl = "https://github.com/manoir-app/Manoir.Inventory",
			AdminUiPathPrefix = "/inventory",
			AdminUiServiceName = "admin-ui",
			AdminUiServicePort = 8080
		});

		Assert.IsFalse(routePlan.Labels.Keys.Any(key => key.EndsWith("-root.rule", StringComparison.Ordinal)));
	}

	[TestMethod]
	public void Create_ShouldRewriteAllPluginImageTagsToDevForDevelopmentInstance()
	{
		using EnvironmentVariableScope apiKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.ApiKeyEnvironmentVariableName, "test-primary-key");
		using EnvironmentVariableScope saltScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.SecretsSaltEnvironmentVariableName, "AAECAwQFBgcICQoLDA0ODxAREhM=");
		using EnvironmentVariableScope authJwtSigningKeyScope = new EnvironmentVariableScope(PlatformOpsSecretsRuntimeGuard.AuthJwtSigningKeyEnvironmentVariableName, "12345678901234567890123456789012");
		using EnvironmentVariableScope developmentInstanceScope = new EnvironmentVariableScope(DockerPlatformRuntimeEnvironment.DevelopmentInstanceEnvironmentVariableName, "true");

		DockerDeploymentPlan plan = DockerDeploymentPlanFactory.Create(new PluginDeploymentDescriptor()
		{
			PluginId = "sarah",
			ComposeArtifactFullPath = "compose.yml"
		}, DockerComposeParser.Parse(@"
services:
  api:
    image: ghcr.io/manoir-app/sarah-api:latest
  worker:
    image: ghcr.io/manoir-app/sarah-worker:2.3.1
  ui:
    image: ghcr.io/manoir-app/sarah-ui
"));

		Assert.AreEqual("ghcr.io/manoir-app/sarah-api:dev", plan.Services[0].Image);
		Assert.AreEqual("ghcr.io/manoir-app/sarah-worker:dev", plan.Services[1].Image);
		Assert.AreEqual("ghcr.io/manoir-app/sarah-ui:dev", plan.Services[2].Image);
	}

}