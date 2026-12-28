# wasmbench

Measures the core library (`Core/BrokenNes.Core.csproj`) in WebAssembly the way a Web Worker host uses it: Release, AOT, SIMD, full trim, no threads, no Blazor, no page. Headless, in node.
Each frame it sets the pad, runs a frame, takes the picture and the sound; that part is timed. Hashes of every picture, every sound sample and the final save state are taken in a separate run,
so two builds can be compared for exactness and for speed.

Needs the .NET SDK with the `wasm-tools-net10` workload, and node 20 or later.

```
node bench.mjs build --tree <source tree> --out <folder> [--mode lean|full|slim] [--interp]
node bench.mjs run <folder> [options]
node bench.mjs compare <folder A> <folder B> [--runs 5] [--hashonly | --timeonly] [options]
```

- **build** leaves the source tree as it is: everything it writes goes to `--out`. A rebuild to the same folder is incremental.
  - `lean` (default): only the cores named in `Roots.xml` (FIX, SPD, LOW, NOFR, BAT_NOFR, FMC and the Game Boy). About 5 minutes.
  - `full`: the library as it is, every core. Much slower.
  - `slim`: the library's own `BrokenNesSlim` switch (`docs/slim-library.md`).
  - `--interp`: no AOT. Quick to build; for hash checks only, never for speed.
- **run** prints median, p95, max and mean ms per frame, bytes allocated per frame, garbage collections over the run, and the hashes.
- **compare** first compares the hashes (exit code 1 when anything differs), then times the two builds in interleaved pairs, each run in a new process.

Options: `--game vrun-fix,vrun-spd,vaults` (default all three), or `--rom FILE [--console nes|gb|gbc] [--cores CPU/PPU/APU]` (a Game Boy ROM: `stock`); `--skip N` frames before measuring (600),
`--frames N` measured (900), `--pad FILE` (lines `<frames> <A+Right>`, `-` for no button, repeated), `--taps N` (how long the default script taps Start and A before it walks about),
`--roundtrip` (save state: two loads must play the same), `--state-every N` (hash the save state every N frames as well), `--nohash`, `--per-frame FILE`, `--shot FILE` (the last picture, PPM), `--dump-state FILE` (the final save state, to see what differs).
