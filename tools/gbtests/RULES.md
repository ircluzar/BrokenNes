# GB-TESTROMS: what counts, and how each test says pass or fail

The rules are data: `rules.json` (this file explains it; `rules.json` wins). Collection: c-sp/game-boy-test-roms v7.0,
`Windows/Resources/gb-test-roms` (git-excluded, never committed), 4,510 `.gb` / `.gbc` files in 18 suites.

## The unit and the denominator

- **Unit = one ROM file.** A ROM is IN the denominator when at least one case (model, sub-test) applies to a model BrokenNes
  emulates AND the collection gives a machine-checkable answer for it. A ROM **passes only when every one of its cases passes**
  (a ROM that claims DMG and CGB must pass on both).
- A ROM is OUT only by a rule on its path, its file-name tags, the files beside it, or its bytes. Never by its result.
- Result of the rules on v7.0: **4,334 in, 176 out** (6,357 cases).
- **Identical files are counted twice in the headline.** Two pairs of files have the same sha256 (`gambatte/window/arg/late_wy_1...`
  and `late_wy_2...` equal their `gambatte/window/` copies). `summary.json` also gives the numbers with identical files counted
  once (`unique_files`, `unique_pass`: 4,332 and 2,824 at the baseline) and names the groups (`identical_files`).
- **The same test in two suites is counted in both** (different binaries, a policy and not an error): 48 mooneye-wilbertpol ROMs
  share path and name with a mooneye ROM in the denominator, and 6 blargg combined ROMs repeat their singles. The headline is
  not that many independent proofs.
- gambatte `_out<HEX>`: the digits are read in either case (three `disable_display_regs` ROMs use lower case) and compared
  on their whole length.

## The emulated models

| ours | what it is | the suites' names for it |
|---|---|---|
| `dmg` | `GbModel.Dmg`, post-boot state of a DMG-CPU B/C (A=$01), no boot ROM | gambatte `dmg08`, age `dmgC`, mealybug `dmg_blob`, mooneye `dmg` / `dmgABC` / `G`, gbmicrotest, blargg DMG-C |
| `cgb` | `GbModel.Cgb`, post-boot state of a CGB (A=$11), no boot ROM; CGB mode for CGB carts, compatibility mode for DMG carts. Revision target **C** | gambatte `cgb04c`, age `cgb..C..` / `ncm..C..`, mealybug `cgb_c`, mooneye `cgb` / `cgbABCDE` / `C`, same-suite untagged and `-cgb..C..` |

Not emulated, so tests that name only these are OUT: dmg0, MGB, SGB, SGB2, cgb0, CGB revisions A/B/D/E alone, AGB, AGS.
The revision target is one line per model in `rules.json` (`revision_target`); changing it changes the denominator by rule.

## Per suite

