// The slim library's checks: node run.mjs [--out FOLDER] [--wasm] [ROM ...]
//   1. the stable calls on the full library and on the slim one;  2. the slim library with every core it can take; an unknown core must stop the build;  3. with --wasm: the published SlimWorker (AOT, about 2 minutes) in node.
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
const here = path.dirname(fileURLToPath(import.meta.url)), repo = path.join(here, '..', '..');
const args = process.argv.slice(2); let out = path.join(here, 'bin', 'run'), wasm = false; const roms = [];
while (args.length) { const a = args.shift(); if (a === '--out') out = path.resolve(args.shift()); else if (a === '--wasm') wasm = true; else roms.push(path.resolve(a)); }
let failed = 0;
function step(name, cmd, a, want) {
  const r = spawnSync(cmd, a, { encoding: 'utf8', maxBuffer: 1 << 28 }), text = (r.stdout ?? '') + (r.stderr ?? '');
  const ok = want.fail ? r.status !== 0 && text.includes(want.fail) : r.status === 0 && (!want.says || text.includes(want.says));
  console.log(`${ok ? 'ok    ' : 'FAILED'} ${name}`); if (!ok) { failed++; console.log(text.split('\n').filter(l => !/warning/.test(l)).slice(-15).join('\n')); }
}
const test = path.join(here, 'SlimTest.csproj'), core = path.join(repo, 'Core', 'BrokenNes.Core.csproj');
const to = d => ['-c', 'Release', '-p:UseArtifactsOutput=true', `-p:ArtifactsPath=${path.join(out, d)}`];
step('stable calls, full library', 'dotnet', ['run', '--project', test, ...to('full')], { says: 'PASS' });
step('stable calls, slim library', 'dotnet', ['run', '--project', test, ...to('slim'), '-p:BrokenNesSlim=true'], { says: 'PASS' });
const every = 'CPU_SPD PPU_SPD APU_SPD CPU_LOW PPU_LOW APU_LOW CPU_FMC PPU_FMC APU_FMC CPU_BAT_NOFR PPU_NOFR APU_NOFR GB_CPU_GNUB GB_APU_GNUB GB_APU_VBA GB_APU_MGB GB_PPU_SB01 GB_PPU_PGB'.split(' ');
step('no extra core (FIX and the Game Boy alone)', 'dotnet', ['build', core, ...to('least'), '-p:BrokenNesSlim=true', '-p:BrokenNesSlimCores=CPU_FIX'], {});
step('every core it can take', 'dotnet', ['build', core, ...to('every'), '-p:BrokenNesSlim=true', `-p:BrokenNesSlimCores=${every.join('%3B')}`], { says: 'GPL-2+ (gnuboy)' });
step('an unknown core stops the build', 'dotnet', ['build', core, ...to('unknown'), '-p:BrokenNesSlim=true', '-p:BrokenNesSlimCores=APU_QN'], { fail: 'cannot build: APU_QN' });
if (wasm) {
  step('publish SlimWorker', 'dotnet', ['publish', path.join(repo, 'SubProjects', 'SlimWorker'), ...to('worker')], {});
  step('write the small games', 'dotnet', ['run', '--project', test, ...to('full'), '--', '--write-roms', path.join(out, 'tiny')], {});
  step('every worker call, in WebAssembly', process.execPath, [path.join(here, 'wasm.mjs'), path.join(out, 'worker', 'publish', 'SlimWorker', 'release', 'wwwroot'), path.join(out, 'tiny'), ...roms], { says: 'PASS' });
}
console.log(failed ? `FAILED: ${failed} step(s)` : 'PASS'); process.exit(failed ? 1 : 0);
