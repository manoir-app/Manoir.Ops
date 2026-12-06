using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using YamlDotNet.RepresentationModel;

namespace MaNoir.PlatformOps.Core;

/// <summary>
/// One plugin the local catalog offers, as the admin UI lists it before installation.
/// </summary>
public sealed class PluginCatalogEntry
{
	public string PluginId { get; set; }

	public string RepositoryUrl { get; set; }

	public string DisplayName { get; set; }

	public string Description { get; set; }

	public string Publisher { get; set; }

	public string Version { get; set; }

	/// <summary>The catalog folder the plugin is published in (plugins/&lt;group&gt;/&lt;category&gt;/&lt;name&gt;).</summary>
	public string CatalogGroup { get; set; }

	public string Category { get; set; }

	public IReadOnlyList<PluginCatalogContribution> AnnouncedContributions { get; set; } = Array.Empty<PluginCatalogContribution>();
}

public sealed class PluginCatalogContribution
{
	public string Kind { get; set; }

	public IReadOnlyDictionary<string, string> Labels { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Reads the plugins offered by the catalog repositories Gaia keeps under its plugin root.
/// An entry that cannot be read is skipped: one broken folder must not hide the rest of the catalog.
/// </summary>
public static class PluginCatalogReader
{
	private const string PluginDefinitionFileName = "plugin.yaml";
	private const int MaximumDescriptionLength = 300;

	public static IReadOnlyList<PluginCatalogEntry> Read(string pluginCatalogRootPath)
	{
		if (string.IsNullOrWhiteSpace(pluginCatalogRootPath) || !Directory.Exists(pluginCatalogRootPath))
			return Array.Empty<PluginCatalogEntry>();

		string rootPath = Path.GetFullPath(pluginCatalogRootPath);
		Dictionary<string, PluginCatalogEntry> entriesByRepository = new Dictionary<string, PluginCatalogEntry>(StringComparer.OrdinalIgnoreCase);

		foreach (string definitionPath in Directory.EnumerateFiles(rootPath, PluginDefinitionFileName, SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal))
		{
			if (IsInsideGitDirectory(rootPath, definitionPath))
				continue;

			PluginCatalogEntry entry;
			try
			{
				entry = ReadEntry(rootPath, definitionPath);
			}
			catch (Exception)
			{
				continue;
			}

			// The same plugin may be offered by several catalog repositories: the first one read wins.
			if (entry != null && !entriesByRepository.ContainsKey(entry.RepositoryUrl))
				entriesByRepository.Add(entry.RepositoryUrl, entry);
		}

		return entriesByRepository.Values
			.OrderBy(entry => entry.CatalogGroup, StringComparer.OrdinalIgnoreCase)
			.ThenBy(entry => entry.DisplayName, StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	private static PluginCatalogEntry ReadEntry(string rootPath, string definitionPath)
	{
		YamlStream yamlStream = new YamlStream();
		using (StreamReader reader = File.OpenText(definitionPath))
			yamlStream.Load(reader);

		if (yamlStream.Documents.Count == 0 || yamlStream.Documents[0].RootNode is not YamlMappingNode root)
			return null;

		if (!string.Equals(GetScalarValue(root, "kind"), "AvailablePlugin", StringComparison.Ordinal))
			return null;

		string repositoryUrl = GetScalarValue(root, "repoUrl")?.TrimEnd('/');
		if (string.IsNullOrWhiteSpace(repositoryUrl))
			return null;

		(string catalogGroup, string category) = ResolveCatalogLocation(rootPath, definitionPath);
		string pluginDirectoryPath = Path.GetDirectoryName(definitionPath);

		return new PluginCatalogEntry()
		{
			PluginId = PlatformCoreCatalogPluginLoader.ResolvePluginId(repositoryUrl),
			RepositoryUrl = repositoryUrl,
			DisplayName = GetScalarValue(root, "displayName") ?? PlatformCoreCatalogPluginLoader.ResolvePluginId(repositoryUrl),
			Description = GetScalarValue(root, "description") ?? ReadReadmeSummary(pluginDirectoryPath),
			Publisher = GetScalarValue(root, "publisher"),
			Version = GetScalarValue(root, "version"),
			CatalogGroup = catalogGroup,
			Category = category,
			AnnouncedContributions = ReadContributions(root)
		};
	}

	/// <summary>
	/// The catalog publishes each plugin under plugins/&lt;group&gt;/&lt;category&gt;/&lt;name&gt;/plugin.yaml,
	/// possibly inside a cloned catalog repository.
	/// </summary>
	internal static (string CatalogGroup, string Category) ResolveCatalogLocation(string rootPath, string definitionPath)
	{
		string[] segments = Path.GetRelativePath(rootPath, definitionPath)
			.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

		for (int index = segments.Length - 1; index >= 0; index--)
		{
			if (string.Equals(segments[index], "plugins", StringComparison.OrdinalIgnoreCase) && segments.Length - index == 5)
				return (segments[index + 1], segments[index + 2]);
		}

		return (null, null);
	}

	private static IReadOnlyList<PluginCatalogContribution> ReadContributions(YamlMappingNode root)
	{
		if (!root.Children.TryGetValue(new YamlScalarNode("announcedContributions"), out YamlNode node) || node is not YamlSequenceNode sequence)
			return Array.Empty<PluginCatalogContribution>();

		List<PluginCatalogContribution> contributions = new List<PluginCatalogContribution>();
		foreach (YamlMappingNode contribution in sequence.Children.OfType<YamlMappingNode>())
		{
			Dictionary<string, string> labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (contribution.Children.TryGetValue(new YamlScalarNode("labels"), out YamlNode labelsNode) && labelsNode is YamlMappingNode labelsMapping)
			{
				foreach (KeyValuePair<YamlNode, YamlNode> label in labelsMapping.Children)
				{
					if (label.Key is YamlScalarNode key && label.Value is YamlScalarNode value && !string.IsNullOrWhiteSpace(value.Value))
						labels[key.Value] = value.Value.Trim();
				}
			}

			contributions.Add(new PluginCatalogContribution()
			{
				Kind = GetScalarValue(contribution, "kind"),
				Labels = labels
			});
		}

		return contributions;
	}

	/// <summary>The first paragraph of the plugin readme, under its title, as a short description.</summary>
	internal static string ReadReadmeSummary(string pluginDirectoryPath)
	{
		string readmePath = Directory.Exists(pluginDirectoryPath)
			? Directory.EnumerateFiles(pluginDirectoryPath)
				.FirstOrDefault(path => string.Equals(Path.GetFileName(path), "readme.md", StringComparison.OrdinalIgnoreCase))
			: null;
		if (readmePath == null)
			return null;

		List<string> paragraph = new List<string>();
		foreach (string rawLine in File.ReadLines(readmePath))
		{
			string line = rawLine.Trim();
			if (line.Length == 0)
			{
				if (paragraph.Count > 0)
					break;

				continue;
			}

			// Titles, badges, images, quotes and lists are not a description.
			if (line.StartsWith('#') || line.StartsWith('!') || line.StartsWith('[') || line.StartsWith('>') || line.StartsWith('-') || line.StartsWith('*') || line.StartsWith('<'))
			{
				if (paragraph.Count > 0)
					break;

				continue;
			}

			paragraph.Add(line);
		}

		if (paragraph.Count == 0)
			return null;

		string summary = string.Join(' ', paragraph);
		return summary.Length <= MaximumDescriptionLength
			? summary
			: summary.Substring(0, MaximumDescriptionLength - 1).TrimEnd() + "…";
	}

	private static bool IsInsideGitDirectory(string rootPath, string path)
	{
		return Path.GetRelativePath(rootPath, path)
			.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)
			.Any(segment => string.Equals(segment, ".git", StringComparison.Ordinal));
	}

	private static string GetScalarValue(YamlMappingNode parent, string key)
	{
		if (!parent.Children.TryGetValue(new YamlScalarNode(key), out YamlNode valueNode))
			return null;

		string value = (valueNode as YamlScalarNode)?.Value?.Trim();
		return string.IsNullOrWhiteSpace(value) ? null : value;
	}
}