| suite | files | in | out | pass / fail signal | models and the rule in or out |
|---|---:|---:|---:|---|---|
| gambatte | 3,524 | 3,429 | 95 | The suite's own runner: exactly 15 frames (15 x 70,224 clocks) from the post-boot state. `_out<HEX>`: the first tile row shows these hex digits in the runner's 8x8 font, pure black on white. `_outaudio0/1`: the sound output of the last frame is constant (0) or not (1). `<name>_dmg08.png` / `_cgb04c.png` / `_dmg08_cgb04c.png`: the whole frame equals the picture (gambatte's CGB colour formula, 5 bits per channel) | Per expectation in the name: `dmg08_cgb04c_out..` both, `dmg08_out..` DMG, `cgb04c_out..` CGB. OUT: no expectation the runner would use (dumpers, `xout` = unconfirmed, pictures without a model name) |
| gbmicrotest | 513 | 482 | 31 | `$FF82` = `$01` pass, `$FF` fail (`$FF80` actual, `$FF81` expected); polled every frame, cap 30 frames | DMG only (checked on DMG-CPU-08). OUT: the file holds no store to `$FF82` (bytes `E0 82` / `EA 82 FF`): testbench or picture demo |
| mooneye | 115 | 100 | 15 | Opcode `$40` (LD B,B) with B,C,D,E,H,L = 3,5,8,13,21,34 = pass, all `$42` = fail; cap 120 s. `manual-only/sprite_priority`: reference picture after 2 s | File-name tag: `dmg..`, `G`, no tag -> DMG; `cgb..`, `C`, no tag -> CGB. OUT: `utils/`, `madness/`, tags `-S -A -mgb -sgb -sgb2 -dmg0 -cgb0` |
| mooneye-wilbertpol | 121 | 111 | 10 | As Mooneye, exit = undefined opcode `$ED` (the 2016 convention); any other register values at `$ED` = fail | Same tags. OUT also `logic-analysis/` |
| same-suite | 78 | 69 | 9 | LD B,B with the Fibonacci registers = pass, anything else = fail; cap 30 s | CGB only (the tests read PCM12 / PCM34). OUT: `sgb/`, `-A`, `-cgb0`, `-cgbB`, `-cgb0B`, `-cgbDE`. The untagged `apu/` tests are IN but flagged `rev_sensitive` (the howto says some only pass on CGB E) |
| blargg | 58 | 58 | 0 | Text: `Passed` / `Failed` on the serial port, or the `$A000` signature (`DE B0 61`, status, text). `halt_bug` and `interrupt_time` print to the screen only: reference picture at the cap | Howto table: `cgb_sound`, `interrupt_time` CGB; `dmg_sound`, `oam_bug` DMG; the rest both. Combined ROMs and singles are separate files, both IN |
| age | 47 | 38 | 9 | LD B,B with the Fibonacci registers = pass, anything else = fail. `m3-bg-*`: reference picture at LD B,B | Name tags `dmgC`, `cgb<revs>`, `ncm<revs>`: IN when the revisions hold C. OUT: `-cgbE`, `-ncmE` only |
| mealybug | 35 | 31 | 4 | Reference picture at LD B,B: `_dmg_blob.png` (DMG), `_cgb_c.png` (CGB) | By picture. OUT: no picture for an emulated model (the two `-C` DMA tests, `mbc3_rtc`, `win_without_bg`) |
| scribbltests | 8 | 5 | 3 | Reference picture after 20 frames (`statcount-auto` 300) | By picture `-dmg` / `-cgb`. OUT: fairylake, winpos, statcount (no picture) |
| dmg-acid2, cgb-acid2, cgb-acid-hell | 3 | 3 | 0 | Reference picture at LD B,B | dmg-acid2 DMG + CGB; the two CGB ROMs CGB |
| bully | 1 | 1 | 0 | Reference picture after 60 frames | CGB only (the howto: a real DMG-C fails it) |
| strikethrough, turtle-tests, mbc3-tester, little-things-gb | 6 | 6 | 0 | Reference picture after 60 / 60 / 40 / 60 frames; `tellinglys` after each button was pressed once (on a different scanline each time) plus 5 s | By picture; turtle-tests' single grey picture = DMG |
| rtc3test | 1 | 1 | 0 | Three sub-tests chosen with the pad (A / Down,A / Down,Down,A), each a reference picture after 13 / 8 / 26 s | DMG and CGB, 6 cases |

Pictures: DMG frames are compared as one of the four shades; CGB frames per channel within 8 of 255
(`(X<<3)|(X>>2)`); gambatte pictures with gambatte's own colour formula on 5 bits.

## Controls (planted negatives)

Every run plants controls and writes them as suite `control` in `results.jsonl`; exit code 3 if one gives the other answer.

- Built in memory (no ROM file): Fibonacci registers at `$40` and at `$ED` must PASS; `$42` registers must FAIL; one register
  wrong (strict) must FAIL; a store of `$01` to `$FF82` must PASS, of `$FF` must FAIL; `Passed` on the serial port must PASS,
  `Failed` must FAIL.
- Also built in memory: blargg's `$A000` signature with status 0 must PASS and with status 1 must FAIL; a ROM that does
  nothing (`JR -2`) must give TIMEOUT under the Fibonacci, `$FF82`, blargg and picture-at-LD B,B detectors and FAIL under the
  gambatte hex detector.
- A passing hex case of 16 digits or more, with only its last digit changed, must FAIL (the whole row is compared).
- Wrong expectations on real cases that just passed (3 per detector): a hex value with its last digit changed, the audio
  answer flipped, a gambatte picture and a suite picture with inverted colours: all must FAIL.

## Known limits of the detectors

- The 16 glyphs of the gambatte font were transcribed from `testrunner.cpp` and then checked against the sweep: every glyph
  0-F is matched by at least one passing case, and no pure black-and-white tile was left unrecognised (the first
  transcription of `A` was wrong and showed up exactly that way).
- gambatte audio: APU_GB only exposes its high-passed 48 kHz output. The detector undoes the high-pass
  (`in[n+1]-in[n] = out[n+1] - k*out[n]`) and calls a step above 8 (of 16-bit) sound. In the sweep the values are either 0.0
  or above 200: nothing near the threshold. A tone above 24 kHz would be averaged away and read as silence.
- gambatte expectations are for real hardware after the boot ROM. BrokenNes starts from its own post-boot state (no
  firmware rule), so a wrong LY / DIV phase at start fails tests for a reason outside the subsystem their folder names.
- mooneye `-C` also covers AGB/AGS; mooneye untagged tests are run on DMG and CGB (the suite says "all models").
