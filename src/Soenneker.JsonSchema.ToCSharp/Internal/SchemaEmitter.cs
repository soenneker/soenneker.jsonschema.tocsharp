using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Soenneker.Utils.PooledStringBuilders;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Text.RegularExpressions;
using Soenneker.Utils.Json;

namespace Soenneker.JsonSchema.ToCSharp.Internal;

internal sealed class SchemaEmitter
{
    private const string _element = "global::System.Text.Json.JsonElement";
    private readonly JsonNode _root;
    private readonly JsonSchemaToCSharpOptions _options;
    private readonly CancellationToken _ct;
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly List<string> _diagnostics = [];
    private readonly Dictionary<JsonNode, string> _types = new();
    private readonly HashSet<JsonNode> _resolving = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<JsonNode, Uri> _scopes = new();
    private readonly HashSet<JsonNode> _draft2020 = [];
    private readonly Dictionary<string, int> _dynamicAnchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode> _ids = new(StringComparer.Ordinal);
    private readonly Uri _baseUri = new("https://jsonschema.invalid/schema");
    private readonly HashSet<string> _optionalTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _valueTypes = new(StringComparer.Ordinal) { "long", "ulong", "decimal", "bool" };
    private readonly SchemaMatcherEmitter _matchers;

    internal SchemaEmitter(JsonNode document, JsonSchemaToCSharpOptions options, CancellationToken ct)
    {
        CSharpNames.Validate(options.Namespace, nameof(options.Namespace), true);
        _options = options;
        _ct = ct;
        _root = document;
        _matchers = new SchemaMatcherEmitter(options.Namespace, Resolve, _draft2020.Contains, ct);
        _names.UnionWith(["Optional", "OptionalConverterFactory", "Models", "SchemaJsonContext", "JsonTypes", "JsonTypeCache", "UnionMatchers"]);
        _names.UnionWith([
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        ]);
        Index(_root, _baseUri);
        _ids.TryAdd(_baseUri.AbsoluteUri, _root);
        foreach ((string uri, string json) in options.ExternalSchemas)
        {
            var resource = new Uri(uri, UriKind.Absolute);
            JsonNode extra = JsonUtil.Deserialize(json, GeneratorJsonContext.Default.JsonNode) ?? throw new ArgumentException("External schema cannot be null: " + uri);
            Index(extra, resource, _draft2020.Contains(_root));
            if (!_ids.TryAdd(resource.AbsoluteUri, extra) && !ReferenceEquals(_ids[resource.AbsoluteUri], extra))
                throw new ArgumentException("Duplicate schema resource: " + uri);
        }
    }

    internal JsonSchemaToCSharpResult Finish(string rootType, IReadOnlyDictionary<string, string> namedTypes)
    {
        if (_options.FailOnUntypedSchemas && _diagnostics.Count > 0)
            throw new NotSupportedException(string.Join(Environment.NewLine, _diagnostics));
        EmitSerialization();
        if (_matchers.HasMatchers) _files["UnionMatchers.cs"] = _matchers.Finish();
        return new JsonSchemaToCSharpResult(new ReadOnlyDictionary<string, string>(_files),
            rootType, namedTypes, _diagnostics.AsReadOnly());
    }

    internal void RegisterOptional(string type) => _optionalTypes.Add(RuntimeType(type));

    // Nullable reference annotations are not runtime types; nullable value types are.
    private string RuntimeType(string type) => !type.Contains('?') ? type : Regex.Replace(type, @"(global::[A-Za-z0-9_.]+|[A-Za-z0-9_]+)\?",
        match => _valueTypes.Contains(match.Groups[1].Value) ? "global::System.Nullable<" + match.Groups[1].Value + ">" : match.Groups[1].Value).Replace("?", "");

