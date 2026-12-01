using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Reads an entity prototype's components as YAML, with what it inherits. The server keeps each prototype's own YAML
/// only, and some components (Sprite, IconSmooth, visualizers) exist only on the client, so the parsed prototype
/// doesn't have them either. Merging is the usual one: the nearest prototype's fields win, the rest come from its
/// parents in order.
/// </summary>
public static class PrototypeYaml
{
    public static Dictionary<string, MappingDataNode> Components(IPrototypeManager proto, string id)
    {
        var result = new Dictionary<string, MappingDataNode>();
        Visit(proto, id, result, new HashSet<string>());
        return result;
    }

    private static void Visit(IPrototypeManager proto, string id, Dictionary<string, MappingDataNode> result, HashSet<string> seen)
    {
        if (!seen.Add(id) || !proto.TryGetMapping(typeof(EntityPrototype), id, out var mapping))
            return;

        if (mapping.TryGet("components", out SequenceDataNode? components))
        {
            foreach (var node in components)
            {
                if (node is not MappingDataNode comp || !comp.TryGet("type", out ValueDataNode? type))
                    continue;

                if (!result.TryGetValue(type.Value, out var merged))
                {
                    result[type.Value] = comp.Copy();
                    continue;
                }

                foreach (var (key, value) in comp)
                {
                    if (!merged.Has(key))
                        merged.Add(key, value.Copy());
                }
            }
        }

        if (mapping.TryGet("parent", out var parent))
        {
            if (parent is ValueDataNode single)
                Visit(proto, single.Value, result, seen);
            else if (parent is SequenceDataNode many)
            {
                foreach (var p in many)
                {
                    if (p is ValueDataNode v)
                        Visit(proto, v.Value, result, seen);
                }
            }
        }
    }
}
