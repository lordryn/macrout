using Macrout.Core.Blueprints;
using Macrout.Core.Sensors;

namespace Macrout.Core.Models;

public enum MacroWorkspaceMode
{
    Timeline,
    Blueprint
}

/// <summary>
/// Unified macro document combining the linear event timeline, reusable sensor definitions,
/// and optional Blueprint conditional execution graph.
/// </summary>
public sealed class MacroDocument
{
    public MacroWorkspaceMode Mode { get; set; } = MacroWorkspaceMode.Timeline;

    public List<MacroEvent> Events { get; set; } = [];

    public List<SensorDefinition> Sensors { get; set; } = [];

    public BlueprintGraph Graph { get; set; } = new();

    public bool RequiresExtendedEnvelope =>
        Mode == MacroWorkspaceMode.Blueprint ||
        Sensors.Count > 0 ||
        Graph.Nodes.Count > 0;
}
