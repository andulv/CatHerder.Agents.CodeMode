using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Wasmtime;

namespace CatHerder.Agents.CodeMode.Djs;

public delegate ValueTask<JsonElement> DjsHostCall(string name, JsonElement arguments, CancellationToken cancellationToken);

internal readonly record struct DjsControlResult(JsonElement Value, bool Complete = false);
internal delegate DjsControlResult DjsControlCall(string name, JsonElement arguments);

/// <summary>
/// Compiles a trusted djs module once. Each execution gets a fresh Wasmtime store and VM.
/// Dispose only after all executions have finished. Host calls must enforce authorization.
/// </summary>
public sealed class DjsRuntime : IDisposable
{
    private readonly Engine _engine;
    private readonly Module _module;
    private readonly byte[] _baseImage;
    private bool _disposed;

    public DjsRuntime(string wasmPath)
    {
        var bytes = File.ReadAllBytes(wasmPath);
        _baseImage = DjsAbi.ReadCustomSection(bytes, "djs_base");
        using var config = new Config().WithFuelConsumption(true);
        _engine = new Engine(config);
        try { _module = Module.FromBytes(_engine, "djs", bytes); }
        catch { _engine.Dispose(); throw; }
    }

    /// <summary>
    /// Runs an async JavaScript body. callHost(name, args) is a JSON-compatible async capability.
    /// JavaScript undefined as a top-level result becomes JSON null.
    /// </summary>
    public Task<JsonElement> ExecuteAsync(string code, DjsHostCall? host = null,
        DjsOptions? options = null, CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(code, host, null, options, cancellationToken);

    internal async Task<JsonElement> ExecuteCoreAsync(string code, DjsHostCall? host,
        DjsControlCall? control, DjsOptions? options, CancellationToken cancellationToken,
        string? initialData = null)
    {
        using var operation = CodeModeDiagnostics.Begin(CodeModeDiagnostics.Kind.Runtime);
        try
        {
            var value = await ExecuteMeasuredAsync(code, host, control, options, cancellationToken, initialData, operation)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            operation.Success();
            return value;
        }
        catch (DjsException) when (cancellationToken.IsCancellationRequested)
        {
            operation.Fail("cancelled");
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (DjsException e) { operation.Fail(CodeModeDiagnostics.Outcome(e.Kind)); throw; }
        catch (OperationCanceledException) { operation.Fail("cancelled"); throw; }
    }

    private async Task<JsonElement> ExecuteMeasuredAsync(string code, DjsHostCall? host,
        DjsControlCall? control, DjsOptions? options, CancellationToken cancellationToken,
        string? initialData, CodeModeDiagnostics.Operation operation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(code);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        options.Validate();
        if (Encoding.UTF8.GetByteCount(code) > options.MaxSourceBytes)
            throw new DjsException(DjsErrorKind.Limit, "Script exceeds the source limit.");

        // Forward caller/deadline cancellation through a guarded callback. A throwing
        // tool callback must not escape into the caller's Cancel() or a timer thread.
        using var deadline = new CancellationTokenSource();
        using var timer = new CancellationTokenSource();
        using var callerRegistration = cancellationToken.UnsafeRegister(
            static state => RequestCancellation((CancellationTokenSource)state!), deadline);
        using var timerRegistration = timer.Token.UnsafeRegister(
            static state => RequestCancellation((CancellationTokenSource)state!), deadline);
        timer.CancelAfter(options.Timeout);
        var token = deadline.Token;
        var pending = new Dictionary<int, Task<string>>();
        var issued = 0;
        var peak = 0;
        long fuelUsed = 0;
        double vmSeconds = 0, waitSeconds = 0;
        operation.Tag("codemode.runtime.heap.limit", options.HeapBytes);
        operation.Tag("codemode.runtime.wasm.memory.limit", options.WasmMemoryBytes);
        operation.Tag("codemode.runtime.fuel.limit", options.Fuel);
        try
        {
            token.ThrowIfCancellationRequested();
            using var store = new Store(_engine);
            store.SetLimits(memorySize: options.WasmMemoryBytes);
            store.Fuel = options.WasmFuel;
            using var linker = new Linker(_engine);
            linker.Define("env", "djs_interrupt", Function.FromCallback(store,
                () => token.IsCancellationRequested ? 1 : 0));
            var instance = linker.Instantiate(store, _module);
            var memory = instance.GetMemory("memory") ??
                throw new DjsException(DjsErrorKind.Sandbox, "Missing djs memory.");
            var abi = new DjsAbi(instance.GetFunction("djs") ??
                throw new DjsException(DjsErrorKind.Sandbox, "Missing djs export."), memory, options.MaxMessageChars);
            try
            {
                if (abi.Op(DjsOp.AbiVersion) != DjsAbi.Version)
                    throw new DjsException(DjsErrorKind.Sandbox, "Unsupported djs ABI version.");
                abi.Write(abi.Op(DjsOp.BaseCodedPointer, _baseImage.Length), _baseImage);
                var vm = abi.Op(DjsOp.NewVm, options.HeapBytes, 1); // frozen builtins
                if (vm <= 0) throw new DjsException(DjsErrorKind.Sandbox, abi.ErrorText());
                abi.CheckLayout(vm);

                token.ThrowIfCancellationRequested();
                Start(abi, vm, code, initialData);
                var fuel = options.Fuel;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (fuel <= 0) throw new DjsException(DjsErrorKind.Fuel, "Script fuel exhausted.");
                    abi.Op(DjsOp.SetNow, vm, t: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    var runStart = Stopwatch.GetTimestamp();
                    int status;
                    try { status = abi.Op(DjsOp.Run, vm, Math.Min(fuel, 100_000), t: fuel); }
                    finally { vmSeconds += Stopwatch.GetElapsedTime(runStart).TotalSeconds; }
                    token.ThrowIfCancellationRequested();
                    var consumed = unchecked((uint)abi.Op(DjsOp.FuelUsed, vm));
                    fuelUsed += consumed;
                    fuel = (int)Math.Max(0L, fuel - (long)consumed);

                    // Read all arguments before resuming the VM (GC can move them).
                    var count = abi.Op(DjsOp.NewHostCalls, vm);
                    // No call-count or concurrency limit: fuel and the deadline bound a script,
                    // and the host's dispatcher owns tool policy. issued/peak stay as diagnostics.
                    if (count < 0)
                        throw new DjsException(DjsErrorKind.Sandbox, "Invalid host call list.");
                    var ids = abi.Out(checked(count * 4));
                    if (ids.Length != count * 4)
                        throw new DjsException(DjsErrorKind.Sandbox, "Invalid host call list.");
                    for (var i = 0; i < count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var id = DjsAbi.Word(ids, i * 4);
                        var request = ReadRequest(abi, vm, id);
                        issued++;
                        pending.Add(id, DispatchAsync(request, host, options, token));
                        peak = Math.Max(peak, pending.Count);
                    }

                    if (status == 3) // A synchronous control call parks the guest.
                    {
                        var (id, request) = ReadControlRequest(abi, vm);
                        try
                        {
                            using var doc = JsonDocument.Parse(request);
                            var (name, args) = ParseRequest(doc.RootElement);
                            if (control is null) throw new DjsHostException("Control capability unavailable.");
                            token.ThrowIfCancellationRequested();
                            var result = control(name, args);
                            token.ThrowIfCancellationRequested();
                            if (result.Complete)
                            {
                                abi.Op(DjsOp.Abort, vm);
                                return result.Value;
                            }
                            Settle(abi, vm, id, Success(result.Value));
                        }
                        catch (DjsHostException e)
                        {
                            token.ThrowIfCancellationRequested();
                            Settle(abi, vm, id, Failure(e));
                        }
                        continue;
                    }
                    if (status is 0 or 1)
                    {
                        var value = ReadResult(abi, vm, status == 1);
                        token.ThrowIfCancellationRequested();
                        return value;
                    }
                    if (status == 8) throw new DjsException(DjsErrorKind.Fuel, "Script fuel exhausted.");
                    if (status == 9)
                    {
                        token.ThrowIfCancellationRequested();
                        throw new DjsException(DjsErrorKind.Sandbox, "Guest interrupted.");
                    }
                    if (status is not (2 or 4))
                        throw new DjsException(DjsErrorKind.Sandbox, $"Unexpected djs status {status}.");
                    // djs IDLE can mean the entry promise has settled while unused
                    // async host calls remain open. Follow the upstream vm_outcome
                    // protocol before waiting for those calls.
                    if (status == 4 && TryReadSettledOutcome(abi, vm, out var settled))
                    {
                        token.ThrowIfCancellationRequested();
                        abi.Op(DjsOp.Abort, vm);
                        return settled;
                    }
                    if (status == 4 && pending.Count == 0)
                        throw new DjsException(DjsErrorKind.Script, "Script is waiting on a promise that cannot settle.");
                    if (status == 4 && !pending.Values.Any(task => task.IsCompleted))
                    {
                        var waitStart = Stopwatch.GetTimestamp();
                        try { await Task.WhenAny(pending.Values).WaitAsync(token).ConfigureAwait(false); }
                        finally { waitSeconds += Stopwatch.GetElapsedTime(waitStart).TotalSeconds; }
                    }

                    foreach (var (id, task) in pending.ToArray())
                    {
                        if (!task.IsCompleted) continue;
                        var response = await task.ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        Settle(abi, vm, id, response);
                        pending.Remove(id);
                    }
                }
            }
            finally
            {
                // Linear memory size is not RSS or live JavaScript heap usage.
                var bytes = memory.GetLength();
                CodeModeDiagnostics.WasmMemoryBytes.Record(bytes);
                operation.Tag("codemode.runtime.wasm.memory.size", bytes);
            }
        }
        catch (DjsException) when (token.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new DjsException(DjsErrorKind.Timeout, "Script deadline exceeded.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && token.IsCancellationRequested)
        {
            throw new DjsException(DjsErrorKind.Timeout, "Script deadline exceeded.");
        }
        catch (WasmtimeException e)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (token.IsCancellationRequested)
                throw new DjsException(DjsErrorKind.Timeout, "Script deadline exceeded.", e);
            throw new DjsException(DjsErrorKind.Sandbox, "WASM execution failed.", e);
        }
        finally
        {
            // Snapshot incomplete bridge calls before requesting cancellation.
            var outstanding = pending.Values.Count(task => !task.IsCompleted);
            CodeModeDiagnostics.HostCallsIssued.Record(issued);
            CodeModeDiagnostics.PeakPending.Record(peak);
            CodeModeDiagnostics.OutstandingAtEnd.Record(outstanding);
            CodeModeDiagnostics.FuelUsed.Record(fuelUsed);
            CodeModeDiagnostics.VmRunDuration.Record(vmSeconds);
            CodeModeDiagnostics.HostWaitDuration.Record(waitSeconds);
            operation.Tag("codemode.runtime.host.calls", issued);
            operation.Tag("codemode.runtime.host.pending.peak", peak);
            operation.Tag("codemode.runtime.host.outstanding_at_end", outstanding);
            operation.Tag("codemode.runtime.fuel.used", fuelUsed);
            operation.Tag("codemode.runtime.vm.run.seconds", vmSeconds);
            operation.Tag("codemode.runtime.host.wait.seconds", waitSeconds);
            // A tool that ignores cancellation may continue; the host owns its lifetime.
            RequestCancellation(deadline);
        }
    }

    private static void RequestCancellation(CancellationTokenSource source)
    {
        try { source.Cancel(throwOnFirstException: false); }
        catch (AggregateException)
        {
            // All callbacks have been attempted. Keep the original guest outcome.
            // Do not attach exception contents to telemetry or the model result.
            CodeModeDiagnostics.CancellationCallbackFailures.Add(1);
        }
    }

    private static void Start(DjsAbi abi, int vm, string code, string? initialData)
    {
        var name = Encoding.UTF8.GetBytes("codemode.js");
        var parameters = Encoding.UTF8.GetBytes("__bridge\n__signal\n__data");
        var script = Encoding.UTF8.GetBytes("""
            const stringify = JSON.stringify;
            const parse = JSON.parse;
            const callHost = async (name, args) => {
                const reply = parse(await __bridge(stringify([name, args])));
                if (!reply.ok) throw new Error(reply.error);
                return reply.value;
            };
            const signalHost = (name, args) => {
                const reply = parse(__signal(stringify([name, args])));
                if (!reply.ok) throw new Error(reply.error);
                return reply.value;
            };
            const value = await (async () => {
            """ + "\n" + code + "\n" + """
            })();
            return stringify(value) ?? "null";
            """);
        abi.Stage([.. name, .. parameters, .. script]);
        var fn = abi.Op(DjsOp.Compile, vm, 1, name.Length, parameters.Length, script.Length);
        if (fn <= 0) throw new DjsException(DjsErrorKind.Script, abi.ErrorText());
        var functionName = Encoding.UTF8.GetBytes("__bridge");
        abi.Stage(functionName);
        var host = abi.Op(DjsOp.NewAsyncHostFunction, vm, 1, functionName.Length);
        if (host <= 0) throw new DjsException(DjsErrorKind.Sandbox, "Cannot create host capability.");
        var signalName = Encoding.UTF8.GetBytes("__signal");
        abi.Stage(signalName);
        var signal = abi.Op(DjsOp.NewSyncHostFunction, vm, 2, signalName.Length);
        if (signal <= 0) throw new DjsException(DjsErrorKind.Sandbox, "Cannot create control capability.");
        var data = initialData is null ? 0 : abi.DecodeString(vm, initialData);
        Span<byte> arguments = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(arguments, host);
        BinaryPrimitives.WriteInt32LittleEndian(arguments[4..], signal);
        BinaryPrimitives.WriteInt32LittleEndian(arguments[8..], data);
        abi.Stage(arguments);
        if (abi.Op(DjsOp.Call, vm, fn, 0, 3) != 0)
            throw new DjsException(DjsErrorKind.Sandbox, "Cannot start script.");
    }

    private static string ReadRequest(DjsAbi abi, int vm, int id)
    {
        if (abi.Op(DjsOp.HostCallInfo, vm, id) != 1)
            throw new DjsException(DjsErrorKind.Script, "Host bridge requires one JSON argument.");
        var bytes = abi.Out(24);
        if (bytes.Length != 24 || DjsAbi.Word(bytes, 0) != id || DjsAbi.Word(bytes, 4) != 1)
            throw new DjsException(DjsErrorKind.Sandbox, "Invalid host call record.");
        return abi.ReadString(vm, DjsAbi.Word(bytes, 16), unchecked((uint)DjsAbi.Word(bytes, 20)));
    }

    private static (int Id, string Request) ReadControlRequest(DjsAbi abi, int vm)
    {
        if (abi.Op(DjsOp.HostCall, vm) != 1)
            throw new DjsException(DjsErrorKind.Script, "Control bridge requires one JSON argument.");
        var bytes = abi.Out(24);
        if (bytes.Length != 24 || DjsAbi.Word(bytes, 4) != 2)
            throw new DjsException(DjsErrorKind.Sandbox, "Invalid control call record.");
        return (DjsAbi.Word(bytes, 0),
            abi.ReadString(vm, DjsAbi.Word(bytes, 16), unchecked((uint)DjsAbi.Word(bytes, 20))));
    }

    private static (string Name, JsonElement Arguments) ParseRequest(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 2 ||
            root[0].ValueKind != JsonValueKind.String)
            throw new DjsHostException("Invalid host request.");
        return (root[0].GetString()!, root[1].Clone());
    }

    private static string Success(JsonElement result) => JsonSerializer.Serialize(new
    {
        ok = true, value = result.ValueKind == JsonValueKind.Undefined
            ? JsonSerializer.SerializeToElement<object?>(null) : result
    });

    private static string Failure(Exception e)
    {
        var message = e is DjsHostException ? e.Message : "Host operation failed.";
        if (message.Length > 512) message = message[..512];
        return JsonSerializer.Serialize(new { ok = false, error = message });
    }

    private static void Settle(DjsAbi abi, int vm, int id, string response)
    {
        var value = abi.DecodeString(vm, response);
        try
        {
            if (abi.Op(DjsOp.Resolve, vm, id, 1, value) != 0)
                throw new DjsException(DjsErrorKind.Sandbox, "Cannot settle host call.");
        }
        finally { abi.Op(DjsOp.FreeHandle, vm, value); }
    }

    private static async Task<string> DispatchAsync(string request, DjsHostCall? host,
        DjsOptions options, CancellationToken token)
    {
        using var operation = CodeModeDiagnostics.Begin(CodeModeDiagnostics.Kind.Host);
        CodeModeDiagnostics.HostRequestChars.Record(request.Length);
        operation.Tag("codemode.host.request.size", request.Length);
        try
        {
            using var doc = JsonDocument.Parse(request);
            var (name, arguments) = ParseRequest(doc.RootElement);
            operation.Tag("codemode.host.kind", name is "tool" or "searchTools" or "describeTool" or "describeNamespace" ? name : "other");
            if (host is null) throw new DjsHostException("Host capability unavailable.");
            token.ThrowIfCancellationRequested();
            var result = await host(name, arguments, token).ConfigureAwait(false);
            var response = Success(result);
            if (response.Length > options.MaxMessageChars)
                throw new DjsHostException("Host result exceeds the character limit.");
            CodeModeDiagnostics.HostResponseChars.Record(response.Length);
            operation.Tag("codemode.host.response.size", response.Length);
            operation.Success();
            return response;
        }
        catch (Exception e)
        {
            operation.Fail(e is OperationCanceledException ? "cancelled" : "error");
            // Do not send internal exceptions, paths or credentials to the guest.
            var response = Failure(e);
            CodeModeDiagnostics.HostResponseChars.Record(response.Length);
            operation.Tag("codemode.host.response.size", response.Length);
            return response;
        }
    }

    // vm_outcome returns a fresh handle to the entry promise at an idle point
    // (ABI 18, opcode 43). Free both the promise and any settled result handle.
    private static bool TryReadSettledOutcome(DjsAbi abi, int vm, out JsonElement value)
    {
        value = default;
        var promise = abi.Op(DjsOp.Outcome, vm);
        if (promise <= 0) return false;
        int state, settled;
        try
        {
            state = abi.Op(DjsOp.PromiseState, vm, promise);
            if (state < 2) return false;
            settled = DjsAbi.Word(abi.Out(4), 0);
        }
        finally { abi.Op(DjsOp.FreeHandle, vm, promise); }
        if (settled <= 0) throw new DjsException(DjsErrorKind.Sandbox, "Missing settled script result.");
        try
        {
            if (state == 3)
            {
                abi.Op(DjsOp.Display, vm, settled);
                throw new DjsException(DjsErrorKind.Script, abi.ErrorText());
            }
            using var doc = JsonDocument.Parse(abi.ReadHandleString(vm, settled));
            value = doc.RootElement.Clone();
            return true;
        }
        finally { abi.Op(DjsOp.FreeHandle, vm, settled); }
    }

    private static JsonElement ReadResult(DjsAbi abi, int vm, bool threw)
    {
        var handle = abi.Op(DjsOp.Result, vm);
        if (handle <= 0) throw new DjsException(DjsErrorKind.Sandbox, "Missing script result.");
        try
        {
            var state = abi.Op(DjsOp.PromiseState, vm, handle);
            if (state == 1) throw new DjsException(DjsErrorKind.Script, "Result promise cannot settle.");
            if (state is 2 or 3)
            {
                var settled = DjsAbi.Word(abi.Out(4), 0);
                abi.Op(DjsOp.FreeHandle, vm, handle);
                handle = settled;
                threw = state == 3;
            }
            if (threw)
            {
                abi.Op(DjsOp.Display, vm, handle);
                throw new DjsException(DjsErrorKind.Script, abi.ErrorText());
            }
            using var doc = JsonDocument.Parse(abi.ReadHandleString(vm, handle));
            return doc.RootElement.Clone();
        }
        finally { abi.Op(DjsOp.FreeHandle, vm, handle); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _module.Dispose();
        _engine.Dispose();
    }
}
