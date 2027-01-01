// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Prowl.Echo;
using Prowl.Editor.GraphEditor;
using Prowl.Editor.Core;
using Prowl.Editor.Inspector;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Editor;

public static class CliAnimationCommands
{
    private static string Require(string value, string arg)
        => value.Length > 0 ? value : throw new CliException($"Give --{arg}.");

    public enum GraphAction { Describe, Types, Edit }

    [CliCommand("graph", "Reads an animation graph, lists node types, or edits it with a JSON list of --ops. See the description of each op in 'graph --action types'")]
    public static async Task<object> Graph(
        [CliArg("target", "Animation graph asset ref, not needed for types")] string target = "",
        [CliArg("action")] GraphAction action = GraphAction.Describe,
        [CliArg("ops", "JSON array of edits, applied in order as one undo step")] string ops = "",
        [CliArg("filter", "Text a node type must contain, for types")] string filter = "",
        [CliArg("save", "Save the graph after editing")] bool save = true)
    {
        await CliEdit.WaitForEditor();
        if (action == GraphAction.Types) return CliGraph.Types(filter);

        if (CliRefs.Resolve(Require(target, "target")) is not AnimationGraph graph) throw new CliException($"'{target}' is not an animation graph.");
        if (action == GraphAction.Describe) return CliGraph.Describe(graph);

        JsonArray list;
        try { list = JsonNode.Parse(Require(ops, "ops")) as JsonArray ?? throw new CliException("--ops must be a JSON array."); }
        catch (System.Text.Json.JsonException ex) { throw new CliException($"--ops is not valid JSON: {ex.Message}"); }

        var results = new JsonArray();
        void Change()
        {
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonNode? op in list)
                results.Add(CliGraph.Apply(graph, op as JsonObject ?? throw new CliException("Each op must be a JSON object."), ids));
            graph.Invalidate();
        }

        // Dry run on a copy first, so a bad op fails before anything changes.
        AnimationGraph copy = Echo.Serializer.Deserialize<AnimationGraph>(Echo.Serializer.Serialize(typeof(AnimationGraph), graph))!;
        var dryIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonNode? op in list) CliGraph.Apply(copy, op as JsonObject ?? throw new CliException("Each op must be a JSON object."), dryIds);

        if (!AnimationGraphWindow.TryEditOpen(graph.AssetID, "CLI: Graph", Change, save))
        {
            if (save) CliEdit.EditAsset(graph, "Graph", Change);
            else EditLoadedGraph(graph, Change);
        }

        return new { results, graph = CliGraph.Describe(graph) };
    }

    /// <summary>Edits the loaded graph without saving it, as one undo step that marks the graph dirty.</summary>
    private static void EditLoadedGraph(AnimationGraph graph, Action change)
    {
        var domain = new AnimationGraphDomain(graph);
        EchoObject before = domain.Snapshot();
        CliEdit.Run("Graph", () =>
        {
            change();
            Undo.RegisterOperation(new LoadedGraphOperation(graph.AssetID, UndoOwner.Of(graph), before, domain.Snapshot()));
        });
    }

    private sealed class LoadedGraphOperation(Guid graph, UndoOwner owner, EchoObject before, EchoObject after) : IUndoOperation
    {
        public string Name => "CLI: Graph";
        public IReadOnlyList<UndoOwner> Owners { get; } = [owner];
        public void Undo() => Restore(before);
        public void Redo() => Restore(after);

        private void Restore(EchoObject snapshot)
        {
            if (AnimationGraphWindow.TryRestoreOpen(graph, snapshot, true)) return;
            if (AssetDatabase.TryGetExisting(graph, out Asset asset) && asset is AnimationGraph { IsLoaded: true } loaded)
                new AnimationGraphDomain(loaded).Restore(snapshot, true);
        }
    }
}


