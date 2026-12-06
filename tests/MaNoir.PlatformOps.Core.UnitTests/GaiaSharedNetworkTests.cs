using System.Net;
using Docker.DotNet;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaNoir.PlatformOps.AdminUi;

namespace MaNoir.PlatformOps.Core.UnitTests;

[TestClass]
public sealed class GaiaSharedNetworkTests
{
	[TestMethod]
	public void IsAlreadyConnectedToNetwork_ShouldAcceptWhatDockerAnswersToAContainerThatIsAlreadyThere()
	{
		Assert.IsTrue(GaiaAgentLifecycleService.IsAlreadyConnectedToNetwork(new DockerApiException(HttpStatusCode.Conflict, "conflict")));
		Assert.IsTrue(GaiaAgentLifecycleService.IsAlreadyConnectedToNetwork(new DockerApiException(
			HttpStatusCode.Forbidden,
			"{\"message\":\"endpoint with name manoir-agents-gaia already exists in network manoir\"}")));
	}

	[TestMethod]
	public void IsAlreadyConnectedToNetwork_ShouldRefuseOtherFailures()
	{
		Assert.IsFalse(GaiaAgentLifecycleService.IsAlreadyConnectedToNetwork(new DockerApiException(HttpStatusCode.Forbidden, "{\"message\":\"permission denied\"}")));
		Assert.IsFalse(GaiaAgentLifecycleService.IsAlreadyConnectedToNetwork(new DockerApiException(HttpStatusCode.NotFound, "no such container")));
		Assert.IsFalse(GaiaAgentLifecycleService.IsAlreadyConnectedToNetwork(null));
	}
}
