using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Docker.DotNet.Models;
using MaNoir.PlatformOps.Core;

namespace MaNoir.PlatformOps.Provider.Docker;

public sealed class DockerFirstRunStatus
{
	public bool IsDockerAvailable { get; set; }

	public string DockerServerVersion { get; set; }

	public string DockerError { get; set; }

	/// <summary>Why Docker is unavailable, when it is: it did not answer in time, or it could not be reached at all.</summary>
	public DockerProblemKind DockerProblem { get; set; }

	/// <summary>How long Gaïa waited for Docker, in seconds, when <see cref="DockerProblem"/> is a timeout.</summary>
	public int? DockerTimeoutSeconds { get; set; }

	public IReadOnlyList<string> EnvironmentErrors { get; set; } = Array.Empty<string>();

	/// <summary>The environment errors rewritten as readable sentences, for display.</summary>
	public IReadOnlyList<string> EnvironmentIssues => PlatformOpsEnvironmentErrorTranslator.ToReadable(EnvironmentErrors);

	public IReadOnlyList<DockerSharedServiceStatus> SharedServices { get; set; } = Array.Empty<DockerSharedServiceStatus>();

	public IReadOnlyList<DockerSharedServiceStatus> CoreServices { get; set; } = Array.Empty<DockerSharedServiceStatus>();

	public IReadOnlyList<string> DeployedSharedServices { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> DeployedCoreServices { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> DeployedPlugins { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> RemovedSharedServices { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> RemovedDataVolumes { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> OperationErrors { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> OperationMessages { get; set; } = Array.Empty<string>();

	public IReadOnlyList<string> MissingRequiredPluginIds { get; set; } = Array.Empty<string>();

	public bool HasRequiredEnvironment => EnvironmentErrors.Count == 0;

	public bool HasOperationErrors => OperationErrors.Count > 0;

	public bool HasAllRequiredPluginsAvailable => MissingRequiredPluginIds.Count == 0;

	public bool NeedsSharedServicesDeployment => SharedServices.Any(service => !service.IsRunning || !service.MatchesExpectedImage);

	public bool NeedsRequiredSharedServicesDeployment => SharedServices.Any(service => service.IsRequiredForMinimumVital && (!service.IsRunning || !service.MatchesExpectedImage));

	public bool NeedsCoreServicesDeployment => CoreServices.Any(service => !service.IsRunning || !service.MatchesExpectedImage);

	public bool NeedsMinimumVitalDeployment => NeedsRequiredSharedServicesDeployment || NeedsCoreServicesDeployment;

	public bool HasMinimumVital => IsDockerAvailable
		&& SharedServices.Count > 0
		&& CoreServices.Count > 0
		&& HasAllRequiredPluginsAvailable
		&& SharedServices.Where(service => service.IsRequiredForMinimumVital).All(service => service.IsRunning && service.MatchesExpectedImage)
		&& CoreServices.All(service => service.IsRunning && service.MatchesExpectedImage);
}

[JsonConverter(typeof(JsonStringEnumConverter<DockerProblemKind>))]
public enum DockerProblemKind
{
	/// <summary>Docker answered.</summary>
	None,

	/// <summary>Docker was reached but did not answer within the client timeout: often busy or stuck rather than stopped.</summary>
	Timeout,

	/// <summary>Docker could not be reached at all, for example a stopped engine or a missing socket.</summary>
	Unreachable
}

public sealed class DockerSharedServiceStatus
{
	public string ServiceName { get; set; }

	/// <summary>Readable service label, for display.</summary>
	public string DisplayName => DockerServiceLabels.GetLabel(ServiceName);

	public bool IsRequiredForMinimumVital { get; set; } = true;

	public string ContainerName { get; set; }

	public string ExpectedImage { get; set; }

	public string CurrentImage { get; set; }

	public string CurrentImageId { get; set; }

	public bool IsPresent { get; set; }

	public bool IsRunning { get; set; }

	public bool MatchesExpectedImage { get; set; }

	public IReadOnlyList<string> PublishedPorts { get; set; } = Array.Empty<string>();
}

internal static class DockerPublishedPortFormatter
{
	public static IReadOnlyList<string> Format(IList<Port> ports)
	{
		if (ports == null || ports.Count == 0)
			return Array.Empty<string>();

		return ports
			.Where(port => port.PrivatePort > 0)
			.OrderBy(port => port.PrivatePort)
			.ThenBy(port => port.PublicPort)
			.ThenBy(port => port.Type, StringComparer.OrdinalIgnoreCase)
			.Select(FormatPort)
			.Distinct(StringComparer.Ordinal)
			.ToArray();
	}

	private static string FormatPort(Port port)
	{
		string protocol = string.IsNullOrWhiteSpace(port.Type) ? "tcp" : port.Type.Trim().ToLowerInvariant();
		return port.PublicPort > 0
			? port.PublicPort + ":" + port.PrivatePort + "/" + protocol
			: port.PrivatePort + "/" + protocol;
	}
}