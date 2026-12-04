using System.Text.Json;
using CatHerder.Agents.CodeMode.Djs;
using CatHerder.Agents.CodeMode.MicrosoftAI;
using Microsoft.Extensions.AI;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class CodeModeFunctionTests
{
    private static AIFunction DoubleTool()
        => AIFunctionFactory.Create((int value) => value * 2, "double_value", "Double an integer.");

    [Fact]
    public async Task MicrosoftAiFunctionRunsRealNestedAIFunction()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var tool = DoubleTool();
        AIFunctionArguments? outerSeen = null;
        var dispatches = 0;
        AIFunction function = new CodeModeFunction(runtime, [new(tool)],
            async (nested, args, outer, ct) =>
            {
                outerSeen = outer;
                Assert.Same(tool, nested);
                Assert.Equal("session-1", args.Context!["session"]);
                Interlocked.Increment(ref dispatches);
                return await nested.InvokeAsync(args, ct);
            });
        var arguments = new AIFunctionArguments
        {
            ["code"] = "const r = await tools.double_value({value:21}); text(r);",
            Context = new Dictionary<object, object?> { ["session"] = "session-1" }
        };
        var output = Assert.IsType<string>(await function.InvokeAsync(arguments, TestContext.Current.CancellationToken));
        Assert.Equal("codemode", function.Name);
        Assert.Contains("double_value", function.Description);
        Assert.Contains("Script completed", output);
        Assert.Contains("42", output);
        Assert.Equal(1, dispatches);
        Assert.Same(arguments, outerSeen);
    }

    [Fact]
    public async Task DispatcherCanDenyKnownTool()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var function = new CodeModeFunction(runtime, [new(DoubleTool())],
            (_, _, _, _) => throw new DjsHostException("Approval required."));
        var output = Assert.IsType<string>(await function.InvokeAsync(new()
        {
            ["code"] = JsonSerializer.SerializeToElement("try { await tools.double_value({value:21}); } catch (e) { text(e.message); }")
        }, TestContext.Current.CancellationToken));
        Assert.Contains("Approval required.", output);
        Assert.DoesNotContain("42", output);
    }

    [Fact]
    public async Task SessionStateIsExplicitAndSeparate()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var one = new CodeModeFunction(runtime, [], CodeModeFunction.InvokeDirectAsync, session: new());
        var two = new CodeModeFunction(runtime, [], CodeModeFunction.InvokeDirectAsync, session: new());
        var ct = TestContext.Current.CancellationToken;
        await one.InvokeAsync(new() { ["code"] = "store('secret', 'first-session');" }, ct);
        var same = Assert.IsType<string>(await one.InvokeAsync(new() { ["code"] = "return load('secret');" }, ct));
        var other = Assert.IsType<string>(await two.InvokeAsync(new() { ["code"] = "return typeof load('secret');" }, ct));
        Assert.Contains("first-session", same);
        Assert.Contains("undefined", other);
        Assert.DoesNotContain("first-session", other);
    }

    [Fact]
    public void ExposureModesPreserveDirectTools()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var direct = DoubleTool();
        var deferred = AIFunctionFactory.Create(() => 1, "hidden", "Deferred tool");
        CodeModeFunctionTool[] tools = [new(direct), new(deferred, Exposure: CodeModeExposure.Deferred)];
        Assert.Same(direct, Assert.Single(CodeModeFunction.CreateLoadout(runtime, tools,
            CodeModeFunction.InvokeDirectAsync, CodeModeMode.Off)));
        var on = CodeModeFunction.CreateLoadout(runtime, tools, CodeModeFunction.InvokeDirectAsync, CodeModeMode.On);
        Assert.Equal(2, on.Count);
        Assert.Same(direct, on[0]);
        var only = Assert.IsType<CodeModeFunction>(Assert.Single(CodeModeFunction.CreateLoadout(runtime, tools,
            CodeModeFunction.InvokeDirectAsync, CodeModeMode.Only)));
        Assert.Contains("double_value", only.Description);
        Assert.DoesNotContain("Deferred tool", only.Description);
    }

    [Fact]
    public async Task OnModeNamesDeclaredToolsWithoutRepeatingTheirDeclarations()
    {
        using var runtime = new DjsRuntime(DjsRuntimeTests.WasmPath());
        var direct = DoubleTool();
        var scriptOnly = AIFunctionFactory.Create(() => 7, "seven", "Return seven.");
        CodeModeFunctionTool[] tools = [new(direct), new(scriptOnly, Exposure: CodeModeExposure.CodeMode)];

        var on = CodeModeFunction.CreateLoadout(runtime, tools, CodeModeFunction.InvokeDirectAsync, CodeModeMode.On);
        var codemode = Assert.IsType<CodeModeFunction>(on[^1]);
        Assert.Contains("Declared tools that scripts can also call, with the same arguments: `double_value`.", codemode.Description);
        Assert.DoesNotContain("Double an integer.", codemode.Description);
        Assert.Contains("### `seven`", codemode.Description);
        Assert.DoesNotContain("searchTools", codemode.Description);
        var output = Assert.IsType<string>(await codemode.InvokeAsync(new()
        {
            ["code"] = "return (await tools.double_value({value:21})) + (await tools.seven({}));"
        }, TestContext.Current.CancellationToken));
        Assert.Contains("49", output);

        var only = Assert.IsType<CodeModeFunction>(Assert.Single(CodeModeFunction.CreateLoadout(runtime, tools,
            CodeModeFunction.InvokeDirectAsync, CodeModeMode.Only)));
        Assert.Contains("### `double_value`\nDouble an integer.", only.Description);
        Assert.DoesNotContain("Declared tools", only.Description);
    }
}
