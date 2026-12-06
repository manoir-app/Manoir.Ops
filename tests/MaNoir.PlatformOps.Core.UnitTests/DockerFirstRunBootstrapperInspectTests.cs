using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Docker.DotNet;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaNoir.PlatformOps.Provider.Docker;

namespace MaNoir.PlatformOps.Core.UnitTests;

[TestClass]
public sealed class DockerFirstRunBootstrapperInspectTests
{
	[TestMethod]
	public async Task InspectAsync_ShouldReportATimeoutWhenDockerAcceptsButNeverAnswers()
	{
		// A listener that accepts connections and never replies stands in for a busy or stuck engine.
		using TcpListener silentDocker = new TcpListener(IPAddress.Loopback, 0);
		silentDocker.Start();
		Uri endpoint = new Uri("http://127.0.0.1:" + ((IPEndPoint)silentDocker.LocalEndpoint).Port);
		TimeSpan timeout = TimeSpan.FromSeconds(1);

		using DockerFirstRunBootstrapper bootstrapper = CreateBootstrapper(endpoint, timeout);
		DockerFirstRunStatus status = await bootstrapper.InspectAsync();

		Assert.IsFalse(status.IsDockerAvailable);
		Assert.AreEqual(DockerProblemKind.Timeout, status.DockerProblem);
		Assert.AreEqual(1, status.DockerTimeoutSeconds);
		Assert.AreEqual("Docker did not answer within 1 seconds.", status.DockerError);
	}

	[TestMethod]
	public async Task InspectAsync_ShouldReportUnreachableWhenNothingListens()
	{
		using DockerFirstRunBootstrapper bootstrapper = CreateBootstrapper(new Uri("http://127.0.0.1:" + GetClosedPort()), TimeSpan.FromSeconds(30));
		DockerFirstRunStatus status = await bootstrapper.InspectAsync();

		Assert.IsFalse(status.IsDockerAvailable);
		Assert.AreEqual(DockerProblemKind.Unreachable, status.DockerProblem);
		Assert.IsNull(status.DockerTimeoutSeconds);
		Assert.IsFalse(string.IsNullOrWhiteSpace(status.DockerError));
	}

	[TestMethod]
	public async Task InspectAsync_ShouldLetACallerCancellationThroughInsteadOfBlamingDocker()
	{
		using TcpListener silentDocker = new TcpListener(IPAddress.Loopback, 0);
		silentDocker.Start();
		Uri endpoint = new Uri("http://127.0.0.1:" + ((IPEndPoint)silentDocker.LocalEndpoint).Port);
		using CancellationTokenSource caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

		using DockerFirstRunBootstrapper bootstrapper = CreateBootstrapper(endpoint, TimeSpan.FromSeconds(30));

		await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => bootstrapper.InspectAsync(caller.Token));
	}

	[TestMethod]
	public void ApplyDockerFailure_ShouldTreatAWrappedCancellationAsATimeout()
	{
		DockerFirstRunStatus status = new DockerFirstRunStatus();

		DockerFirstRunBootstrapper.ApplyDockerFailure(status, new InvalidOperationException("outer", new TimeoutException()), TimeSpan.FromSeconds(300));

		Assert.AreEqual(DockerProblemKind.Timeout, status.DockerProblem);
		Assert.AreEqual(300, status.DockerTimeoutSeconds);
	}

	private static DockerFirstRunBootstrapper CreateBootstrapper(Uri endpoint, TimeSpan timeout)
	{
		DockerClient client = new DockerClientConfiguration(endpoint, defaultTimeout: timeout).CreateClient();
		return new DockerFirstRunBootstrapper(client, null, (_, _) => throw new NotSupportedException(), timeout);
	}

	private static int GetClosedPort()
	{
		using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		int port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}
}
