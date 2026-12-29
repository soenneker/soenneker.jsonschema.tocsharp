using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.JsonSchema.ToCSharp.Abstract;
using Soenneker.Tests.HostedUnit;

namespace Soenneker.JsonSchema.ToCSharp.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class SchemaGenerationTests : HostedUnitTest
{
    private readonly IJsonSchemaToCSharp _generator;

    public SchemaGenerationTests(Host host) : base(host)
    {
        _generator = Resolve<IJsonSchemaToCSharp>(true);
    }

    [Test]
    public async ValueTask AnyOf_preserves_first_matching_string_branch(CancellationToken cancellationToken)
    {
        var result = _generator.Generate("""
            {"title":"Choice","anyOf":[{"enum":["first","second"]},{"type":"string","pattern":"^other"}]}
            """, new() { Namespace = "Example" }, cancellationToken: cancellationToken);
        if (!result.Files.Values.Any(source => source.Contains("reader.ValueTextEquals(") && source.Contains(".FromVariant1(")))
            throw new Exception("Expected a direct enum reader in the union converter.");

        await CompileAndRun(result, """
            using System.Text.Json;
            using Example;
            using Example.Models;
            var options = SchemaJsonContext.Default.Options;
            if (JsonSerializer.Deserialize<Choice>("\"\\u0066irst\"", options)!.Variant != 1 ||
                JsonSerializer.Deserialize<Choice>("\"other\"", options)!.Variant != 2)
                throw new System.Exception("Incorrect union variant.");
            try { JsonSerializer.Deserialize<Choice>("\"invalid\"", options); }
            catch (JsonException) { return; }
            throw new System.Exception("Invalid union accepted.");
            """, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask Unions_use_string_and_numeric_constraints(CancellationToken cancellationToken)
    {
        var result = _generator.Generate("""
            {"title":"Choice","oneOf":[
              {"type":"string","pattern":"^a","maxLength":3},
              {"type":"string","pattern":"^b","minLength":2},
              {"type":"number","exclusiveMinimum":0,"maximum":10,"multipleOf":2},
              {"type":"number","minimum":20,"exclusiveMaximum":30}]}
            """, new() { Namespace = "Example" }, cancellationToken: cancellationToken);
        await CompileAndRun(result, """
            using System.Text.Json;
            using Example;
            using Example.Models;
            foreach (string json in new[] { "\"abc\"", "\"bb\"", "2", "20" })
                JsonSerializer.Deserialize<Choice>(json, SchemaJsonContext.Default.Options);
            foreach (string json in new[] { "\"abcd\"", "\"b\"", "\"zzz\"", "3", "0", "30" })
            {
                try { JsonSerializer.Deserialize<Choice>(json, SchemaJsonContext.Default.Options); }
                catch (JsonException) { continue; }
                throw new System.Exception("Invalid union accepted: " + json);
            }
            """, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask Definitions_maps_allOf_and_nullable_enums_compile(CancellationToken cancellationToken)
    {
        var result = _generator.Generate("""
            {"definitions":{
              "Base":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]},
              "Derived":{"type":"object","allOf":[{"$ref":"#/definitions/Base"}],"properties":{"name":{},"state":{"type":["string","null"],"enum":["a","b",null]}}},
              "Map":{"type":"object","additionalProperties":{"$ref":"#/definitions/Derived"}},
              "a/b~c":{"type":"object","properties":{"mixed":{"type":["string","integer","null"]}}},
              "Alias":{"$ref":"#/definitions/a~1b~0c"}}}
            """, new() { Namespace = "Example" }, cancellationToken: cancellationToken);
        Check(result.RootType == "global::System.Text.Json.JsonElement", "Definitions-only root must remain unconstrained");
        Check(result.NamedTypes["#/definitions/a~1b~0c"] == result.NamedTypes["#/definitions/Alias"], "Escaped reference mismatch");
        await CompileAndRun(result, """
            using System.Text.Json;
            using Example;
            using Example.Models;
            var value = JsonSerializer.Deserialize<Derived>("{\"name\":\"test\",\"state\":null}", SchemaJsonContext.Default.Options)!;
            if (value.Name != "test" || !value.State.IsDefined || value.State.Value != null) throw new System.Exception("Inherited/nullable property");
            """, cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask AdaptiveCards_compile_and_round_trip(CancellationToken cancellationToken)
    {
        // Microsoft AdaptiveCards, MIT: schemas/1.5.0/adaptive-card.json, retrieved 2026-09-24.
        string json = await Resolve<IFileUtil>(true).Read(Path.Combine(AppContext.BaseDirectory, "Fixtures", "adaptive-card-1.5.json"), cancellationToken: cancellationToken);
        JsonSchemaToCSharpResult result = _generator.Generate(json, new() { Namespace = "Cards" }, cancellationToken: cancellationToken);
        Check(result.Diagnostics.Count == 0, string.Join('\n', result.Diagnostics));
        string root = result.NamedTypes["#/definitions/AdaptiveCard"];
        await CompileAndRun(result, $$""""
            using System.Text.Json;
            const string json = """{"type":"AdaptiveCard","version":"1.5","body":[{"type":"TextBlock","text":"Hello","wrap":true},{"type":"ColumnSet","columns":[{"type":"Column","items":[{"type":"FactSet","facts":[{"title":"Status","value":"Ready"}]}]}]}],"actions":[{"type":"Action.OpenUrl","title":"Open","url":"https://example.com"}]}""";
            var value = JsonSerializer.Deserialize<{{root}}>(json, Cards.SchemaJsonContext.Default.Options)!;
            string serialized = JsonSerializer.Serialize(value, Cards.SchemaJsonContext.Default.Options);
            if (!JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement, JsonDocument.Parse(serialized).RootElement))
                throw new System.Exception(serialized);
            """", cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask Recursive_models_optional_null_enums_and_unions_round_trip(CancellationToken cancellationToken)
    {
        const string schema = """
            {"type":"object","title":"Document","required":["name","choice"],"properties":{
              "name":{"type":"string"},"note":{"type":["string","null"]},
              "state":{"enum":["in-progress","done"]},"child":{"$ref":"#"},
              "choice":{"oneOf":[{"type":"string"},{"type":"integer"}]},
              "values":{"type":"array","items":{"type":"boolean"}}}}
            """;
        var result = _generator.Generate(schema, new() { Namespace = "Example" }, cancellationToken: cancellationToken);
        await CompileAndRun(result, """"
            using System.Text.Json;
            using Example;
            using Example.Models;
            const string json = """{"name":"root","note":null,"state":"in-progress","choice":42,"child":{"name":"child","choice":"text"}}""";
            var value = JsonSerializer.Deserialize<Document>(json, SchemaJsonContext.Default.Options)!;
            if (!value.Note.IsDefined || value.Note.Value != null || value.Values.IsDefined) throw new System.Exception("Optional semantics");
            string output = JsonSerializer.Serialize(value, SchemaJsonContext.Default.Options);
            if (!JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement, JsonDocument.Parse(output).RootElement)) throw new System.Exception(output);
            try { JsonSerializer.Deserialize<Document>("{\"name\":\"bad\",\"choice\":true}", SchemaJsonContext.Default.Options); }
            catch (JsonException) { return; }
            throw new System.Exception("Invalid union accepted");
            """", cancellationToken: cancellationToken);
    }

    [Test]
    public async ValueTask Draft2020_definitions_anchors_and_reference_siblings_round_trip(CancellationToken cancellationToken)
    {
        var result = _generator.Generate("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema","$id":"https://example.org/platform",
             "$defs":{
               "Base":{"type":"object","$anchor":"base","properties":{"symbol":{"type":"string"}}},
               "GuidanceResponse":{"$ref":"#base","required":["symbol","guidance"],
                 "properties":{"guidance":{"type":"array","items":{"$ref":"#/$defs/Observation"}}}},
               "Observation":{"$dynamicAnchor":"observation","type":"object","required":["metric","low"],
                 "properties":{"metric":{"type":"string"},"low":{"type":["number","null"]},
                   "previous":{"anyOf":[{"type":"null"},{"$dynamicRef":"#observation"}]}}}}}
            """, new() { Namespace = "Example" }, cancellationToken);
        Check(result.RootType == "global::System.Text.Json.JsonElement", result.RootType);
        Check(result.NamedTypes.Count == 3 && result.Diagnostics.Count == 0, "Unexpected bundle output");
        string type = result.NamedTypes["#/$defs/GuidanceResponse"];
        await CompileAndRun(result, $$$""""
            using System.Text.Json;
            var options = Example.SchemaJsonContext.Default.Options;
            const string json = """{"symbol":"ABC","guidance":[{"metric":"EPS","low":1.50,"previous":{"metric":"EPS","low":null}}]}""";
            var value = JsonSerializer.Deserialize<{{{type}}}>(json, options)!;
            if (value.Symbol != "ABC" || value.Guidance[0].Low != 1.5m || value.Guidance[0].Previous.Value!.Low != null)
                throw new System.Exception("Incorrect generated model");
            string output = JsonSerializer.Serialize(value, options);
            if (!JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement, JsonDocument.Parse(output).RootElement))
                throw new System.Exception(output);
            try { JsonSerializer.Deserialize<{{{type}}}>("""{"guidance":[]}""", options); }
            catch (JsonException) { return; }
            throw new System.Exception("Required reference sibling was ignored");
            """", cancellationToken);
    }

    [Test]
    public async ValueTask Draft2020_matches_referenced_constraints_prefixes_and_dependencies(CancellationToken cancellationToken)
    {
        var result = _generator.Generate("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema#","$id":"https://example.org/test",
             "title":"Choice","$defs":{"Label":{"type":"string","$anchor":"label"}},
             "oneOf":[
                {"$ref":"#label","pattern":"^A"},
                {"$ref":"#label","pattern":"^B"},
                {"type":"array","prefixItems":[{"$ref":"#label"},{"type":"integer"}],"minItems":2,"unevaluatedItems":false},
                {"type":"array","prefixItems":[{"type":"integer"}],"items":{"type":"string"},
                 "contains":{"type":"string"},"minContains":1,"maxContains":1},
                {"type":"object","dependentRequired":{"a":["b"]},"dependentSchemas":{"b":{"required":["c"]}},"required":["a"]},
                {"type":"object","properties":{"d":{"type":"integer"}},"required":["d"],"unevaluatedProperties":false}]}
            """, new() { Namespace = "Example" }, cancellationToken);
        await CompileAndRun(result, """"
            using System.Text.Json;
            using Example.Models;
            var options = Example.SchemaJsonContext.Default.Options;
            Choice Read(string json) => JsonSerializer.Deserialize<Choice>(json, options)!;
            var tuple = Read("""["item",2]""").AsVariant3();
            if (tuple[0].AsVariant1() != "item" || tuple[1].AsVariant2() != 2 || Read("\"A\"").Variant != 1 ||
                Read("\"B\"").Variant != 2 || Read("""[1,"x"]""").Variant != 4 || Read("""{"a":1,"b":2,"c":3}""").Variant != 5 ||
                Read("""{"d":4}""").AsVariant6().D != 4)
                throw new System.Exception("Incorrect union branch");
            foreach (string json in new[] { "\"C\"", """["item",2,3]""", """[1,"x","y"]""", "[1]", """{"a":1}""",
                """{"a":1,"b":2}""", """{"d":4,"extra":1}""" })
            {
                try { Read(json); }
                catch (JsonException) { continue; }
                throw new System.Exception("Invalid variant accepted: " + json);
            }
            """", cancellationToken);
    }

    [Test]
    public void Draft2020_scopes_anchors_to_resources_and_keeps_legacy_reference_semantics()
    {
        const string bundle = """
            {"$schema":"https://json-schema.org/draft/2020-12/schema","$id":"https://example.org/main",
             "$defs":{"Alias":{"$ref":"other#value"},"Local":{"$ref":"#value"},"Name":{"$anchor":"value","type":"string"}}}
            """;
        var result = _generator.Generate(bundle, new()
        {
            ExternalSchemas = new Dictionary<string, string>
            {
                ["https://example.org/other"] = """
                    {"$schema":"https://json-schema.org/draft/2020-12/schema","$defs":{"Number":{"$anchor":"value","type":"integer"}}}
                    """
            }
        });
        Check(result.NamedTypes["#/$defs/Alias"] == "long" && result.NamedTypes["#/$defs/Local"] == "string", "Wrong resource");
        Expect<ArgumentException>(() => _generator.Generate("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema","$anchor":"a","$defs":{"B":{"$anchor":"a"}}}
            """));
        Expect<ArgumentException>(() => _generator.Generate("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"array","items":[{"type":"integer"}]}
            """));
        var legacy = _generator.Generate("""
            {"$schema":"http://json-schema.org/draft-07/schema#","$ref":"#/definitions/Name",
             "definitions":{"Name":{"type":"string"}},"properties":{"ignored":{"type":"integer"}}}
            """);
        Check(legacy.RootType == "string", "Draft 7 reference siblings changed");
    }

    [Test]
    public void Draft2020_preserves_typed_collections_and_rejects_ambiguous_dynamic_bindings()
    {
        var result = _generator.Generate("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema","$defs":{
              "Map":{"type":"object","unevaluatedProperties":{"type":"number"}},
              "Pair":{"type":"array","prefixItems":[{"type":"integer"},{"type":"integer"}],"items":false}}}
            """);
        Check(result.NamedTypes["#/$defs/Map"].EndsWith("Dictionary<string, decimal>", StringComparison.Ordinal), "Untyped dictionary");
        Check(result.NamedTypes["#/$defs/Pair"].EndsWith("List<long>", StringComparison.Ordinal), "Untyped pair");
        Expect<NotSupportedException>(() => _generator.Generate("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema","$dynamicAnchor":"node","$ref":"tree",
             "$defs":{"Tree":{"$id":"tree","$dynamicAnchor":"node","type":"object",
              "properties":{"child":{"$dynamicRef":"#node"}}}}}
            """));
    }

    [Test]
    public void References_dialects_and_diagnostics()
    {
        var result = _generator.Generate("""{"$ref":"https://example.com/types.json#/$defs/Value"}""", new()
        {
            ExternalSchemas = new Dictionary<string, string> { ["https://example.com/types.json"] = """{"$defs":{"Value":{"type":"object","properties":{"id":{"type":"integer"}}}}}""" }
        });
        Check(result.RootType.EndsWith(".Value", StringComparison.Ordinal), result.RootType);
        Expect<NotSupportedException>(() => _generator.Generate("""{"$schema":"https://example.com/unknown","type":"object"}"""));
        Expect<NotSupportedException>(() => _generator.Generate("""{"$ref":"https://example.com/missing"}"""));
        Expect<NotSupportedException>(() => _generator.Generate("""{"type":"array","items":[{"type":"string"}]}"""));
        var fallback = _generator.Generate("""{"type":"array","items":[{"type":"string"}]}""", new() { FailOnUntypedSchemas = false });
        Check(fallback.Diagnostics.Count == 1, "Expected tuple diagnostic");
        Expect<OperationCanceledException>(() => _generator.Generate("{}", cancellationToken: new CancellationToken(true)));
    }

    [Test]
    public async ValueTask Files_require_explicit_overwrite(CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Path.GetTempPath(), "schema-test-" + Guid.NewGuid().ToString("N"));
        await Resolve<IFileUtil>(true).CreateDirectory(directory, cancellationToken: cancellationToken);
        try
        {
            string input = Path.Combine(directory, "schema.json");
            string output = Path.Combine(directory, "output");
            await Resolve<IFileUtil>(true).Write(input, "{\"type\":\"object\"}", cancellationToken: cancellationToken);
            var first = await _generator.GenerateFile(input, output, cancellationToken: cancellationToken);
            string path = Path.Combine(output, first.Files.Keys.First());
            await Resolve<IFileUtil>(true).Write(path, "sentinel", cancellationToken: cancellationToken);
            try { await _generator.GenerateFile(input, output, cancellationToken: cancellationToken); throw new Exception("Overwrite accepted"); }
            catch (IOException) { }
            Check(await Resolve<IFileUtil>(true).Read(path, cancellationToken: cancellationToken) == "sentinel", "Existing output changed");
            await _generator.GenerateFile(input, output, new() { Overwrite = true }, cancellationToken: cancellationToken);
            Check(await Resolve<IFileUtil>(true).Read(path, cancellationToken: cancellationToken) != "sentinel", "Explicit overwrite failed");
        }
        finally { await Resolve<IDirectoryUtil>(true).Delete(directory); }
    }

    private async Task CompileAndRun(JsonSchemaToCSharpResult result, string program, CancellationToken cancellationToken = default)
    {
        string directory = Path.Combine(Path.GetTempPath(), "schema-consumer-" + Guid.NewGuid().ToString("N"));
        await Resolve<IDirectoryUtil>(true).Create(directory, cancellationToken: cancellationToken);
        try
        {
            foreach ((string relative, string source) in result.Files)
            {
                string path = Path.Combine(directory, relative);
                await Resolve<IDirectoryUtil>(true).Create(Path.GetDirectoryName(path)!, cancellationToken: cancellationToken);
                await Resolve<IFileUtil>(true).Write(path, source, cancellationToken: cancellationToken);
            }
            await Resolve<IFileUtil>(true).Write(Path.Combine(directory, "Program.cs"), program, cancellationToken: cancellationToken);
            await Resolve<IFileUtil>(true).Write(Path.Combine(directory, "Consumer.csproj"), """"
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>
                <Nullable>enable</Nullable><JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
                </PropertyGroup></Project>
                """", cancellationToken: cancellationToken);
            using var process = Process.Start(new ProcessStartInfo("dotnet", "run --project Consumer.csproj --verbosity quiet")
            { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken: cancellationToken);
            Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken: cancellationToken);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { process.Kill(true); await process.WaitForExitAsync(); throw; }
            Check(process.ExitCode == 0, await stdout + await stderr);
        }
        finally { await Resolve<IDirectoryUtil>(true).Delete(directory); }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
}