    private void EmitSerialization()
    {
        string prefix = "global::" + _options.Namespace + ".";
        string[] optionalTypes = _optionalTypes.OrderBy(t => t, StringComparer.Ordinal).ToArray();
        using var registration = new PooledStringBuilder(4096);
        foreach (string type in optionalTypes)
        {
            registration.Append("        if (type == typeof(Optional<");
            registration.Append(type);
            registration.Append(">)) return OptionalConverter<");
            registration.Append(type);
            registration.AppendLine(">.Instance;");
        }

        foreach (string type in new[] { "Optional", "OptionalConverterFactory", "OptionalConverter", "JsonTypes", "JsonTypeCache" })
        {
            string template = Template(type).Replace("@@NAMESPACE@@", _options.Namespace);
            _files[type + ".cs"] = type == "OptionalConverterFactory"
                ? Insert(template, "@@CONVERTERS@@", registration.AsSpan())
                : template;
        }

        HashSet<string> types = _types.Values.Select(RuntimeType).ToHashSet(StringComparer.Ordinal);
        types.UnionWith(optionalTypes.Select(t => prefix + "Optional<" + t + ">"));
        types.Add(_element);
        using var attributes = new PooledStringBuilder(16384);
        var propertyNames = new HashSet<string>(StringComparer.Ordinal) { "Default", "Options", "GetTypeInfo", "GeneratedSerializerOptions", "Boolean", "Int64", "UInt64", "Decimal", "String", "JsonElement" };
        foreach (string type in types.OrderBy(t => t, StringComparer.Ordinal))
        {
            string propertyName = CSharpNames.Unique(type.Replace(prefix + "Models.", "").Replace(prefix, "")
                .Replace("global::System.Collections.Generic.", "").Replace("global::System.", ""), propertyNames);
            attributes.Append("[global::System.Text.Json.Serialization.JsonSerializable(typeof(");
            attributes.Append(type);
            attributes.Append(")");
            if (type is not ("bool" or "long" or "ulong" or "decimal" or "string" or _element))
            {
                attributes.Append(", TypeInfoPropertyName = \"");
                attributes.Append(propertyName);
                attributes.Append("\"");
            }
            attributes.AppendLine(")]");
        }
        string context = Template("SchemaJsonContext").Replace("@@NAMESPACE@@", _options.Namespace);
        _files["SchemaJsonContext.cs"] = Insert(context, "@@TYPES@@", attributes.AsSpan());

        static string Insert(string template, string marker, ReadOnlySpan<char> content)
        {
            int index = template.IndexOf(marker, StringComparison.Ordinal);
            return string.Concat(template.AsSpan(0, index), content, template.AsSpan(index + marker.Length));
        }
    }

    internal string GetType(JsonNode schema, string name)
    {
        if (!_scopes.ContainsKey(schema)) Index(schema, _baseUri);
        return Type(schema, name);
    }
    private static readonly ConcurrentDictionary<string, string> _templates = new(StringComparer.Ordinal);

