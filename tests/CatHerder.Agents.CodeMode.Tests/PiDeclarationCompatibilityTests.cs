using System.Text.Json;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

// Expected values adapted from Pi packages/codemode/test/declarations.test.ts at 9f9eb42.
// Copyright (c) 2026 Earendil Inc. MIT; see THIRD-PARTY-NOTICES.md.
public sealed class PiDeclarationCompatibilityTests
{
    [Theory]
    [InlineData("""{"type":"string"}""", "string")]
    [InlineData("""{"type":"integer"}""", "number")]
    [InlineData("""{"type":["string","null"]}""", "string | null")]
    [InlineData("""{"enum":["a",1,null]}""", "\"a\" | 1 | null")]
    [InlineData("""{"anyOf":[{"type":"string"},{}]}""", "unknown")]
    [InlineData("""{"allOf":[{"anyOf":[{"type":"string"},{"type":"number"}]},{"const":1}]}""", "(string | number) & 1")]
    [InlineData("""{"type":"object"}""", "{ [key: string]: unknown; }")]
    [InlineData("""{"type":"object","properties":{},"additionalProperties":false}""", "{}")]
    [InlineData("""{"type":"object","properties":{"city":{"type":"string"},"max-lines":{"type":"number"}},"required":["city"],"additionalProperties":false}""",
        "{ city: string; \"max-lines\"?: number; }")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"number"}}""", "{ [key: string]: number; }")]
    [InlineData("""{"type":"array","prefixItems":[{"type":"string"},{"type":"number"}]}""", "[string, number]")]
    [InlineData("""{"$ref":"#/$defs/a~1b","$defs":{"a/b":{"type":"string"}}}""", "string")]
    [InlineData("""{"$ref":"#"}""", "unknown")]
    [InlineData("false", "never")]
    [InlineData("true", "unknown")]
    [InlineData("""{"type":"object","properties":{"weather":{"type":"array","description":"look up weather for a given list of locations","items":{"type":"object","properties":{"location":{"type":"string"}},"required":["location"]}}},"required":["weather"]}""",
        "{\n  // look up weather for a given list of locations\n  weather: Array<{ location: string; }>;\n}")]
    [InlineData("""{"type":"object","properties":{"n":{"type":"integer","minimum":1,"maximum":100,"default":20}}}""",
        "{\n  // @integer @minimum 1 @maximum 100 @default 20\n  n?: number;\n}")]
    public void SchemaMatchesReference(string json, string expected)
        => Assert.Equal(expected, SchemaDeclaration.Render(JsonSerializer.Deserialize<JsonElement>(json)));

    [Fact]
    public void SampleMatchesReference()
    {
        var tool = new CodeModeTool("foo", "bar", JsonSerializer.Deserialize<JsonElement>("""{"type":"string"}"""));
        Assert.Equal("bar\n\ncodemode tool declaration:\n```ts\ndeclare const tools: { foo(args: string): Promise<unknown>; };\n```",
            SchemaDeclaration.Sample(tool, "foo"));
    }

    [Fact]
    public void BudgetDropsTagsBeforeType()
    {
        var schema = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"n":{"type":"integer","minimum":1,"maximum":100,"default":20}}}""");
        Assert.Equal("{ n?: number; }", SchemaDeclaration.Render(schema, 20));
        Assert.Equal("unknown", SchemaDeclaration.Render(schema, 8));
    }
}