/// <summary>
/// Reading and editing animation graph records for the CLI, by node id and pin name, the way the graph editor does it.
/// <para/>
/// Ops: add {type, owner, name, as}, connect {from, to, pin}, disconnect {to, pin}, input {node, pin, value, position,
/// flag, name, text}, set {node, key, value} or {node, name}, remove {node}, root {node}, param {name, kind, value,
/// trigger, remove}, state {machine, name, default, graph, as}, transition {machine, from, to, duration, easing, sync,
/// clampToSource, canInterrupt, remove}, gate {state, enter, exit}. A pin is an index, a pin name, or setting:Key to
/// drive a setting. Ids may be written as $alias for something an earlier op named with "as", and a state's output
/// node, where its pose and Enter and Exit conditions are wired, as $alias.output.
/// </summary>
internal static class CliGraph
{
    public static object Types(string filter) => AnimationNodeRegistry.All
        .Where(t => !t.Hidden && (filter.Length == 0 || t.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                  || t.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                  || t.Category.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        .Select(t => new
        {
            id = t.Id,
            name = t.DisplayName,
            category = t.Category,
            description = t.Description.Length > 0 ? t.Description : null,
            output = t.Output.ToString(),
            pins = t.Inputs.Select(p => new { index = p.Index, name = p.Name, kind = p.Kind.ToString(), optional = p.Optional, repeats = p.Variadic }).ToList(),
            settings = t.Properties.Select(s => new { key = s.Key, kind = s.Kind.ToString(), choices = s.Choices, drivable = s.Drivable }).ToList(),
        })
        .ToList();

    public static JsonObject Describe(AnimationGraph graph)
    {
        var nodes = new JsonArray();
        foreach (GraphNodeRecord record in graph.Nodes)
        {
            AnimationGraphNode? type = AnimationNodeRegistry.Get(record.Type);
            var node = new JsonObject { ["id"] = record.Id, ["type"] = record.Type };
            if (record.Name.Length > 0) node["name"] = record.Name;
            if (record.Owner.Length > 0) node["owner"] = record.Owner;

            var inputs = new JsonArray();
            for (int i = 0; i < record.Inputs.Count; i++)
            {
                GraphInputRecord input = record.Inputs[i];
                var pin = new JsonObject { ["pin"] = i, ["name"] = type?.PinAt(i)?.Name };
                if (input.Node.Length > 0) pin["from"] = input.Node;
                if (input.Value != 1f) pin["value"] = input.Value;
                if (input.Flag) pin["flag"] = true;
                if (input.Position != default) pin["position"] = new JsonArray(input.Position.X, input.Position.Y);
                if (input.Name.Length > 0) pin["inputName"] = input.Name;
                if (input.Text.Length > 0) pin["text"] = input.Text;
                inputs.Add(pin);
            }
            if (inputs.Count > 0) node["inputs"] = inputs;

            if (record.Properties.Count > 0)
            {
                var props = new JsonObject();
                foreach ((string? key, NodeValue? value) in record.Properties) props[key] = ValueJson(value);
                node["settings"] = props;
            }
            if (record.PropertyInputs.Count > 0)
                node["drivenSettings"] = new JsonObject(record.PropertyInputs.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value))));

            if (record.States.Count > 0)
                node["states"] = new JsonArray(record.States.Select(s => (JsonNode)new JsonObject
                {
                    ["id"] = s.Id,
                    ["name"] = s.Name,
                    ["default"] = s.IsDefault,
                    ["any"] = s.IsAny,
                    ["graph"] = s.Graph.IsValid() ? CliRefs.AssetSummary(s.Graph!.AssetID, typeof(AnimationGraph)) : null,
                    ["output"] = graph.OwnedNode(s.Id, AnimationNodeIds.StateOutput)?.Id,
                    ["transitions"] = new JsonArray(s.Transitions.Select(t => (JsonNode)new JsonObject
                    {
                        ["to"] = t.To,
                        ["duration"] = t.Duration,
                        ["easing"] = t.Easing.ToString(),
                        ["sync"] = t.Sync.ToString(),
                        ["clampToSource"] = t.ClampToSource,
                        ["canInterrupt"] = t.CanInterrupt,
                    }).ToArray()),
                }).ToArray());

            nodes.Add(node);
        }

