using System.Buffers.Binary;
using System.Text;
using Wasmtime;
using Xunit;

namespace CatHerder.Agents.CodeMode.Tests;

public sealed class DjsProofOfConceptTests
{
    [Fact]
    public void WasmtimeExecutesWasm()
    {
        using var engine = new Engine();
        using var module = Module.FromText(engine, "smoke",
            """(module (func (export "answer") (result i32) i32.const 42))""");
        using var store = new Store(engine);
        using var linker = new Linker(engine);
        var instance = linker.Instantiate(store, module);

        Assert.Equal(42, instance.GetFunction<int>("answer")!());
    }

    [Fact]
    public void DjsExecutesJavaScript()
    {
        using var vm = new DjsProbe();
        vm.Start("return [1, 2, 3].map(x => x * 7).reduce((a, b) => a + b, 0);");

        Assert.Equal(0, vm.Run());
        Assert.Equal("42", vm.Result());
    }

    [Fact]
    public async Task DjsAwaitsAsyncHostFunctionWithStructuredData()
    {
        using var vm = new DjsProbe();
        vm.BindAsync("lookup", 1);
        vm.Start("const value = JSON.parse(await lookup(21)); return JSON.stringify({answer: value.n * 2, name: value.name});");

        Assert.Equal(4, vm.Run()); // IDLE: waiting for host.
        var id = Assert.Single(vm.NewCalls());
        Assert.Equal((1, 21), vm.ReadIntegerCall(id));

        // Real asynchronous C# operation, with the guest suspended.
        await Task.Delay(10, TestContext.Current.CancellationToken);
        vm.ResolveString(id, """{"n":21,"name":"Bergen"}""");

        Assert.Equal(0, vm.Run());
        Assert.Equal("""{"answer":42,"name":"Bergen"}""", vm.Result());
    }

    [Fact]
    public async Task DjsSupportsMultipleOutstandingHostCalls()
    {
        using var vm = new DjsProbe();
        vm.BindAsync("lookup", 1);
        vm.Start("const values = await Promise.all([lookup(20), lookup(22)]); return values[0] * 10 + values[1];");

        Assert.Equal(4, vm.Run());
        var ids = vm.NewCalls();
        Assert.Equal(2, ids.Length);
        Assert.NotEqual(ids[0], ids[1]);
        var first = vm.ReadIntegerCall(ids[0]);
        var second = vm.ReadIntegerCall(ids[1]);
        Assert.Equal((1, 20), first);
        Assert.Equal((1, 22), second);

        // Deliver in reverse order. Promise.all preserves input order.
        await Task.Yield();
        vm.ResolveInteger(ids[1], second.Argument);
        vm.ResolveInteger(ids[0], first.Argument);

        Assert.Equal(0, vm.Run());
        Assert.Equal("222", vm.Result());
    }

    [Fact]
    public void DjsStopsInfiniteLoopAtFuelLimit()
    {
        using var vm = new DjsProbe();
        vm.Start("while (true) {}");

        var status = vm.Run(10_000, 10_000);
        Assert.True(status is 2 or 8, $"Expected fuel exhaustion; got {status}.");
        if (status == 2)
            vm.Abort();
    }

    // Test-only adapter for ABI 18. Deliberately not a general-purpose
    // binding: only integer arguments, integer/string results and display.
    private sealed class DjsProbe : IDisposable
    {
        private readonly Engine engine;
        private readonly Module module;
        private readonly Store store;
        private readonly Linker linker;
        private readonly Function dispatch;
        private readonly Memory memory;
        private readonly int vm;

        public DjsProbe()
        {
            var path = FindWasm();
            var bytes = File.ReadAllBytes(path);
            using var config = new Config().WithFuelConsumption(true);
            engine = new Engine(config);
            module = Module.FromBytes(engine, "djs", bytes);
            store = new Store(engine);
            store.SetLimits(memorySize: 64 * 1024 * 1024);
            store.Fuel = 2_000_000_000;
            linker = new Linker(engine);
            linker.Define("env", "djs_interrupt",
                Function.FromCallback(store, () => 0));

            var instance = linker.Instantiate(store, module);
            dispatch = instance.GetFunction("djs")
                ?? throw new InvalidOperationException("Missing djs dispatcher export.");
            memory = instance.GetMemory("memory")
                ?? throw new InvalidOperationException("Missing djs memory export.");
            Assert.Equal(18, Op(0)); // djs_abi_version

            var baseImage = ReadCustomSection(bytes, "djs_base");
            var pointer = Op(5, baseImage.Length); // djs_base_coded_ptr
            Assert.True(pointer > 0);
            baseImage.AsSpan().CopyTo(memory.GetSpan(pointer, baseImage.Length));

            vm = Op(13, 16 * 1024 * 1024, 0); // vm_new
            Assert.True(vm > 0, "vm_new failed: " + OutText());
        }

        public void Start(string source)
        {
            var file = Encoding.UTF8.GetBytes("probe.js");
            var code = Encoding.UTF8.GetBytes(source);
            Stage([.. file, .. code]);
            var fn = Op(19, vm, 1, file.Length, 0, code.Length); // async body
            Assert.True(fn > 0, "Compile failed: " + OutText());
            Assert.Equal(0, Op(33, vm, fn, 0, 0)); // vm_call
        }

        public int Run(int slice = 1_000_000, double budget = 1_000_000)
            => Op(34, vm, slice, t: budget);

        public void Abort() => Op(41, vm);

