using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaNoir.PlatformOps.AdminUi;

namespace MaNoir.PlatformOps.Core.UnitTests;

[TestClass]
public sealed class GaiaRuntimeStateStoreTests
{
	[TestMethod]
	public void SaveThenLoad_ShouldKeepTheInstalledPlugins()
	{
		string directoryPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
		try
		{
			GaiaRuntimeStateStore store = new GaiaRuntimeStateStore(Path.Combine(directoryPath, "gaia", "runtime-state.json"));
			store.Save(new GaiaPersistedRuntimeState()
			{
				InstalledPluginRepositoryUrls = ["https://github.com/manoir-app/Manoir.HomeAutomation.Core", "https://github.com/manoir-app/Manoir.Inventory"]
			});

			GaiaPersistedRuntimeState state = store.Load();

			CollectionAssert.AreEqual(
				new[] { "https://github.com/manoir-app/Manoir.HomeAutomation.Core", "https://github.com/manoir-app/Manoir.Inventory" },
				state.InstalledPluginRepositoryUrls);
		}
		finally
		{
			if (Directory.Exists(directoryPath))
				Directory.Delete(directoryPath, true);
		}
	}

	[TestMethod]
	public void Load_ShouldTreatAStateWrittenBeforeTheInstalledListAsHavingNone()
	{
		string directoryPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
		try
		{
			Directory.CreateDirectory(directoryPath);
			string stateFilePath = Path.Combine(directoryPath, "runtime-state.json");
			File.WriteAllText(stateFilePath, "{ \"lastInspectionUtc\": null }");

			GaiaPersistedRuntimeState state = new GaiaRuntimeStateStore(stateFilePath).Load();

			Assert.AreEqual(0, state.InstalledPluginRepositoryUrls.Length);
		}
		finally
		{
			if (Directory.Exists(directoryPath))
				Directory.Delete(directoryPath, true);
		}
	}
}
