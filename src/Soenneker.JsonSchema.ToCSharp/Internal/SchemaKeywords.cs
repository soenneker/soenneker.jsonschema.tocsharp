using System;
using System.Text.Json.Nodes;

namespace Soenneker.JsonSchema.ToCSharp.Internal;

internal static class SchemaKeywords
{
    internal static JsonValue? Reference(JsonObject obj, bool draft2020)
    {
        if (!draft2020 || obj["$dynamicRef"] == null) return obj["$ref"] as JsonValue;
        if (obj.ContainsKey("$ref"))
            throw new NotSupportedException("Concurrent $ref and $dynamicRef at " + obj.GetPath());
        return obj["$dynamicRef"]!.AsValue();
    }

    // Only a local shape lets us determine the remaining members without runtime evaluation annotations.
    private static bool Local(JsonObject obj) =>
        !obj.ContainsKey("$ref") && !obj.ContainsKey("$dynamicRef") && !obj.ContainsKey("allOf") &&
        !obj.ContainsKey("anyOf") && !obj.ContainsKey("oneOf") && !obj.ContainsKey("if");

    internal static JsonNode? AdditionalProperties(JsonObject obj, bool draft2020) =>
        obj["additionalProperties"] ?? (draft2020 && obj.ContainsKey("unevaluatedProperties") &&
            !obj.ContainsKey("dependentSchemas") && Local(obj) ? obj["unevaluatedProperties"] : null);

    internal static JsonNode? Items(JsonObject obj, bool draft2020) =>
        obj["items"] ?? (draft2020 && obj.ContainsKey("unevaluatedItems") &&
            !obj.ContainsKey("contains") && Local(obj) ? obj["unevaluatedItems"] : null);
}