        public string Result()
        {
            var handle = Op(42, vm);
            Assert.True(handle > 0);
            try
            {
                // Async code bodies return promises. Unwrap the settled value.
                var state = Op(48, vm, handle);
                Assert.True(state is 0 or 2, $"Unexpected promise state {state}.");
                if (state == 2)
                {
                    var result = ReadWord(Out(), 0);
                    Op(31, vm, handle);
                    handle = result;
                }

                Op(32, vm, handle); // vm_display
                return OutText();
            }
            finally
            {
                Op(31, vm, handle);
            }
        }

        public void BindAsync(string name, int functionId)
        {
            var utf8 = Encoding.UTF8.GetBytes(name);
            Stage(utf8);
            var fn = Op(25, vm, functionId, utf8.Length);
            Assert.True(fn > 0);
            var global = Op(22, vm);
            Assert.True(global > 0);
            Stage(utf8);
            Assert.Equal(0, Op(26, vm, global, utf8.Length, fn, 4));
            Op(31, vm, fn);
            Op(31, vm, global);
        }

        public int[] NewCalls()
        {
            var count = Op(46, vm);
            var data = Out();
            Assert.Equal(checked(count * 4), data.Length);
            return Enumerable.Range(0, count).Select(i => ReadWord(data, i)).ToArray();
        }

        public (int Function, int Argument) ReadIntegerCall(int id)
        {
            Assert.Equal(1, Op(45, vm, id)); // one argument
            var data = Out();
            Assert.Equal(24, data.Length);
            Assert.Equal(id, ReadWord(data, 0));
            // [call id, fn id, this lo/hi, arg lo/hi].
            // ABI 18 NaN-boxed INT: high word 0xfff80004, low word int32.
            Assert.Equal(0xfff80004u, unchecked((uint)ReadWord(data, 5)));
            return (ReadWord(data, 1), ReadWord(data, 4));
        }

        public void ResolveInteger(int id, int value)
        {
            // DJW v1 + INT32 (0x04) + little-endian payload.
            byte[] wire = [0x44, 0x4a, 0x57, 1, 0x04, 0, 0, 0, 0];
            BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(5), value);
            Resolve(id, wire);
        }

        public void ResolveString(int id, string value)
        {
            // DJW v1 + UTF8 (0x10) + UTF-16 unit count + byte count.
            // This probe only uses short ASCII strings.
            var data = Encoding.UTF8.GetBytes(value);
            Assert.True(data.Length < 128 && data.Length == value.Length);
            Resolve(id, [0x44, 0x4a, 0x57, 1, 0x10,
                (byte)value.Length, (byte)data.Length, .. data]);
        }

        private void Resolve(int id, byte[] wire)
        {
            Stage(wire);
            var handle = Op(27, vm, wire.Length); // vm_decode_wire
            Assert.True(handle > 0, "Wire decode failed: " + OutText());
            try
            {
                Assert.Equal(0, Op(49, vm, id, 1, handle));
            }
            finally
            {
                Op(31, vm, handle);
            }
        }

        private int Op(int op, int a = 0, int b = 0, int c = 0, int d = 0,
            int e = 0, int f = 0, double t = 0)
            => (int)dispatch.Invoke(op, a, b, c, d, e, f, t)!;

        private void Stage(byte[] data)
        {
            var pointer = Op(7, data.Length);
            Assert.True(pointer > 0);
            data.AsSpan().CopyTo(memory.GetSpan(pointer, data.Length));
        }

        private byte[] Out()
        {
            var pointer = Op(8);
            var length = Op(9);
            return length == 0 ? [] : memory.GetSpan(pointer, length).ToArray();
        }

        private string OutText() => Encoding.UTF8.GetString(Out());

        private static int ReadWord(byte[] bytes, int index)
            => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(index * 4, 4));

        private static string FindWasm()
        {
            var configured = Environment.GetEnvironmentVariable("DJS_WASM");
            if (!string.IsNullOrWhiteSpace(configured))
                return Path.GetFullPath(configured);

            for (var dir = new DirectoryInfo(AppContext.BaseDirectory);
                 dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "artifacts", "djs", "djs.wasm");
                if (File.Exists(candidate))
                    return candidate;
            }

            throw new FileNotFoundException(
                "djs.wasm is missing. Run bash scripts/fetch-djs.sh or set DJS_WASM.");
        }

        private static byte[] ReadCustomSection(byte[] wasm, string name)
        {
            using var stream = new MemoryStream(wasm, writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            Assert.Equal(0x6d736100u, reader.ReadUInt32());
            Assert.Equal(1u, reader.ReadUInt32());
            while (stream.Position < stream.Length)
            {
                var kind = reader.ReadByte();
                var size = reader.Read7BitEncodedInt();
                var end = checked(stream.Position + size);
                Assert.InRange(end, stream.Position, stream.Length);
                if (kind == 0)
                {
                    var nameLength = reader.Read7BitEncodedInt();
                    Assert.InRange((long)nameLength, 0, end - stream.Position);
                    var section = Encoding.UTF8.GetString(reader.ReadBytes(nameLength));
                    if (section == name)
                        return reader.ReadBytes(checked((int)(end - stream.Position)));
                }
                stream.Position = end;
            }
            throw new InvalidDataException($"Missing WASM custom section {name}.");
        }

        public void Dispose()
        {
            // Instance and VM are discarded together. No guest state is reused.
            linker.Dispose();
            store.Dispose();
            module.Dispose();
            engine.Dispose();
        }
    }
}
