using Home.Common.Messages;
using MaNoir.PlatformOps.Core;
// Home.Common now ships its own PluginCatalogEntry; Gaia keeps publishing the one it reads from the catalog.
using PluginCatalogEntry = MaNoir.PlatformOps.Core.PluginCatalogEntry;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System;
using System.Collections.Generic;

namespace MaNoir.PlatformOps.AdminUi;

public sealed class GaiaPluginInstallationMessage : BaseMessage
{
    public const string TopicName = "system.extensions.install";
    public const string StatusTopicName = "system.extensions.install.status";

    public GaiaPluginInstallationMessage() : base(TopicName)
    {
    }

    public string RepositoryUrl { get; set; }

    public string OperationId { get; set; }
}

public sealed class GaiaPluginInstallationStatusRequest : BaseMessage
{
    public GaiaPluginInstallationStatusRequest() : base(GaiaPluginInstallationMessage.StatusTopicName)
    {
    }

    public string OperationId { get; set; }
}

public sealed class GaiaPluginInstallationResponse : MessageResponse
{
    public string OperationId { get; set; }

    public string RepositoryUrl { get; set; }

    public string Status { get; set; }

    public string Message { get; set; }
}

public sealed class GaiaPluginInstallationStatusResponse : MessageResponse
{
    public string OperationId { get; set; }

    public string RepositoryUrl { get; set; }

    public string Status { get; set; }

    public string Step { get; set; }

    public string Message { get; set; }
}

/// <summary>Asks Gaia for the plugins its catalog offers; Refresh pulls the catalog repositories first.</summary>
public sealed class GaiaPluginCatalogRequest : BaseMessage
{
    public const string TopicName = "system.extensions.catalog";

    public GaiaPluginCatalogRequest() : base(TopicName)
    {
    }

    public bool Refresh { get; set; }
}

public sealed class GaiaPluginCatalogResponse : MessageResponse
{
    public IReadOnlyList<PluginCatalogEntry> Plugins { get; set; } = Array.Empty<PluginCatalogEntry>();

    public DateTimeOffset? SyncedAtUtc { get; set; }

    public string SyncError { get; set; }
}

public sealed class PluginRuntimeStateMessage : BaseMessage
{
    public const string PublishTopic = "system.plugin.runtime.state";

    public PluginRuntimeStateMessage() : base(PublishTopic)
    {
        Components = [];
    }

    public string PluginId { get; set; }

    public List<DeployedComponent> Components { get; set; }
}

[JsonConverter(typeof(StringEnumConverter))]
public enum DeployedComponentStatus
{
    Unknown,
    Running,
    Healthy,
    Unhealthy,
    Stopped,
    Failed
}

public sealed class DeployedComponent
{
    public string Type { get; set; }

    public string Name { get; set; }

    public DeployedComponentStatus Status { get; set; }

    public DateTimeOffset ObservedAtUtc { get; set; }
}