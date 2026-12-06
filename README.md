# Replay Trace Diff

Compare two game replay traces in CI. Replay Trace Diff aligns simulation ticks and
reports whether a tick is missing, its inputs changed, or its subsystem fingerprints
changed. If the state matches again at a later comparable tick, it reports that too.
Nothing is uploaded, and reports do not echo inputs or fingerprint values.

## Run

Requires the .NET 8 SDK to build. On any supported .NET 8 platform:

~~~sh
dotnet build -c Release
dotnet bin/Release/net8.0/ReplayTraceDiff.dll baseline.ndjson candidate.ndjson
~~~

The included traces are synthetic. The demo exits 1 because it contains input and
physics drift at tick 1, a missing candidate tick 2, and matching state again at tick 3.

~~~json
{"kind":"input_drift","tick":1}
{"kind":"state_drift","tick":1,"subsystems":[{"subsystem":"physics","kind":"changed"}]}
{"kind":"missing_candidate","tick":2}
{"kind":"state_reconverged","tick":3,"firstDivergentTick":1}
{"kind":"summary","identical":false,"compared":3,"missingBaseline":0,"missingCandidate":1,"inputDrift":1,"stateDrift":1,"reconvergences":1,"unresolvedStateDriftFrom":null}
~~~

The summary is the last line on a successful comparison (exit 0 or 1). Exit codes:

- **0:** no differences, including when both traces are empty.
- **1:** one or more differences; reconvergence does not erase previous drift.
- **2:** usage, input or file error. The tool writes a diagnostic to stderr.
  Since the comparison streams output, there may be earlier events on stdout, but
  there is no summary. CI should discard any partial report for exit 2.

## Trace format

Export UTF-8 NDJSON, one object per simulation tick, in strictly increasing order.
A UTF-8 BOM and blank lines are allowed. Tick IDs must be nonnegative signed 64-bit
integers. Gaps in both traces are not differences, since neither trace observed them.

~~~json
{"tick":120,"inputs":{"jump":true,"move":[1,0]},"state":{"physics":"0af3","ai":"6a72"}}
~~~

Inputs can be any JSON value. Object key order and whitespace are ignored, but
array order and numeric spelling matter (for example, 1 and 1.0 differ). State
is an object mapping case-sensitive subsystem names to string fingerprints. Use the
same fingerprint algorithm, serialization and replay seed for both runs; the tool
compares fingerprints, not simulation internals. Order of subsystem changes is ordinal.
Extra top-level fields are ignored. Duplicate object keys are rejected. A missing
tick provides no evidence about state, so only a later comparable tick can report
reconvergence; it does not say what happened inside the gap. The tool does not
retain frames across the full trace: memory grows with the size of current records,
not the trace length.

## Test

~~~sh
dotnet build -c Release
python3 tests.py
~~~

Set DOTNET to a custom host path if .NET is not installed on PATH. Tests run the
real CLI and assert its parsed output and exit status.

## Windows x64 build

~~~sh
dotnet publish -c Release -r win-x64 --self-contained false -o out/win-x64
~~~

Keep the executable and the other output files together. The target needs the
.NET 8 Runtime. For a portable output without a Windows launcher, run
dotnet publish -c Release -p:UseAppHost=false -o out/portable and start the
DLL with dotnet.

MIT licensed. See LICENSE.