        return new JsonObject
        {
            ["graph"] = CliRefs.AssetSummary(graph.AssetID, typeof(AnimationGraph)),
            ["root"] = graph.RootNode,
            ["parameters"] = new JsonArray(graph.Parameters.Select(p => (JsonNode)new JsonObject
            {
                ["name"] = p.Name,
                ["kind"] = p.Kind.ToString(),
                ["value"] = p.Kind switch
                {
                    NodeValueKind.Flag => p.Flag,
                    NodeValueKind.Integer => p.Integer,
                    NodeValueKind.Vector => CliRefs.Json(p.Vector),
                    NodeValueKind.Text or NodeValueKind.Id => p.Text,
                    _ => p.Number,
                },
                ["trigger"] = p.Trigger ? true : null,
            }).ToArray()),
            ["nodes"] = nodes,
        };
    }

    private static JsonNode? ValueJson(NodeValue value) => value.Kind switch
    {
        NodeValueKind.Number => value.Number,
        NodeValueKind.Flag => value.Flag,
        NodeValueKind.Integer => value.Integer,
        NodeValueKind.Text or NodeValueKind.Id => value.Text,
        NodeValueKind.Vector => CliRefs.Json(value.Vector),
        NodeValueKind.Clip => AssetJson(value.Clip),
        NodeValueKind.Mask => AssetJson(value.Mask),
        NodeValueKind.Avatar => AssetJson(value.Avatar),
        NodeValueKind.Graph => AssetJson(value.Graph),
        NodeValueKind.Curve => value.Curve == null ? null : CliRefs.EchoToJson(Echo.Serializer.Serialize(typeof(AnimationCurve), value.Curve)),
        _ => null,
    };

    private static JsonObject? AssetJson(Asset? asset)
        => asset.IsValid() && asset!.IsFromDatabase ? CliRefs.AssetSummary(asset.AssetID, asset.GetType()) : null;

    public static JsonNode? Apply(AnimationGraph graph, JsonObject op, Dictionary<string, string> ids)
    {
        var domain = new AnimationGraphDomain(graph);
        string kind = Str(op, "op") ?? throw new CliException("Each op needs an \"op\".");
        switch (kind)
        {
            case "add":
                {
                    string typeId = Str(op, "type") ?? throw new CliException("add needs a \"type\". See 'graph --action types'.");
                    AnimationGraphNode type = AnimationNodeRegistry.Get(typeId) ?? throw new CliException($"No node type '{typeId}'. See 'graph --action types'.");
                    string owner = Id(op, "owner", ids, graph, required: false) ?? "";
                    GraphNodeRecord record = domain.Create(type.Id, default, owner)!;
                    record.Name = Str(op, "name") ?? "";
                    Alias(op, ids, record.Id);
                    return new JsonObject { ["added"] = record.Id };
                }

            case "connect":
                {
                    string from = Id(op, "from", ids, graph)!;
                    GraphNodeRecord target = Node(graph, Id(op, "to", ids, graph)!);
                    if (Node(graph, from) == target) throw new CliException("A node can not feed itself.");
                    string? pinText = op["pin"] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
                    if (pinText != null && pinText.StartsWith("setting:", StringComparison.OrdinalIgnoreCase))
                    {
                        domain.SetSource(target, AnimationGraphDomain.PropertyPort(pinText[8..]), new WireEnd(from, AnimationGraphDomain.OutputPort));
                        return new JsonObject { ["connected"] = from, ["to"] = target.Id, ["setting"] = pinText[8..] };
                    }

                    int pin = PinIndex(target, op["pin"], allowNext: true);
                    domain.SetSource(target, AnimationGraphDomain.PinId(pin), new WireEnd(from, AnimationGraphDomain.OutputPort));
                    domain.PadRepeating(target);
                    return new JsonObject { ["connected"] = from, ["to"] = target.Id, ["pin"] = pin };
                }

            case "disconnect":
                {
                    GraphNodeRecord target = Node(graph, Id(op, "to", ids, graph)!);
                    if (op["pin"] is JsonValue v && v.TryGetValue(out string? s) && s.StartsWith("setting:", StringComparison.OrdinalIgnoreCase))
                    {
                        domain.SetSource(target, AnimationGraphDomain.PropertyPort(s[8..]), null);
                        return null;
                    }
                    int pin = PinIndex(target, op["pin"], allowNext: false);
                    domain.Disconnect(target.Id, AnimationGraphDomain.PinId(pin));
                    return null;
                }

            case "input":
                {
                    GraphNodeRecord target = Node(graph, Id(op, "node", ids, graph)!);
                    int pin = PinIndex(target, op["pin"], allowNext: false);
                    while (target.Inputs.Count <= pin) target.Inputs.Add(new GraphInputRecord());
                    GraphInputRecord input = target.Inputs[pin];
                    if (op["value"] is { } value) input.Value = value.GetValue<float>();
                    if (op["flag"] is { } flag) input.Flag = flag.GetValue<bool>();
                    if (op["name"] is { } name) input.Name = name.GetValue<string>();
                    if (op["text"] is { } text) input.Text = text.GetValue<string>();
                    if (op["position"] is JsonArray position) input.Position = new Float2(position[0]!.GetValue<float>(), position[1]!.GetValue<float>());
                    return null;
                }

            case "set":
                {
                    GraphNodeRecord target = Node(graph, Id(op, "node", ids, graph)!);
                    if (op["name"] is { } newName && op["key"] == null) { target.Name = newName.GetValue<string>(); return null; }
                    string key = Str(op, "key") ?? throw new CliException("set needs a \"key\", or a \"name\" to rename the node.");
                    AnimationGraphNode? type = AnimationNodeRegistry.Get(target.Type);
                    NodeSetting? setting = type?.Properties.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                    if (type != null && setting == null)
                        throw new CliException($"{target.Type} has no setting '{key}'. It has: {string.Join(", ", type.Properties.Select(p => p.Key))}.");
                    target.Properties[setting?.Key ?? key] = ToValue(op["value"], setting?.Kind ?? Infer(op["value"]), setting);
                    return null;
                }

            case "remove":
                {
                    GraphNodeRecord target = Node(graph, Id(op, "node", ids, graph)!);
                    if (target.Type is AnimationNodeIds.StateOutput or AnimationNodeIds.GraphOutput)
                        throw new CliException("Output nodes go with their state or graph. Remove the state instead.");

                    domain.Delete([target], []);
                    return null;
                }

            case "root":
                {
                    GraphNodeRecord target = Node(graph, Id(op, "node", ids, graph)!);
                    if (target.Owner.Length > 0) throw new CliException("The root must be a node of the graph itself, not one inside a state.");
                    graph.RootNode = target.Id;
                    return null;
                }

            case "param":
                {
                    string name = Str(op, "name") ?? throw new CliException("param needs a \"name\".");
                    GraphParameterRecord? existing = graph.Parameters.FirstOrDefault(p => p.Name == name);
                    if (op["remove"]?.GetValue<bool>() == true)
                    {
                        if (existing != null) graph.Parameters.Remove(existing);
                        return null;
                    }

                    GraphParameterRecord parameter = existing ?? new GraphParameterRecord { Name = name };
                    if (Str(op, "kind") is { } kindText)
                        parameter.Kind = Enum.TryParse(kindText, ignoreCase: true, out NodeValueKind parsed) ? parsed
                            : throw new CliException($"Parameter kind must be one of {string.Join(", ", Enum.GetNames<NodeValueKind>())}.");
                    if (op["trigger"] is { } trigger) parameter.Trigger = trigger.GetValue<bool>();
                    if (op["value"] is { } value)
                    {
                        NodeValue converted = ToValue(value, parameter.Kind, null);
                        parameter.Number = converted.Number;
                        parameter.Flag = converted.Flag;
                        parameter.Integer = converted.Integer;
                        parameter.Vector = converted.Vector;
                        parameter.Text = converted.Text;
                    }
                    if (existing == null) graph.Parameters.Add(parameter);
                    return null;
                }

            case "state":
                {
                    GraphNodeRecord machine = Node(graph, Id(op, "machine", ids, graph)!);
                    if (machine.Type != AnimationNodeIds.StateMachine)
                        throw new CliException($"{machine.Id} is a {machine.Type}, not a state machine.");
                    string name = Str(op, "name") ?? throw new CliException("state needs a \"name\".");
                    if (machine.States.Any(s => s.Name == name)) throw new CliException($"The machine already has a state named '{name}'.");

                    var state = new GraphStateRecord
                    {
                        Id = domain.NewId(IdKind.Scope),
                        Name = name,
                        IsDefault = !machine.States.Exists(s => !s.IsAny),
                    };
                    if (op["default"]?.GetValue<bool>() == true)
                    {
                        foreach (GraphStateRecord other in machine.States) other.IsDefault = false;
                        state.IsDefault = true;
                    }
                    if (Str(op, "graph") is { } played)
                        state.Graph = CliRefs.ResolveAsset(played) is AnimationGraph playedGraph ? playedGraph : throw new CliException($"'{played}' is not an animation graph.");

                    machine.States.Add(state);
                    GraphNodeRecord output = domain.EnsureOutput(state.Id, AnimationNodeIds.StateOutput);
                    Alias(op, ids, state.Id);
                    if (Str(op, "as") is { } alias) ids[alias.TrimStart('$') + ".output"] = output.Id;
                    return new JsonObject { ["state"] = state.Id, ["output"] = output.Id };
                }

            case "transition":
                {
                    GraphNodeRecord machine = Node(graph, Id(op, "machine", ids, graph)!);
                    GraphStateRecord from = StateNamed(machine, Str(op, "from"));
                    GraphStateRecord to = StateNamed(machine, Str(op, "to"));
                    if (to.IsAny) throw new CliException("Nothing transitions into Any State.");
                    if (ReferenceEquals(from, to)) throw new CliException("A transition needs two different states.");

                    GraphTransitionRecord? transition = from.Transitions.FirstOrDefault(t => t.To == to.Name);
                    if (op["remove"]?.GetValue<bool>() == true)
                    {
                        if (transition != null) from.Transitions.Remove(transition);
                        return null;
                    }
                    if (transition == null) from.Transitions.Add(transition = new GraphTransitionRecord { To = to.Name, Duration = 0.2f });
                    if (op["duration"] is { } duration) transition.Duration = duration.GetValue<float>();
                    if (Str(op, "easing") is { } easing) transition.Easing = Enum.Parse<Motion.TransitionEasing>(easing, ignoreCase: true);
                    if (Str(op, "sync") is { } sync) transition.Sync = Enum.Parse<Motion.TransitionSync>(sync, ignoreCase: true);
                    if (op["clampToSource"] is { } clamp) transition.ClampToSource = clamp.GetValue<bool>();
                    if (op["canInterrupt"] is { } interrupt) transition.CanInterrupt = interrupt.GetValue<bool>();
                    return null;
                }

            case "gate":
                {
                    string stateId = Id(op, "state", ids, graph)!;
                    GraphNodeRecord output = graph.OwnedNode(stateId, AnimationNodeIds.StateOutput)
                    ?? throw new CliException($"No state '{stateId}'. Use the id a state op returned, or \"as\" to name it.");
                    while (output.Inputs.Count < 3) output.Inputs.Add(new GraphInputRecord());
                    if (op["enter"] is { } enter) output.Inputs[1].Flag = enter.GetValue<bool>();
                    if (op["exit"] is { } exit) output.Inputs[2].Flag = exit.GetValue<bool>();
                    return null;
                }
        }

        throw new CliException($"Unknown op '{kind}'. Ops: add, connect, disconnect, input, set, remove, root, param, state, transition, gate.");
    }

    private static string? Str(JsonObject op, string key) => op[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static void Alias(JsonObject op, Dictionary<string, string> ids, string id)
    {
        if (Str(op, "as") is { } alias) ids[alias.TrimStart('$')] = id;
    }

    private static string? Id(JsonObject op, string key, Dictionary<string, string> ids, AnimationGraph graph, bool required = true)
    {
        string? text = Str(op, key);
        if (text == null || text.Length == 0)
            return required ? throw new CliException($"This op needs \"{key}\".") : null;
        if (text.StartsWith('$'))
            return ids.TryGetValue(text[1..], out string? id) ? id : throw new CliException($"No earlier op was named {text}.");
        return text;
    }

    private static GraphNodeRecord Node(AnimationGraph graph, string id)
        => graph.Find(id) ?? throw new CliException($"The graph has no node '{id}'.");

    private static GraphStateRecord StateNamed(GraphNodeRecord machine, string? name)
        => machine.States.FirstOrDefault(s => s.Name == name || s.Id == name)
           ?? throw new CliException($"The machine has no state '{name}'. It has: {string.Join(", ", machine.States.Select(s => s.Name))}.");

    private static int PinIndex(GraphNodeRecord target, JsonNode? pin, bool allowNext)
    {
        AnimationGraphNode? type = AnimationNodeRegistry.Get(target.Type);
        if (pin is JsonValue value && value.TryGetValue(out int index)) return index;

        string? name = pin is JsonValue named && named.TryGetValue(out string? text) ? text : null;
        if (name == null && !allowNext) throw new CliException("Give a \"pin\": an index or a pin name.");
        if (type == null) return name == null ? target.Inputs.Count : throw new CliException($"Unknown node type {target.Type}, so pins must be given by index.");

        InputPin? declared = name == null ? null : type.Inputs.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new CliException($"{target.Type} has no pin '{name}'. Pins: {string.Join(", ", type.Inputs.Select(p => p.Name))}.");

        if (declared is { Variadic: false }) return declared.Index;

        // A repeating pin, or no pin given: the first free one of that name, or the same pin in a new group.
        for (int i = 0; i < target.Inputs.Count; i++)
        {
            InputPin? at = type.PinAt(i);
            bool fits = declared == null ? (i >= type.VariadicStart || at is { Variadic: false }) : at?.Name == declared.Name;
            if (fits && target.Inputs[i].Node.Length == 0) return i;
        }
        if (declared == null && type.VariadicStride == 0) throw new CliException($"Every pin of {target.Id} is wired. Name a pin to replace its wire.");
        int start = Math.Max(type.VariadicStart, type.WholeGroups(target.Inputs.Count));
        return start + Math.Max(0, declared?.GroupOffset ?? 0);
    }

    private static NodeValueKind Infer(JsonNode? value) => value switch
    {
        JsonArray => NodeValueKind.Vector,
        JsonValue v when v.TryGetValue(out bool _) => NodeValueKind.Flag,
        JsonValue v when v.TryGetValue(out string? _) => NodeValueKind.Text,
        _ => NodeValueKind.Number,
    };

    private static NodeValue ToValue(JsonNode? json, NodeValueKind kind, NodeSetting? setting)
    {
        string text = json?.ToJsonString() ?? "null";
        T Convert<T>() => (T)(CliRefs.ConvertJson(text, typeof(T)) ?? throw new CliException($"Could not read {text} as {typeof(T).Name}."));
        try
        {
            return kind switch
            {
                NodeValueKind.Number => NodeValue.FromNumber(json!.GetValue<float>()),
                NodeValueKind.Flag => NodeValue.FromFlag(json!.GetValue<bool>()),
                NodeValueKind.Integer => NodeValue.FromInteger(json!.GetValue<int>()),
                NodeValueKind.Vector => NodeValue.FromVector(Convert<Float3>()),
                NodeValueKind.Clip => NodeValue.FromClip(Convert<AnimationClip>()),
                NodeValueKind.Mask => NodeValue.FromMask(Convert<AvatarMask>()),
                NodeValueKind.Avatar => NodeValue.FromAvatar(Convert<Avatar>()),
                NodeValueKind.Graph => NodeValue.FromGraph(Convert<AnimationGraph>()),
                NodeValueKind.Curve => NodeValue.FromCurve(Convert<AnimationCurve>()),
                NodeValueKind.Text or NodeValueKind.Id => Choice(json!.GetValue<string>(), kind, setting),
                _ => throw new CliException($"Settings of kind {kind} can not be set from the CLI."),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or NullReferenceException)
        {
            throw new CliException($"'{setting?.Key ?? "value"}' expects a {kind}, got {text}.");
        }
    }

    private static NodeValue Choice(string text, NodeValueKind kind, NodeSetting? setting)
    {
        if (setting?.Choices is { } choices && !choices.Contains(text, StringComparer.OrdinalIgnoreCase))
            throw new CliException($"'{setting.Key}' must be one of {string.Join(", ", choices)}.");
        return new NodeValue { Kind = kind, Text = text };
    }
}