    private static string Template(string name) => _templates.GetOrAdd(name, static name =>
    {
        using Stream stream =
            typeof(SchemaEmitter).Assembly.GetManifestResourceStream("JsonSchema.Templates." + name + ".txt") ??
            throw new InvalidOperationException("Missing generation template: " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private void Index(JsonNode schema, Uri scope, bool draft2020 = false, bool copy = false)
    {
        _ct.ThrowIfCancellationRequested();
        if (schema is JsonObject obj)
        {
            if (obj["$schema"] is JsonValue dialect && dialect.TryGetValue(out string? dialectText))
                draft2020 = dialectText?.TrimEnd('#') switch
                {
                    "https://json-schema.org/draft/2020-12/schema" => true,
                    "http://json-schema.org/draft-07/schema" or "http://json-schema.org/draft-06/schema" => false,
                    _ => throw new NotSupportedException("Supported JSON Schema dialects are Draft 6, 7 and 2020-12. Found " + dialectText)
                };
            if (obj["$id"] is JsonValue id && id.TryGetValue(out string? idText))
            {
                scope = new Uri(scope, idText);
                if (draft2020 && scope.Fragment.Length > 1)
                    throw new ArgumentException("Draft 2020-12 $id cannot have a non-empty fragment: " + idText);
                if (!copy && !_ids.TryAdd(scope.AbsoluteUri, schema))
                    throw new ArgumentException("Duplicate schema $id: " + scope);
            }
            if (draft2020)
            {
                if (obj["items"] is JsonArray)
                    throw new ArgumentException("Draft 2020-12 uses prefixItems for positional schemas at " + Location(schema));
                if (obj.ContainsKey("prefixItems") && obj["prefixItems"] is not JsonArray { Count: > 0 })
                    throw new ArgumentException("Expected a nonempty prefixItems array at " + Location(schema));
                if (!copy && obj["$anchor"] is JsonValue anchor)
                    RegisterAnchor(anchor.GetValue<string>(), scope, schema);
                if (!copy && obj["$dynamicAnchor"] is JsonValue dynamicAnchor)
                {
                    string name = dynamicAnchor.GetValue<string>();
                    RegisterAnchor(name, scope, schema);
                    _dynamicAnchors[name] = _dynamicAnchors.GetValueOrDefault(name) + 1;
                }
            }
        }

        _scopes[schema] = scope;
        if (draft2020) _draft2020.Add(schema);
        foreach (JsonNode child in Children(schema, draft2020))
            Index(child, scope, draft2020, copy);
    }

    private void RegisterAnchor(string name, Uri scope, JsonNode schema)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z_][-A-Za-z0-9._]*\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Invalid schema anchor: " + name);
        string uri = new Uri(scope, "#" + name).AbsoluteUri;
        if (!_ids.TryAdd(uri, schema))
            throw new ArgumentException("Duplicate schema anchor: " + uri);
    }

    private static IEnumerable<JsonNode> Children(JsonNode schema, bool draft2020)
    {
        if (schema is not JsonObject obj)
            yield break;
        foreach (string key in new[] { "properties", "patternProperties", "definitions", "$defs", draft2020 ? "dependentSchemas" : "dependencies" })
            if (obj[key] is JsonObject map)
                foreach (JsonNode? child in map.Select(x => x.Value))
                    if (child is JsonObject || child?.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                        yield return child;
        foreach (string key in new[]
                 {
                     "additionalProperties", draft2020 ? "unevaluatedItems" : "additionalItems", "contains", "propertyNames", "not", "if", "then",
                     "else", "items"
                 })
            if (obj[key] is JsonObject || obj[key]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                yield return obj[key]!;
        if (draft2020)
            foreach (string key in new[] { "unevaluatedProperties", "contentSchema" })
                if (obj[key] is { } child)
                    yield return child;
        foreach (string key in new[] { "allOf", "anyOf", "oneOf", draft2020 ? "prefixItems" : "items" })
            if (obj[key] is JsonArray array)
                foreach (JsonNode? child in array)
                    if (child != null)
                        yield return child;
    }

    private readonly Dictionary<(string Scope, string Reference), JsonNode> _resolved = new();

    private JsonNode Resolve(JsonNode schema, string reference)
    {
        Uri scope = _scopes.GetValueOrDefault(schema, _baseUri);
        if (!_resolved.TryGetValue((scope.AbsoluteUri, reference), out JsonNode? resolved))
            _resolved[(scope.AbsoluteUri, reference)] = resolved = ResolveReference(new Uri(scope, reference), reference);

        if (_draft2020.Contains(schema) && schema["$dynamicRef"] != null && resolved is JsonObject target &&
            target["$dynamicAnchor"] is JsonValue anchor && _dynamicAnchors.GetValueOrDefault(anchor.GetValue<string>()) > 1 &&
            new Uri(scope, reference).Fragment == "#" + anchor.GetValue<string>())
            throw new NotSupportedException("A dynamic reference with multiple possible bindings requires runtime scope: " + reference);
        return resolved;
    }

    private JsonNode ResolveReference(Uri target, string reference)
    {
        if (_ids.TryGetValue(target.AbsoluteUri, out JsonNode? direct))
            return direct;
        string resource = target.GetLeftPart(UriPartial.Query);
        if (!_ids.TryGetValue(resource, out JsonNode? root))
        {
            // A root $id may contain an empty fragment.
            if (!_ids.TryGetValue(resource + "#", out root))
                throw new NotSupportedException(
                    $"Reference '{reference}' is not in this document. Bundle external schemas before generating.");
        }

        string fragment = Uri.UnescapeDataString(target.Fragment);
        if (fragment.Length == 0 || fragment == "#")
            return root;
        if (!fragment.StartsWith("#/", StringComparison.Ordinal))
            throw new NotSupportedException("Unresolved schema anchor: " + reference);
        JsonNode? current = root;
        foreach (string part in fragment[2..].Split('/'))
        {
            string key = part.Replace("~1", "/").Replace("~0", "~");
            current = current switch
            {
                JsonObject map => map[key],
                JsonArray list when int.TryParse(key, out int index) && index >= 0 && index < list.Count => list[index],
                _ => null
            };
            if (current == null)
                throw new ArgumentException("Unresolved $ref: " + reference);
        }

        return current!;
    }

    private string Type(JsonNode schema, string suggestion)
    {
        _ct.ThrowIfCancellationRequested();
        if (_types.TryGetValue(schema, out string? cached))
            return cached;
        if (!_resolving.Add(schema))
            return Fallback(schema, "Recursive alias without an object boundary");
        try
        {
            string result = BuildType(schema, suggestion);
            _types[schema] = result;
            return result;
        }
        finally
        {
            _resolving.Remove(schema);
        }
    }

    private JsonValue? Reference(JsonObject obj) => SchemaKeywords.Reference(obj, _draft2020.Contains(obj));

    private string BuildType(JsonNode schema, string suggestion)
    {
        if (schema is not JsonObject obj)
            return schema.GetValueKind() == JsonValueKind.True ? _element : Fallback(schema, "Unsatisfiable boolean schema");
        if (Reference(obj) is JsonValue reference)
        {
            string text = reference.GetValue<string>();
            JsonNode target = Resolve(schema, text);
            if (_draft2020.Contains(schema))
            {
                // In 2020-12 a reference is an applicator. Its siblings also constrain the instance.
                if (obj.ContainsKey("properties") || obj.ContainsKey("required") || obj.ContainsKey("allOf"))
                    return Intersection(obj, suggestion);
                if (obj.ContainsKey("anyOf") || obj.ContainsKey("oneOf") || obj.ContainsKey("prefixItems"))
                    return Fallback(schema, "Reference combined with a second shape");
                if (obj["enum"] is JsonArray { Count: > 0 } choices && choices.All(v => v?.GetValueKind() == JsonValueKind.String))
                    return EmitEnum(schema, suggestion, choices);
            }
            return Type(target, ReferenceName(target, text, suggestion));
        }

        foreach (string key in new[] { "anyOf", "oneOf" })
            if (obj[key] is JsonArray union)
            {
                JsonNode[] nonNull = union.Where(x => x != null && !IsNull(x)).Select(x => x!).ToArray();
                if (nonNull.Length == 1 && union.Count == 2 && !obj.ContainsKey("type"))
                    return Nullable(Type(nonNull[0], suggestion));
                if (union.Count == 1) return Type(union[0]!, suggestion);
                return EmitUnion(schema, suggestion, union, key == "oneOf");
            }

        if (obj["allOf"] is JsonArray allOf)
        {
            if (allOf.Count == 1 && !obj.ContainsKey("properties") && !obj.ContainsKey("type") &&
                (!_draft2020.Contains(obj) || !obj.ContainsKey("required")))
                return Type(allOf[0]!, suggestion);
            return Intersection(obj, suggestion);
        }

        List<string> types = obj["type"] switch
        {
            JsonValue value => [value.GetValue<string>()],
            JsonArray array => array.Select(x => x!.GetValue<string>()).ToList(),
            _ => []
        };
        bool nullable = types.Remove("null");
        if (types.Count > 1)
            {
                var alternatives = new JsonArray();
                foreach (string type in types)
                {
                    JsonObject branch = obj.DeepClone().AsObject();
                    branch["type"] = type;
                    alternatives.Add((JsonNode)branch);
                }
                if (nullable) alternatives.Add((JsonNode)new JsonObject { ["type"] = "null" });
                return EmitUnion(schema, suggestion, alternatives, false);
            }
        string? kind = types.SingleOrDefault();
        if (obj["enum"] is JsonArray values && values.Count > 0 &&
            values.All(x => x == null || x.GetValueKind() == JsonValueKind.String) && values.Any(x => x != null) &&
            (kind is null or "string"))
        {
            nullable = kind == null ? values.Any(x => x == null) : nullable && values.Any(x => x == null);
            string enumType = EmitEnum(schema, suggestion, values);
            return nullable ? Nullable(enumType) : enumType;
        }

        string result = kind switch
        {
            "object" => EmitObject(schema, suggestion, obj),
            "array" => EmitArray(schema, suggestion, obj),
            "string" => "string",
            "integer" => obj["format"]?.ToString() is "uint64" or "uint" ? "ulong" : "long",
            "number" => "decimal",
            "boolean" => "bool",
            _ when nullable || obj.All(p => p.Key is "description" or "title" or "default" or "$schema" or "$id" or "id"
                or "definitions" or "$defs" or "examples" or "$comment" or "$anchor" or "$dynamicAnchor" or "deprecated" or "readOnly" or "writeOnly") => _element,
            _ when _options.InferTypesFromKeywords && obj.ContainsKey("pattern") => "string",
            _ when _options.InferTypesFromKeywords && obj.ContainsKey("properties") => EmitObject(schema, suggestion, obj),
            _ when obj["const"] is JsonValue constant && constant.TryGetValue<string>(out _) => EmitEnum(schema, suggestion, new JsonArray(obj["const"]!.DeepClone())),
            _ => Fallback(schema, "Unconstrained or inferred schema")
        };
        return nullable && result != _element ? Nullable(result) : result;
    }

    private string ReferenceName(JsonNode target, string reference, string fallback)
    {
        if (ReferenceEquals(target, _root))
            return "Root";
        string tail = reference[(reference.LastIndexOf('/') + 1)..];
        return tail is "#" or "" ? fallback : Uri.UnescapeDataString(tail).Replace("~1", "/").Replace("~0", "~");
    }

    private string EmitUnion(JsonNode schema, string suggestion, IEnumerable<JsonNode?> union, bool exclusive)
    {
        string name = CSharpNames.Unique(suggestion, _names);
        string converter = CSharpNames.Unique(name + "JsonConverter", _names);
        string full = "global::" + _options.Namespace + ".Models." + name;
        _types[schema] = full;
        bool hasCommonShape = schema is JsonObject source && (source.ContainsKey("properties") || source.ContainsKey("required"));
        (JsonNode Node, int Index, string Type)[] variants = union.Select((node, index) =>
        {
            JsonNode variant = node!;
            if (hasCommonShape)
            {
                JsonObject common = schema.DeepClone().AsObject();
                common.Remove("oneOf");
                common.Remove("anyOf");
                common.Remove("$id");
                variant = new JsonObject { ["allOf"] = new JsonArray(common, node!.DeepClone()) };
            }
            // Synthetic branches retain the enclosing resource's scope without declaring its IDs again.
            if (!_scopes.ContainsKey(variant))
            {
                if (!hasCommonShape && variant is JsonObject clone) clone.Remove("$id");
                Index(variant, _scopes.GetValueOrDefault(schema, _baseUri), _draft2020.Contains(schema), copy: true);
            }
            return (Node: variant, Index: index + 1, Type: Type(variant, name + "Variant" + (index + 1)));
        }).ToArray();
        using var code = new PooledStringBuilder(4096);
        code.AppendLine("// <auto-generated/>\n#nullable enable\nnamespace " + _options.Namespace + ".Models;");
        code.AppendLine("/// <summary>A schema union. Variant identifies the selected alternative; AsVariant methods expose typed values.</summary>");
        code.AppendLine("[global::System.Text.Json.Serialization.JsonConverter(typeof(" + converter + "))]");
        code.AppendLine("public sealed class " + name + "\n{");
        code.AppendLine("    private readonly object? _value;\n    public int Variant { get; }\n    internal " + name + "(int variant, object? value) { Variant = variant; _value = value; }");
        foreach ((JsonNode Node, int Index, string Type) variant in variants)
        {
            code.AppendLine("    public static " + name + " FromVariant" + variant.Index + "(" + variant.Type + " value) => new(" + variant.Index + ", value);");
            code.AppendLine("    public " + variant.Type + " AsVariant" + variant.Index + "() => Variant == " + variant.Index + " ? (" + variant.Type + ")_value! : throw new global::System.InvalidOperationException(\"Different union variant.\");");
        }
        code.AppendLine("}");
        _files["Models/" + name + ".cs"] = code.ToString();
        code.Clear();
        code.AppendLine("// <auto-generated/>\n#nullable enable\nnamespace " + _options.Namespace + ".Models;");
        code.AppendLine("internal sealed class " + converter + " : global::System.Text.Json.Serialization.JsonConverter<" + name + ">\n{");
        code.AppendLine("    public override bool HandleNull => true;");
        code.AppendLine("    public override " + name + " Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type type, global::System.Text.Json.JsonSerializerOptions options)\n    {");
        // Only the first anyOf alternative can win without checking the remaining branches.
        if (!exclusive && variants.Length != 0 && variants[0].Node is JsonObject first &&
            first.All(p => p.Key is "type" or "enum" or "description" or "title" or "default" or "examples" or "$comment"))
        {
            bool stringType = first["type"] is JsonValue type && type.TryGetValue(out string? kind) && kind == "string";
            string? guard = null;
            if (first["enum"] is JsonArray { Count: > 0 } choices && (!first.ContainsKey("type") || stringType) &&
                choices.All(v => v?.GetValueKind() == JsonValueKind.String))
                guard = " && (" + string.Join(" || ", choices.Select(v => "reader.ValueTextEquals(" + CSharpNames.Literal(v!.GetValue<string>()) + "u8)")) + ")";
            else if (stringType && !first.ContainsKey("enum"))
                guard = "";

            if (guard is not null)
            {
                code.AppendLine("        if (reader.TokenType == global::System.Text.Json.JsonTokenType.String" + guard + ")");
                code.AppendLine("            return " + name + ".FromVariant1(global::System.Text.Json.JsonSerializer.Deserialize(ref reader, global::" + _options.Namespace + ".JsonTypes.Get<" + variants[0].Type + ">(options))!);");
            }
        }
        code.AppendLine("        using var document = global::System.Text.Json.JsonDocument.ParseValue(ref reader);\n        var value = document.RootElement;\n        int selected = 0;");
        const string invalidUnion = "throw new global::System.Text.Json.JsonException(\"Value does not match the schema union.\");";
        foreach ((JsonNode Node, int Index, string Type) variant in variants)
        {
            string condition = "if (global::" + _options.Namespace + ".UnionMatchers." + _matchers.Register(variant.Node) + "(value))";
            if (exclusive)
                code.AppendLine("        " + condition + " { if (selected != 0) " + invalidUnion + " selected = " + variant.Index + "; }");
            else
                code.AppendLine("        " + (variant.Index == 1 ? "" : "else ") + condition + " selected = " + variant.Index + ";");
        }
        code.AppendLine("        if (selected == 0) " + invalidUnion + "\n        return selected switch\n        {");
        foreach ((JsonNode Node, int Index, string Type) variant in variants)
            code.AppendLine("            " + variant.Index + " => " + name + ".FromVariant" + variant.Index + "(global::System.Text.Json.JsonSerializer.Deserialize(value, global::" + _options.Namespace + ".JsonTypes.Get<" + variant.Type + ">(options))!),");
        code.AppendLine("            _ => throw new global::System.Text.Json.JsonException()\n        };\n    }");
        code.AppendLine("    public override void Write(global::System.Text.Json.Utf8JsonWriter writer, " + name + " value, global::System.Text.Json.JsonSerializerOptions options)\n    {\n        global::System.ArgumentNullException.ThrowIfNull(value);\n        switch (value.Variant)\n        {");
        foreach ((JsonNode Node, int Index, string Type) variant in variants)
            code.AppendLine("            case " + variant.Index + ": global::System.Text.Json.JsonSerializer.Serialize(writer, value.AsVariant" + variant.Index + "(), global::" + _options.Namespace + ".JsonTypes.Get<" + variant.Type + ">(options)); return;");
        code.AppendLine("            default: throw new global::System.Text.Json.JsonException();\n        }\n    }\n}");
        _files["Models/" + converter + ".cs"] = code.ToString();
        return full;
    }

    private string EmitArray(JsonNode schema, string suggestion, JsonObject obj)
    {
        bool modern = _draft2020.Contains(schema);
        JsonNode? items = SchemaKeywords.Items(obj, modern);
        if (modern)
        {
            if (obj["prefixItems"] is JsonArray prefix)
            {
                // A list can contain any of the positional types. The matcher checks their actual positions.
                var allowed = new List<JsonNode>();
                foreach (JsonNode? entry in prefix.Append(items ?? JsonValue.Create(true)))
                {
                    if (entry == null) throw new ArgumentException("Null prefixItems schema at " + Location(obj));
                    if (entry.GetValueKind() == JsonValueKind.False) break;
                    if (!allowed.Any(other => JsonNode.DeepEquals(other, entry))) allowed.Add(entry);
                }
                string element = allowed.Count switch
                {
                    0 => _element,
                    1 => Type(allowed[0], suggestion + "Item"),
                    _ => EmitUnion(new JsonObject(), suggestion + "Item", allowed, false)
                };
                return "global::System.Collections.Generic.List<" + element + ">";
            }
            if (items?.GetValueKind() == JsonValueKind.False)
                return "global::System.Collections.Generic.List<" + _element + ">";
        }
        string item = items switch
        {
            JsonObject child => Type(child, suggestion + "Item"),
            JsonValue child => Type(child, suggestion + "Item"),
            _ => _element
        };
        if (items is JsonArray)
            _diagnostics.Add(Location(schema) + ": Tuple items are preserved as JsonElement values.");
        return "global::System.Collections.Generic.List<" + item + ">";
    }

    private string Intersection(JsonObject obj, string suggestion)
    {
        var parts = new List<JsonObject>();
        if (ObjectParts(obj, parts, []) && parts.Any(p => HasObjectType(p) ||
            _draft2020.Contains(obj) && _options.InferTypesFromKeywords && p.ContainsKey("properties")))
            return EmitObject(obj, suggestion, obj, parts);
        return Fallback(obj, "Intersection without a single object shape");
    }

    private bool ObjectParts(JsonNode schema, List<JsonObject> parts, HashSet<JsonNode> visiting)
    {
        if (!visiting.Add(schema))
            return false;
        try
        {
            if (schema is not JsonObject obj)
                return schema.GetValueKind() == JsonValueKind.True;
            if (Reference(obj) is JsonValue reference)
            {
                if (!ObjectParts(Resolve(schema, reference.GetValue<string>()), parts, visiting)) return false;
                if (!_draft2020.Contains(schema)) return true;
            }
            if (obj.ContainsKey("anyOf") || obj.ContainsKey("oneOf"))
                return false;
            if (obj["type"] != null && !HasObjectType(obj))
                return false;
            parts.Add(obj);
            return obj["allOf"] is not JsonArray all || all.All(x => x != null && ObjectParts(x, parts, visiting));
        }
        finally
        {
            visiting.Remove(schema);
        }
    }

    private static bool HasObjectType(JsonObject obj) =>
        obj["type"] is JsonValue value && value.TryGetValue(out string? type) && type == "object";

    private string EmitObject(JsonNode schema, string suggestion, JsonObject obj, List<JsonObject>? parts = null)
    {
        if (parts == null && !ReferenceEquals(schema, _root) && obj["properties"] == null &&
            obj["patternProperties"] == null && SchemaKeywords.AdditionalProperties(obj, _draft2020.Contains(obj)) is JsonObject items)
            return "global::System.Collections.Generic.Dictionary<string, " + Type(items, suggestion + "Value") + ">";
        string name = CSharpNames.Unique(suggestion, _names);
        string fullName = "global::" + _options.Namespace + ".Models." + name;
        _types[schema] = obj["type"] is JsonArray types && types.Any(x => x?.GetValue<string>() == "null")
            ? Nullable(fullName)
            : fullName;
        using var code = new PooledStringBuilder(2048);
        code.Append("// <auto-generated/>\n#nullable enable\nnamespace " + _options.Namespace +
                                     ".Models;\n\n");
        string description = obj["description"]?.GetValue<string>() ?? "A generated schema model.";
        code.AppendLine("/// <summary>" + CSharpNames.Xml(description) + "</summary>");
        code.AppendLine("public sealed class " + name + "\n{");
        var memberNames = new HashSet<string>(StringComparer.Ordinal) { name, "AdditionalProperties" };
        var required = new HashSet<string>(StringComparer.Ordinal);
        var properties = new SortedDictionary<string, List<JsonNode>>(StringComparer.Ordinal);
        foreach (JsonObject part in parts ?? [obj])
        {
            if (part["required"] is JsonArray requiredNames)
                required.UnionWith(requiredNames.Select(x => x!.GetValue<string>()));
            if (part["properties"] is not JsonObject map)
                continue;
            foreach ((string key, JsonNode? value) in map)
            {
                if (value == null)
                    throw new ArgumentException("Property schema cannot be null: " + key);
                if (!properties.TryGetValue(key, out List<JsonNode>? list))
                    properties[key] = list = [];
                list.Add(value);
            }
        }

        foreach ((string jsonName, List<JsonNode> candidates) in properties)
        {
            JsonNode property = candidates[0];
            JsonNode? first = null;
            bool conflict = false;
            // Resolve all aliases, even after a conflict, so malformed references are still diagnosed.
            foreach (JsonNode candidate in candidates)
            {
                if (candidate is JsonObject metadata && !metadata.Any(p => p.Key is not ("title" or "description" or "default" or "examples" or "version" or "features")))
                    continue;

                JsonNode resolved = candidate is JsonObject declaration && Reference(declaration) is JsonValue reference
                    ? Resolve(candidate, reference.GetValue<string>())
                    : candidate;
                if (first == null)
                {
                    property = candidate;
                    first = resolved;
                }
                else if (!conflict)
                    conflict = !JsonNode.DeepEquals(first, resolved);
            }

            string member = CSharpNames.Unique(jsonName, memberNames);
            string type = conflict ? Fallback(property, "Intersecting property schemas") : Type(property, name + member);
            bool isRequired = required.Contains(jsonName);
            if (property is JsonObject p && p["description"] is JsonValue desc)
            {
                code.Append("    /// <summary>");
                code.Append(CSharpNames.Xml(desc.GetValue<string>()));
                code.AppendLine("</summary>");
            }
            code.Append("    [global::System.Text.Json.Serialization.JsonPropertyName(");
            code.Append(CSharpNames.Literal(jsonName));
            code.AppendLine(")]");
            if (isRequired)
            {
                code.Append("    public required ");
                code.Append(type);
            }
            else
            {
                RegisterOptional(type);
                code.AppendLine(
                    "    [global::System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]");
                code.Append("    public global::");
                code.Append(_options.Namespace);
                code.Append(".Optional<");
                code.Append(type);
                code.Append(">");
            }
            code.Append(" ");
            code.Append(member);
            code.AppendLine(" { get; set; }\n");
        }

        // Preserve additional and pattern properties without dropping payload data.
        code.AppendLine("    [global::System.Text.Json.Serialization.JsonExtensionData]");
        code.AppendLine(
            "    public global::System.Collections.Generic.Dictionary<string, global::System.Text.Json.JsonElement>? AdditionalProperties { get; set; }");
        code.AppendLine("}");
        _files["Models/" + name + ".cs"] = code.ToString();
        return fullName;
    }

    private string EmitEnum(JsonNode schema, string suggestion, JsonArray values)
    {
        string name = CSharpNames.Unique(suggestion, _names);
        string converter = CSharpNames.Unique(name + "JsonConverter", _names);
        using var code = new PooledStringBuilder(2048);
        code.Append("// <auto-generated/>\n#nullable enable\nnamespace " + _options.Namespace +
                                     ".Models;\n\n");
        code.AppendLine("[global::System.Text.Json.Serialization.JsonConverter(typeof(" + converter + "))]");
        code.AppendLine("public enum " + name + "\n{");
        var members = new HashSet<string>(StringComparer.Ordinal) { name, "value__" };
        var mapping = new List<(string Json, string Member)>(values.Count);
        var seen = new HashSet<string>(values.Count, StringComparer.Ordinal);
        foreach (JsonNode? value in values)
        {
            if (value == null) continue;
            string text = value.GetValue<string>();
            if (!seen.Add(text))
                throw new ArgumentException("Duplicate enum value at " + Location(schema));
            string member = CSharpNames.Unique(text, members);
            mapping.Add((text, member));
            code.AppendLine("    [global::System.Text.Json.Serialization.JsonStringEnumMemberName(" +
                            CSharpNames.Literal(text) + ")]");
            code.AppendLine("    " + member + ",");
        }

        code.AppendLine("}");
        _files["Models/" + name + ".cs"] = code.ToString();
        code.Clear();
        code.AppendLine("// <auto-generated/>\n#nullable enable\nnamespace " + _options.Namespace + ".Models;");
        code.AppendLine("internal sealed class " + converter +
                        " : global::System.Text.Json.Serialization.JsonConverter<" + name + ">\n{");
        code.AppendLine("    public override " + name +
                        " Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options)\n    {");
        code.AppendLine(
            "        if (reader.TokenType != global::System.Text.Json.JsonTokenType.String) throw new global::System.Text.Json.JsonException(\"Expected an enum string.\");");
        foreach ((string json, string member) in mapping)
            code.AppendLine("        if (reader.ValueTextEquals(" + CSharpNames.Literal(json) + "u8)) return " + name + "." + member + ";");
        code.AppendLine("        throw new global::System.Text.Json.JsonException(\"Unknown enum value.\");\n    }");
        code.AppendLine("    public override void Write(global::System.Text.Json.Utf8JsonWriter writer, " + name +
                        " value, global::System.Text.Json.JsonSerializerOptions options)\n    {");
        code.AppendLine("        writer.WriteStringValue(value switch\n        {");
        foreach ((string json, string member) in mapping)
            code.AppendLine("            " + name + "." + member + " => " + CSharpNames.Literal(json) + ",");
        code.AppendLine(
            "            _ => throw new global::System.Text.Json.JsonException(\"Unknown enum value.\")\n        });\n    }\n}");
        _files["Models/" + converter + ".cs"] = code.ToString();
        string fullName = "global::" + _options.Namespace + ".Models." + name;
        _valueTypes.Add(fullName);
        return fullName;
    }

    private string Fallback(JsonNode schema, string reason)
    {
        string diagnostic = Location(schema) + ": " + reason +
                            " uses JsonElement; constraints remain in the source schema.";
        if (!_diagnostics.Contains(diagnostic))
            _diagnostics.Add(diagnostic);
        return _element;
    }

    private static string Location(JsonNode node) => node.GetPath();

    private static bool IsNull(JsonNode node) => node is JsonObject obj && obj["type"] is JsonValue value &&
                                                 value.TryGetValue(out string? type) && type == "null";

    private static string Nullable(string type) => type.EndsWith('?') || type == _element ? type : type + "?";
}



