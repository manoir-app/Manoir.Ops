using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MaNoir.PlatformOps.AdminUi;
using MaNoir.PlatformOps.Core;

namespace MaNoir.PlatformOps.Core.UnitTests;

[TestClass]
public sealed class PluginCatalogReaderTests
{
	private string _rootPath;

	[TestInitialize]
	public void CreateCatalog()
	{
		_rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_rootPath);
	}

	[TestCleanup]
	public void DeleteCatalog()
	{
		if (Directory.Exists(_rootPath))
			Directory.Delete(_rootPath, true);
	}

	[TestMethod]
	public void Read_ShouldListThePluginsOfAClonedCatalogWithTheirFolderAndReadme()
	{
		string inventoryPath = WritePlugin("_managed/manoir-plugincatalog/plugins/Inventory/Core/Inventory", "https://github.com/manoir-app/Manoir.Inventory", "Inventory", """
			announcedContributions:
			  - kind: adminui.page
			    labels:
			      en: Inventory
			      fr-FR: Inventaire
			""");
		File.WriteAllText(Path.Combine(inventoryPath, "readme.md"), "# Manoir.Inventory\n\nHousehold inventory:\nstock and possessions.\n\n## Role\n\nMore text.\n");
		WritePlugin("_managed/manoir-plugincatalog/plugins/Core/MainServices/Platform", "https://github.com/manoir-app/MaNoir.Platform/", "MaNoir Platform Core", "description: Core services.");

		IReadOnlyList<PluginCatalogEntry> plugins = PluginCatalogReader.Read(_rootPath);

		Assert.AreEqual(2, plugins.Count);
		PluginCatalogEntry platform = plugins[0];
		Assert.AreEqual("platform", platform.PluginId);
		Assert.AreEqual("https://github.com/manoir-app/MaNoir.Platform", platform.RepositoryUrl);
		Assert.AreEqual("Core", platform.CatalogGroup);
		Assert.AreEqual("MainServices", platform.Category);
		Assert.AreEqual("Core services.", platform.Description);

		PluginCatalogEntry inventory = plugins[1];
		Assert.AreEqual("Manoir.Inventory", inventory.PluginId);
		Assert.AreEqual("Inventory", inventory.DisplayName);
		Assert.AreEqual("MaNoir", inventory.Publisher);
		Assert.AreEqual("0.1.0", inventory.Version);
		Assert.AreEqual("Inventory", inventory.CatalogGroup);
		Assert.AreEqual("Core", inventory.Category);
		Assert.AreEqual("Household inventory: stock and possessions.", inventory.Description);
		Assert.AreEqual("adminui.page", inventory.AnnouncedContributions.Single().Kind);
		Assert.AreEqual("Inventaire", inventory.AnnouncedContributions.Single().Labels["fr-FR"]);
	}

	[TestMethod]
	public void Read_ShouldSkipBrokenEntriesAndKeepTheFirstCopyOfAPlugin()
	{
		WritePlugin("_managed/a/plugins/HomeAutomation/Core/HomeAutomation", "https://github.com/manoir-app/Manoir.HomeAutomation.Core", "Home Automation", string.Empty);
		WritePlugin("_managed/b/plugins/HomeAutomation/Core/HomeAutomation", "https://github.com/manoir-app/Manoir.HomeAutomation.Core", "Other copy", string.Empty);
		string brokenPath = Path.Combine(_rootPath, "_managed", "b", "plugins", "Broken", "Core", "Broken");
		Directory.CreateDirectory(brokenPath);
		File.WriteAllText(Path.Combine(brokenPath, "plugin.yaml"), "kind: [unterminated");

		IReadOnlyList<PluginCatalogEntry> plugins = PluginCatalogReader.Read(_rootPath);

		Assert.AreEqual(1, plugins.Count);
		Assert.AreEqual("Home Automation", plugins[0].DisplayName);
	}

	[TestMethod]
	public void Read_ShouldReturnNothingWhenTheCatalogWasNeverCloned()
	{
		Assert.AreEqual(0, PluginCatalogReader.Read(Path.Combine(_rootPath, "missing")).Count);
	}

	[TestMethod]
	public void IsInstalled_ShouldKeepThePlatformAndThePluginsThatHaveContainers()
	{
		HashSet<string> deployed = new HashSet<string>(["Manoir.HomeAutomation.Core"], StringComparer.OrdinalIgnoreCase);

		Assert.IsTrue(GaiaOperationsService.IsInstalled(new PluginDeploymentDescriptor() { PluginId = "platform" }, deployed));
		Assert.IsTrue(GaiaOperationsService.IsInstalled(new PluginDeploymentDescriptor() { PluginId = "manoir.homeautomation.core" }, deployed));
		Assert.IsFalse(GaiaOperationsService.IsInstalled(new PluginDeploymentDescriptor() { PluginId = "Manoir.Inventory" }, deployed));
	}

	[TestMethod]
	public void IsInstalled_ShouldAlwaysKeepTheTodayHome()
	{
		PluginDeploymentDescriptor dailyLife = new PluginDeploymentDescriptor() { PluginId = "Manoir.DailyLife", RepoUrl = "https://github.com/manoir-app/Manoir.DailyLife/" };

		Assert.IsTrue(GaiaOperationsService.IsInstalled(dailyLife, new HashSet<string>()));
		Assert.IsTrue(PlatformCoreCatalogPluginLoader.IsRequiredPlugin("https://github.com/manoir-app/MaNoir.Platform"));
		Assert.IsFalse(PlatformCoreCatalogPluginLoader.IsRequiredPlugin("https://github.com/manoir-app/Manoir.Inventory"));
	}

	private string WritePlugin(string relativePath, string repositoryUrl, string displayName, string extraYaml)
	{
		string pluginPath = Path.Combine(_rootPath, relativePath);
		Directory.CreateDirectory(pluginPath);
		File.WriteAllText(Path.Combine(pluginPath, "plugin.yaml"), $"""
			apiVersion: manoir/v1
			kind: AvailablePlugin
			repoUrl: {repositoryUrl}
			displayName: {displayName}
			publisher: MaNoir
			version: 0.1.0
			{extraYaml}
			deployment:
			  group: test
			""".Replace("\t", string.Empty));
		return pluginPath;
	}
}
