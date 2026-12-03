# djs / Wasmtime proof of concept

Status: all initial viability tests passed in GitHub Actions on 3 December 2026. This is not a production sandbox security evaluation. See the usage document for the subsequent library implementation.

## Dependencies

- .NET 10 SDK.
- NuGet: Wasmtime 48.0.2 (added to the library).
- djs WASM: published npm artifact @earendil-works/djs 0.3.1.
- Download prerequisites: Bash, curl, tar, install. No Node.js or Rust toolchain is required to execute the tests.

The download script extracts only the WASM file and upstream license texts. It does not execute the npm package or install Node dependencies. The version is pinned. A local file can be supplied through DJS_WASM instead. The binary is not committed; it is placed under ignored artifacts/djs/.

## Run

From the repository root:

    bash scripts/fetch-djs.sh
    dotnet test --filter-class CatHerder.Agents.CodeMode.Tests.DjsProofOfConceptTests

Missing WASM or an ABI mismatch fails the test, rather than silently skipping it. Run dotnet test without a filter for the entire suite after fetching the module.

The existing Wasmtime smoke test does not require the djs binary.

## Tests

| Test | Establishes |
|---|---|
| WasmtimeExecutesWasm | Native Wasmtime library can load and execute a trivial WASM module. |
| DjsExecutesJavaScript | WASM module initialization, base-image provisioning, compilation, execution and result display. |
| DjsAwaitsAsyncHostFunctionWithStructuredData | Guest issues a host call with an integer argument; C# awaits an operation, sends JSON text through the wire format and resumes the guest. |
| DjsSupportsMultipleOutstandingHostCalls | Two calls can be pending concurrently and resolved in reverse order. |
| DjsStopsInfiniteLoopAtFuelLimit | Guest fuel exhaustion returns control to the host. |

The probe is in the test project. It supports only integer arguments and integer/string results. Structured data uses JSON text deliberately; a full wire encoder and heap reader are not implemented. The tests use a fresh VM and enforce a Wasmtime memory/fuel cap as well as guest fuel and heap limits. They do not prove security, full Pi compatibility, production throughput or snapshot support.

## ABI reference

The probe follows ABI 18 of upstream source commit 21eda41a0258f8a9501971e0ecf0936f5e5fecdc. The selected npm release is 0.3.1; the ABI and behavior tests passed with the published binary. If it differs, build the pinned upstream source using scripts/build-wasm.sh and set DJS_WASM to the resulting target/wasm32-unknown-unknown/wasm/djs_wasm.wasm.

- [Host guide](https://github.com/earendil-works/djs/blob/21eda41a0258f8a9501971e0ecf0936f5e5fecdc/docs/guide/host.md)
- [Operation numbers and imports](https://github.com/earendil-works/djs/blob/21eda41a0258f8a9501971e0ecf0936f5e5fecdc/js/src/abi.ts)
- [WASM export contracts](https://github.com/earendil-works/djs/blob/21eda41a0258f8a9501971e0ecf0936f5e5fecdc/crates/djs-wasm/src/lib.rs)
- [Wire encoding](https://github.com/earendil-works/djs/blob/21eda41a0258f8a9501971e0ecf0936f5e5fecdc/js/src/wire.ts)
- [Heap layout](https://github.com/earendil-works/djs/blob/21eda41a0258f8a9501971e0ecf0936f5e5fecdc/js/src/layout.generated.ts)

Unlike earlier research notes, this revision requires one interrupt-poll import (env.djs_interrupt). The guest is not given WASI, filesystem or network imports. The runtime has one numbered dispatch export, and the host must supply the djs_base custom section before creating a VM.

## Decision gate

If the tests pass, native Wasmtime + djs is viable for the essential CodeMode execution pattern. Next implement general structured marshalling, the execution loop, host authorization and Pi compatibility. If the tests fail, inspect the exact artifact ABI and Wasmtime exception before choosing another runtime.

No benchmark or security claim follows from these smoke tests.
