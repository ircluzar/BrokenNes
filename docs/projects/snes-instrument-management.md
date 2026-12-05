# SNES instrument management (design, 2026-12-03)

The user's go-ahead (2026-12-03, after testing the album ROM incmprhnsbl): "i noticed that some of the instruments that were used in the rom were sometimes wrong, or would need to be changed. Because of that, we will have to really work on instrument management for snes. i expect to be able to export instruments from the spc700 ram of snes games, through instrument runaway, save the instrument out, reopen it in another project. it will save me a lot of time for selecting instruments if i can just get it from games. Lets go there."

The workflow this document designs, end to end:

1. **Rip**: play a SNES game in BrokenNes2 (Instrument Runaway), pick an instrument the game is playing.
2. **Save**: it becomes a named preset in the library: the game, tags, a musical root key, the game's own envelope, and key zones when the game splits one instrument over several samples.
3. **Manage**: browse, audition, rename, tag and de-duplicate in the library.
4. **Reuse**: load it into any BrokenNes2 instance in any FL project.
5. **Build**: the SNES album builder accepts that preset as a part's instrument in place of the MT-32 soundfont, so swapping an instrument in FL changes the ROM.

Repositories: BrokenNes (plugin: `Plugin/BrokenNes2.Plugin`, headless host `Plugin/BrokenNes.FruityHost`, song reader `BrokenDev/tools/music/flp/flpsong.mjs`) and SNES_Album_dev (album builder: `tools/build_album.py`, `tools/mt32it.py`, `tools/flp/*`). Paths below without a prefix are under `Plugin/BrokenNes2.Plugin`.

Ripped game samples are copyrighted: they live in the user's preset library and in the user's own FL projects and local ROM builds only. Never in git, never published, never in Releases. The album repo's git keeps a *reference* to a preset (library path + BRR SHA-1), not the preset.

**Where the FL projects live (the user, 2026-12-03):** the FL projects are the "source code" of the user's compositions and are kept in the user's **personal archive**, never in git (they hold game rips). The album builder reads them from a **configurable folder** (a setting or an environment variable the user fills in); no default path is invented, and a build without the setting stops with a message saying what to set.

---

## 1. What exists today (survey 2026-12-03)

| Step | Today | Gap |
|---|---|---|
| Rip | Runaway -> Instruments view -> "Send to Presets" (`Ui/InstrumentsPanel.cs`, `InstrumentsUi.TakeForPreset`): ONE BRR sample, ADSR/GAIN, weights, tuning, flags, loop; CTX1 = 128 DSP registers; NOTE v1 recipes. Presets tab "Capture next note" (NOTE v5). Record (round 8): one preset per sample, root by YIN (`Record/RecRoot`), tuning baked in. | No root key on Runaway / Capture rips (SnesSampler plays $1000 at C5: an SMW note at 881 Hz stored as key 52.8, ~28 semitones off). Envelope = "organ-like default" when no DSP voice was playing that sample at the freeze (`SnesInstruments.cs:81-84`). One sample per preset: a game piano split per octave becomes unrelated presets. Runaway tree has no Send to Presets; its RNM1 names never reach the preset. |
| Save | `.bn2preset` BN2P v1 (INS1/CLN1/HIS1/CTX1/NOTE + CRC) in `%APPDATA%\BrokenNes\Presets\<game>\`. | Tags automatic only. NOTE is one block: recipes (v1), a captured note (v5) and zones (v6) cannot coexist. Duplicates caught only when byte-identical (51 files = 19 instruments in the user's library). Names "sample 8". |
| Manage | Presets tab: Load, Rename, Delete, Export, Import, Audition. | No tag editing, no merge of duplicates, audition at one key only, no drag-and-drop in. |
| Reuse | Any instance's Presets tab or strip picker; the FL project keeps its own copy (PRS1). | Only one library root: the album's presets (`SNES_Album_dev\release\flp\presets`) do not show in other projects. |
| Build | mt32it takes every MT-32 sample from one SF2 (`mt32it.py:535`, `--sf2 required`); the program comes from the FL 10 MIDI Out patch (`flp2mid.py`). The 22 `_bn2.flp` projects are a one-way export from the ROM (`make_bn2_flp.py`). | Nothing in the album reads a preset. Changing a channel's preset in FL does not reach the ROM. The build reads the original FL 10 project, never the user's FL 2026 edit. BrokenNes's `FlpPresetSound.cs` already turns a PRS1 SNES preset into an exact 32 kHz sample (for Super VRUN's sf2it) but ignores NOTE v6 zones and leaves the envelope out. |

---

## 2. The preset, extended (format)

Everything stays BN2P v1: a plugin made before this work must still open every new file and play at least the plain instrument (the rule since round 6: unknown blob tags are kept and written back; unknown NOTE versions are kept and not played).

### 2.1 Header JSON: new fields (all optional, old readers ignore them)

```
"root":     { "midi": 81.03, "hz": 881.2, "how": "yin" | "game-notes" | "user", "confidence": 0.97 }
"rip":      { "game": "Super Mario World", "romSha1": "...", "frame": 51234, "srcn": [8, 9], "aram": ["$5A20", "$6230"],
              "brrSha1": ["...", "..."], "driver": "N-SPC" | "unknown", "listenFrames": 600 }
"userTags": ["piano", "bright", "album-candidate"]
"library":  { "folder": "Super Mario World", "favourite": false, "rating": 0 }
```

`Tags` (existing, automatic: console, kind, clean/corrupted) stays as it is; `userTags` is the user's. Search covers both. `rip.brrSha1` (SHA-1 of each zone's BRR bytes walked to the loop end, loop pointer included) is the identity for de-duplication (2.3).

### 2.2 Root key: baked into tuning, said in the header

The plugin plays a SNES preset's sample at pitch register $1000 x tuning at MIDI 60. A rip sets the tuning so the instrument **sounds its root at the key the root names** (FL key 69 plays 440 Hz). This is what Record already does (`RecTranscribe.cs:474, 712`); Runaway and Capture get the same code path. Sources, best first:

1. **game-notes**: the pitch registers the game actually wrote for this SRCN during the listen window (2.4), folded with `RecRoot.DriverOffset`: when >= 80 % of the notes sit on a semitone grid, the grid gives the cents offset exactly. The grid's absolute octave still needs (2).
2. **yin**: `RecRoot.Estimate` on the decoded loop (pitched instruments).
3. **none** for noise / drums / one-shots without a stable period: tuning 0, `root.how = "none"`, the preset is tagged `drum` and plays at C5 = $1000 as today (a drum is keyed, not pitched).
4. **user**: the rip dialog's "root" field overrides all of these (an octave button pair: the classic YIN failure is an octave).

The tuning field's range (`SnesOverlay.MaxTuneCents`) caps how far a sample can be retuned. A root more than that away is stored in the zone's pitch register at key 60 instead (NOTE v6 already allows a register above $3FFF, clamped after transposition), so no rip is refused for being far from C5.

### 2.3 Zones and the NOTE block

Zones use the **existing NOTE version 6** (`Presets/PresetZones.cs`): key range, SRCN, pitch at C5, volume, IT-style envelope nodes, sustain node, release nodes, and per-zone BRR bytes. Both the plugin and the album tooling already read and play it, so a zoned rip is playable on the installed plugin and is the album builder's native input.

A game rip is not a SNESMOD instrument: the game's envelope is the DSP's hardware ADSR/GAIN, not IT nodes. So v6 gets one compatible extension, **NOTE version 7** = v6 plus a per-zone u8 `envKind` (0 = IT nodes as v6, 1 = hardware: ADSR1, ADSR2, GAIN bytes follow, the nodes are empty). A v6-only plugin sees an unknown version and plays the instrument sample plainly (never broken). The plugin's zone player (`SnesZones`) gains the hardware case by keying the DSP voice with those registers.

Recipes (v1) and a captured note (v5) no longer compete with zones for the single NOTE block: they move to **new optional blobs** `GRC1` (game recipes, per SRCN) and `CAP1` (a captured note). Old plugins keep unknown blobs byte for byte. NOTE keeps playback; the side blobs are provenance and what a later "play like the game" mode reads. Old presets with NOTE v1/v5 are read as they are (no migration needed).

### 2.4 De-duplication identity

Two presets are the **same instrument** when their zone sets have the same `brrSha1` list, loop offsets and envelopes. Same BRR but a different envelope or root = a **variant** (kept, grouped under the first one in the library). Byte identity of the file (today's check) is too strict: two recordings of the same SMW piano differ in header timestamps.

---

## 3. Ripping in Runaway

### 3.1 The listen window (fixes the organ default and the missing root)

Today a rip sees one frozen moment. Instead, while a SNES game runs under Runaway, the plugin keeps a **ring of the last N seconds of key-ons** (default 20 s, ~1 KB/s): per key-on the DSP voice, SRCN, pitch register, ADSR1/ADSR2/GAIN, VOL L/R, the echo/noise/pmod bits, and the frame. It is fed by the same S-DSP write hook Record uses, so it costs nothing new on the emulation side and is not a recording (no audio). It is not saved in the FL project.

At a rip the dialog reads the ring for the chosen SRCN:

- **envelope** = the most common (ADSR1, ADSR2, GAIN) of its key-ons (Record's rule), shown with "used by N of M notes". If the driver ramps GAIN in software (GAIN written while the voice sounds: the ring sees those writes too), the rip says so and stores the first note's ramp as a v7 IT-node envelope on its zone, measured tick by tick, so N-SPC-style software fades survive.
- **root** = 2.2 (game-notes, then YIN).
- **echo** = the most common. **Weights = centred** (decided 2026-12-03, section 9 question 7): equal left / right at the louder side's level, positive both; the game's most common balance goes into the header's `rip.gameVol` for reference only, and the dialog shows "centred (game: L/R)".
- Only when the SRCN never sounded in the window does the rip fall back to the organ default, and the dialog says it in words ("the game did not play this sample in the last 20 s: the envelope is a default").

### 3.2 Zone suggestion (one instrument over several samples)

From the ring: SRCNs that a driver uses **as one instrument** share a voice/channel and envelope and play adjacent, non-overlapping key ranges. The suggester groups SRCNs by (DSP voice, ADSR/GAIN, weights) and orders them by the median pitch they were played at; key splits sit halfway between neighbours' highest and lowest played notes. This is a **suggestion**: the rip dialog shows it as a key strip (one coloured band per sample, drag the split points, add or remove a sample, audition any key). With one sample it is a one-zone preset, which is what most rips will be.

Drum kits are the other multi-sample case: many SRCNs on one channel, each keyed at one pitch. "Rip as kit" maps each SRCN to one key (starting at C3 by default, GM-drum keys when the user picks them) and stores one zone per key, no transposition, as the album's MT-32 kit presets already do.

### 3.3 Where you rip from

- Runaway tree (`Bn2Editor.Tree.cs`): a **"Save as preset..."** item on every sample row (and on a multi-selection: it opens the dialog with those samples as zones). The row's RNM1 name is the draft name; no RNM1 name -> `<game> <instrument kind> <root note>` (e.g. "Super Mario World piano C#6"), never "Sample N".
- Instruments view: the existing "Send to Presets" opens the same dialog (one code path, `TakeForPreset` grows the ring reading).
- Capture next note and Record keep working; Record's per-sample presets go through the same naming and de-dup.

### 3.4 The rip dialog (one window, the Bn2 controller standard)

Name, folder (default: the game title), user tags (free text with the library's existing tags as completions), root (with octave buttons and the source of the guess), the zone strip, envelope source line, audition keyboard, **Save** / **Save and load here**. Saving checks 2.4: on a match it offers "already in the library as X: open it / save as a variant / save anyway".

---

## 4. The library

- **Roots**: today one folder (`%APPDATA%\BrokenNes\Presets` or `BROKENNES_PRESETS_DIR`). Add a list of **extra read-only roots** in the plugin settings, so the album's `release\flp\presets` (and any other folder) shows in every project's Presets tab without copying. Loading from a read-only root copies the preset into the project (PRS1) as loading always did. Writes (rename, tags) only in the main root; a "copy into my library" action for the rest.
- **Presets tab**: a tag editor (add/remove user tags, multi-select), rename (exists), folder move, favourite, **audition at any key** with the zone strip shown, a "duplicates" filter that lists 2.4 groups with "keep one, delete the rest" (deletion goes to the Windows recycle bin, never a hard delete), and sort by game / name / date / tag.
- **Drag and drop in**: the plugin window accepts a dropped `.bn2preset` (`DragAcceptFiles` + `WM_DROPFILES` on the editor's HWND; FL lets a plugin window take file drops). Dropping loads it into this instance and offers to add it to the library. `DragOut.cs` already drags out.
- **One-time cleanup** of the user's current 51 files: a "merge duplicates" run proposes the 19 distinct instruments with new names; the user confirms in the tab. Never automatic. (Not built: the task for I3 was "no cleanup of the user's library"; the Dups filter shows the groups and the user deletes by hand.)
- **Library** (user, 2026-12-03): The library stays in `%APPDATA%\BrokenNes\Presets` (user: "perfect, i was going to ask for appdata"); tests use `BROKENNES_PRESETS_DIR` on a scratch folder, never the real one.
- **Export (the user's addition, 2026-12-03)**: a preset leaves the plugin as files the user can take anywhere: `<name>.bn2preset` (byte for byte), `<name>.wav` (the sample decoded exactly as the S-DSP decodes it, at its root key = its own rate, 32 kHz mono 16-bit, with a `smpl` chunk: root as unity note + pitch fraction, and the loop when it loops; no envelope) and `<name>.brr` (the raw BRR bytes) with `<name>.brr.json` (loop offset / block / sample, root, tuning, pitch at key 60, ADSR/GAIN bytes, fingerprint). A zoned preset adds a `.wav`/`.brr` pair per zone. **Export all...** writes them to a folder picked with the file dialog (the name picked is the base name; a taken name gets " (2)" for the whole set, nothing is overwritten); **Drag out** drags the four files out of the plugin window together (one shell data object). `Presets/PresetExport.cs`.

---

## 5. The album build takes presets

### 5.1 Where a part's instrument comes from

Per track fragment (`album_tracks\NN_name.json`) a new optional map, beside `sf2`:

```json
"instruments": {
  "mt32:3":  { "preset": "lib:Super Mario World/SMW piano C#6", "brrSha1": "..." },
  "mt32:10": { "preset": "flp" },
  "nes:pulse1": { "sf2": "default" }
}
```

- `lib:<folder>/<name>` = a library preset (resolved against the library roots of section 4; the recorded `brrSha1` fails the build loudly if the file changed or vanished, instead of silently using something else).
- `"flp"` = the preset embedded (PRS1) in the BrokenNes2 instance that plays this part in the user's FL project (section 6).
- A part with no entry keeps the SF2 exactly as today, so an untouched track rebuilds byte for byte (regression rule).
- A drum part may take a kit preset (3.2) and/or per-key overrides.

The fragment is committed (paths and hashes only); the preset files are never copied into the album repo.

### 5.2 Converting a preset into the module (mt32it `preset` source)

A new reader `tools/bn2preset.py` (pure Python, run `-I -B`: the files are untrusted) parses BN2P v1 and refuses with a reason on anything it does not know, mirroring `PresetFile.Read` (CRC, limits, blob tags). From each zone it gives mt32it what an SF2 zone gives it today:

| SF2 zone gives | A preset zone gives |
|---|---|
| PCM + rate + loop | the BRR **decoded exactly** (FlpPresetSound's walker, ported, or called through FruityHost `preset-pcm`), 32 kHz, the loop from the loop pointer, unrolled until the BRR filter state repeats |
| root key + fine tune | the preset's root (2.2): C5 speed = 32000 x pitch-register-at-key-60 / $1000 |
| key range | the zone's key range |
| volume envelope | v6 IT nodes as they are; v7 hardware ADSR/GAIN converted to IT nodes (the DSP's exact ADSR curve sampled at SNESMOD's tick, at most 25 nodes, sustain node at the SL point, release = the DSP's release rate) |
| attenuation | the zone's volume + the preset's voice weights |

Then mt32it's **existing rules apply unchanged** (the user's "same loop/attack/level rules"): the 0.30 s maximum loop and re-loop, the attack bake, the level fit (`mt32_levels`), the per-track `gain_db`, `max_zones`, the sound RAM budget, and the note_edges click checks.

**BRR passthrough.** A ripped sample is already SNES BRR. Decoding it and letting smconv re-encode adds a second, lossy encode. When a zone needs no change from the rules (no re-loop, no attack bake, no resample, its loop pointer block-aligned), mt32it marks it `brr_passthrough`, and after smconv a small patch step replaces the re-encoded bytes in the soundbank with the original BRR (same length by construction: same sample count, same loop). Verified by the S-DSP output of that sample matching the plugin's (6.4 test 8). If any rule changes the sample, it is re-encoded and the report says so.

Flags a song instrument cannot have (noise, pitch modulation) are reported and dropped; echo stays a per-channel album setting (the report notes the preset had it).

### 5.3 What the build reports

`build/audio/<name>.report.json` gains, per part: the instrument source (SF2 program / library preset / FL preset), the preset's name and BRR hashes, passthrough or re-encoded, and the sound RAM it took. `tools/build_album.py` prints a one-line table so the user sees which parts came from presets.

---

## 6. The FL project as the source

### 6.1 The question (answered 2026-12-03)

**The user's answer:** "build from the fl 2026 project. i dont use fl10 anymore". So the **whole-song-from-FL-2026 mode is the default and the only mode built going forward**; the FL 10 path stays only to reproduce the ROMs already released (it is not extended). The "instruments only" mode below is dropped from the plan. The FL 2026 projects are read from the configurable personal-archive folder (see the top of this document), not from the album repo.

The original question, kept for the record: today the album is built from the user's **FL 10** projects (`source\incmprhnsbl\NN. name.flp`, MIDI Out to a MIDINES and an MT-32). The `_bn2.flp` projects are **derived** from the ROM. If the user reworks a song in FL 2026 (`<name>_bn2.flp` saved under a new name), the build must read that project, or the rework never reaches the ROM.

**The user's FL projects live outside git** (user, 2026-12-03): FL projects that use ripped game samples are the "source code" of the user's compositions and stay in the user's personal archive. The album builder reads them from a configurable folder outside the repo (album setting / environment variable / a per-album json key; no default path is invented: the build asks for it and fails clearly without it; tests use a scratch folder). Only the generated Colombo/MNES projects stay in `release\flp`.

Two modes, chosen per track in its fragment (`"source": "flp10"` default, or `"source": { "flp": "<path to the user's FL 2026 project>" }`):

- **Instruments only** (`"instruments_from": "<FL 2026 project>"` with `"source": "flp10"`): notes, tempo and levels still come from the FL 10 project; only the presets of the matching BrokenNes2 channels are taken. Smallest change, no new note reader risk. Good for "this instrument is wrong".
- **Whole song from FL 2026**: notes, layers, tempo, automation, channel volumes, pan and the preset per channel all come from the FL 2026 project. Needed for real reworks.

### 6.2 Reading an FL 2026 project

The shared reader `flpsong.mjs` (and its C# twin `FlpSong.cs`) already reads BrokenNes2 instances, their PRS1 preset, tempo, channels, patterns and the playlist. Before it can be the album's source:

1. **Fix its two known bugs** (found by the album's 15f6464 checks): the last channel takes the plugin/state of the mixer slot after it (an Edison: the drum channel in most songs), and the playlist item size is guessed as the first of 88/60/32 that divides the event length, so FL 10 playlists of 15, 30, 45, 55 or 75 items are misread (stn, tmpl, sphr, hs, brk). Fix in both twins, with a test on those five projects.
2. **Tempo automation**: FL 2026 writes tempo changes as an automation clip on the tempo; the reader reports automation clips as caveats today. Read tempo automation into a tempo map; the album's MIDI writer emits it (SNESMOD/IT handles tempo changes through the T effect; mt32it must keep the conversion exact at each change).
3. **Layers**: the FL 10 path already plays a note on a layer channel on each child (flp2mid); the FL 2026 path does the same through the model.
4. **Channel volume / pan knobs (event 219) and volume / pan / pitch automation clips**: the FL 10 path turns them into CC 7 / CC 10 / pitch bend; the FL 2026 path does the same. The `_bn2` projects were generated with every volume knob at FL's default and the level inside the preset, so a knob the user moved is a real change, applied as CC 7.
5. **Mapping channels to album parts**: the generated projects replaced MIDI Out channels, whose MIDI channel number was in the MIDI Out state and is now gone. So `make_bn2_flp.py` writes a sidecar `<name>_bn2.parts.json` (rack index, rack name, album part, MIDI channel), committed with the project's `.sha256`. The reader matches the user's project by rack name, then by index; a channel the user **added** becomes a new MT-32 part on a free channel (2-9; the build fails with a clear message when there is none); a channel the user **deleted** is a part with no notes. The plugin's "Channel" parameter is not used for this (it means the emulator channel, not the album part).
6. **Voices**: FL plays every note; the ROM has 8 voices. The FL 2026 path runs the existing fence (`FlpFence.cs` rules for SNES: 8 voices, SNESMOD range) and the album's own dropped-note report, so the user learns what the ROM will drop.

**Built in phase F1 (BrokenNes branch snes-instr-f1, 2026-12-03)**, in both twins (`flpsong.mjs`, `FlpSong.cs`; model version 2, byte-identical JSON):

- the channel's events end at the playlist and the mixer (233, 235, 236): the Edison after the last channel no longer replaces its plugin and state (all 22 FL 10 sources and the 21 `_bn2` projects in FL 10 layout had it; three of them on an automation clip channel);
- the playlist item size comes from the FL version (before 12: 32 bytes) and is checked on the items (same pattern base, track field <= 499): stn, tmpl, sphr, hs, brk now read every note. The old guess (the first of 88 / 60 / 32 that divides) also misread FL 11.0, 20.8 (32-byte items) and FL 24 (60) projects outside the album, for example the VRUN sources Boss2.flp (891 notes read, now 7511) and rise.flp (143, now 1501): game music built from such projects changes when it is rebuilt;
- FL 10 text: tempo (event 66), channel names (192), the C# twin's 8-bit text (it never switched before: FL 10 names came out as UTF-16 garbage);
- `tempo`: the tempo map `[tick, BPM x 1000]` from the project tempo and tempo automation clips (227 link 0x40000005, FL's 60..180 BPM range, ramps every 1/4 beat), same rules as flp2mid;
- `layer` per channel, and a layer's notes placed on its children (FL plays them there);
- `controls` per channel: the volume / pan knobs (219) as CC 7 / CC 10 at tick 0, volume / pan / pitch automation clips as CC 7 / CC 10 / pitch bend (every 1/16 beat);
- `automation`: which clip channel moves what.

Checks (FruityHost `flp-test`): `album-notes` (the 22 sources + 44 `_bn2` projects against flp2mid's map.json counts, tempo maps, and its MIDI note for note, CC 7 and bends on 97 MT-32 parts), `album-fl2026` (the user's drn save), `reader-automation` (a generated project: two tempo steps + a ramp, volume / pan / pitch clips, a layer, 15 / 30 / 55-item FL 10 playlists, an Edison after the last channel, and the JS twin alike); five deliberate reader bugs (`FlpReaderMutants`), each caught. The parts sidecar `<name>_bn2.parts.json` (point 5) is written by `make_bn2_flp.py --parts-only` for all 22 projects (album branch fl2026-parts).

What the user's FL 2026 save `drn_bn2.flp` (FL 26.1.0.5530) gives: every note of the FL 10 source (2081 placed, the layer "TRTI+MT32 04" on TRI and MT32 04), except one: FL 2026 stored the pattern clip at tick 2448 as 6528 ticks (FL 10: 6144), so the PULSE 01 note at 8536 is no longer cut at 8592 and ends at 8593 (what FL 2026 plays). Tempo 56 BPM, 107 from tick 2448. MT-32 knobs 7648-7744 (59.8-60.5 %, CC 7 76-77), MIDINES 10000 (CC 7 99), pan centre. A readable preset on each of the 7 playing channels. FL 2026 events the reader does not interpret: see `album-fl2026`'s notes (mixer, arrangement tracks 238/43, channel display and sampler settings; none of them holds notes, tempo or levels as far as known). Not known: FL 2026's own tempo automation range setting (60..180 assumed, as in FL 10; drn's clips came from FL 10).

`flp2mid.py` gets an FL 2026 mode that produces the same MIDI + config layout from the model's JSON (`flpsong-cli.mjs`), so mt32it and everything after it is shared by both modes.

### 6.3 The edit loop the user gets

1. Open `release\flp\<name>_bn2.flp` in FL 2026, Save As (the user's own file; the drn mix stays as the user left it).
2. Swap an instrument: drag a preset from the library (or load it in the instance's Presets tab).
3. Set the track's fragment to read that project (one line; a helper `tools/flp/use_flp.py <name> <path>` writes it and records the sidecar match).
4. `build_album.py`: the ROM uses the new preset.
5. Check by ear in BrokenNes, or headless with flp_bn2_check (the FL render of the user's project vs the ROM).

---

## 7. Test plan (headless only)

No FL, no GUI driving while the user is at the PC; desktop app only through its HTTP API; heavy emulator runs on heavylock slots (`sh C:/BrokenNes-work/heavylock.sh`, always release). Game ROMs already on this PC only: Super Mario World (`!!! Experiments\AI SMW Hacker\smw.smc`), A Link to the Past, Wario's Woods (in the library already), the fleet's SNES fuzz set. Never download a ROM. Ripped presets go to a scratch library (`BROKENNES_PRESETS_DIR` in the scratchpad), never into either repo.

Every new behaviour has a deliberate bug (`PresetMutants` / `RecMutants` style) that its test must catch; a test that scores a mutant the same as the real thing is broken (the survey found this: extract-roundtrip's "flattened" mutant scored the same as the real SNES capture).

| # | Test | Tool | Pass | Deliberate bug it must catch |
|---|---|---|---|---|
| 1 | Root key on real game notes | FruityHost `rip` (new verb: run a ROM N frames, rip SRCN s) on SMW, ALttP | the preset played at the rip's root key is within 50 cents of the median pitch the game played for that SRCN (from the ring) | root an octave off; tuning not baked |
| 2 | Envelope from the ring | same | the preset's ADSR/GAIN = the most common in the ring; organ default only when the SRCN never played | ring ignored (organ default always) |
| 3 | Software GAIN ramp kept | a game whose driver ramps GAIN (found by scanning the ring on the ROMs above) | rendered envelope within 5 % of the game's per-frame level over the first 1 s; notes held past 1 s so the release is judged | ramp dropped |
| 4 | Zone suggestion | SMW / ALttP instrument that uses 2+ samples, if one exists on those ROMs; otherwise a synthetic ring | suggested splits cover every played note with the SRCN the game used for it | splits shifted one zone |
| 5 | Format back-compat | FruityHost with the **Nov 30 DLL** (the installed one) loading v7 / GRC1 / CAP1 presets | opens, plays the plain instrument, round-trips the file byte for byte | an old reader refusing the file |
| 6 | De-dup | library ops on the user's 51-file set **copied** to scratch | 19 groups; variants kept apart | byte-identity only |
| 7 | Drop + extra roots | FruityHost selftest (hooks; no real mouse) | dropped file loads; read-only root listed, never written | write to a read-only root |
| 8 | Album: preset replaces SF2 | build one track (crstl, no drums) with one part on an SMW preset, Mesen DSP log (`mesen_dsp_check`) | the part's S-DSP output = the plugin's render of the same notes (pitch +-5 cents, envelope +-5 %, spectral similarity >= 0.99); passthrough BRR bytes in ARAM = the preset's | passthrough patch skipped; root ignored |
| 9 | Album: untouched tracks | full `build_album.py` with no `instruments` entries | ROM byte-identical to c58edf25...; super_vrun_ost / mt32_test / mt32_colombo_sweep byte for byte | — (regression) |
| 10 | FL 2026 as source | flpsong fixes on stn, tmpl, sphr, hs, brk; then a test FL 2026 project made headless by FruityHost (a `_bn2.flp` with one channel's PRS1 swapped and one volume knob moved) | build reads the swapped preset and the CC 7; flp_bn2_check FL render vs ROM passes | sidecar match by index only (rename breaks it) |
| 11 | Tempo automation | a generated FL 2026 project with two tempo changes | ROM note onsets within 1 tick of the FL render | tempo map ignored |
| 12 | Album gates | all 22 tracks: flp_bn2_check, flp_bn2_audit, mesen_dsp_check, advance_album, note_edges (7 known failures stay listed, none added) | as at 15f6464 | — |

Not testable here: the real FL 2026 file format details only a real FL save shows (the user's own Save As of a `_bn2.flp` is the first real input: we ask for one, section 9), the drag-drop in real FL, and the user's ear.

---

## 8. Phases

| Phase | Repo | What | Done when |
|---|---|---|---|
| I1 | BrokenNes | key-on ring, root key + envelope from the ring for Runaway / Instruments / Capture, rip naming, header fields, FruityHost `rip` | tests 1, 2, 3, 5 |
| I2 | BrokenNes | rip dialog + zone strip + kits, NOTE v7, GRC1/CAP1 | tests 4, 5 |
| I3 | BrokenNes | library: tags, extra roots, de-dup, drop-in, audition at any key | tests 6, 7 |
| A1 | SNES_Album_dev | `bn2preset.py`, mt32it `preset` source, `instruments` map (library + `flp`-instruments-only mode), passthrough, report | tests 8, 9 |
| F1 | BrokenNes | flpsong / FlpSong twin bug fixes, tempo automation, sidecar mapping | test 10 (reader part), 11 |
| A2 | SNES_Album_dev | FL 2026 whole-song mode, `use_flp.py`, parts sidecars for the 22 projects | tests 10, 12 |

I1 and A1 can run in parallel (A1 can start on the presets the plugin already writes: Record's SMW presets have roots). Each BrokenNes phase: worktree under `C:\BrokenNes-work\wt\`, merge guard, ff-only, rebuild `Plugin\dist` and the desktop exe, and tell the user to reinstall the FL plugin (Config > Synthesizer Mode > Install to FL Studio..., with FL closed).

---

## 8b. Status (2026-12-03, first build)

Built (the must-have path, rip -> save -> library -> reload elsewhere -> album build):
- **I1 (most of it)**: `Instruments/SnesRip.cs` (key-on summary per sample from the 30 s listen window, root = YIN on the BRR + the game notes' cents grid, envelope = the game's most used, naming, identity), header `root` / `userTags` / `rip` (format 1, optional fields), library identity / twin / variants (`PresetStore`), the Runaway tree's **Save as preset**, Send to Presets routed to the rip for clean SNES samples, test hooks 1200-1208, FruityHost `rip` (tests 1, 2, 3 and 5's reload part, with deliberate bugs: octave off, tuning not baked, game notes ignored, driver cents ignored).
- **A1 (library mode)**: `tools/bn2preset.py`, mt32it preset parts, the `instruments` map with `lib:` + `brrSha1`, report, `tests/preset_part_check.py` (test 8 by sample / pitch / envelope on Mesen; test 9 byte for byte on all four albums).

Not built yet (defaults kept, see section 9): the rip dialog with zones and kits, NOTE v7, GRC1/CAP1 (I2); extra library roots, drop-in, tag editor, audition at any key (I3); BRR passthrough and `"preset": "flp"` (A1); everything of F1 / A2. Capture's next-note root is unchanged.

## 8c. Adversarial verification (2026-12-03, second agent)

Three more games the first build never saw (Cybernator, Super Buster Bros., Ys IV; ROMs already on this PC), then SMW and A Link to the Past again with `--top 4`. Real rip bugs found and fixed:
- **A melodic sample came out as a "drum" with no root** (Cybernator #0, a lead played over 4 octaves): its loop holds a sub-octave, so YIN's first dip (0.36) missed the 0.35 clarity limit. A sample the game played as a melody (3+ pitches over 3+ semitones, `SnesRip.Melodic`) now takes its period at clarity 0.5 (`RecRoot.Estimate(brr, loop, clear)`, root how `yin-weak`). FL's key now plays the game's note (-2.7 cents, was 22 semitones off).
- **High samples a semitone flat** (SMW #2, a 12-sample period read as 12.85 by the half-sample lags): a looping sample's pitch is locked to the loop (`SnesRip.LoopLocked`: 32000 k / L for the k nearest YIN within 8 % whose harmonics hold 60 % of the loop's energy; root how `+loop`). SMW #2's FL key was +100 cents off, now right.
- **The most played sample of Super Buster Bros. could not be ripped** ("no sample in slot 2"): it has blocks with shift 13-15, which the Runaway list takes for garbage. `SpcSnapshot.SampleAt` (the rip only) accepts them for a slot the game keyed; the S-DSP plays them as 0 / -2048, and so do the sampler and `bn2preset.py`.

The `rip` check's own blind spots, fixed (each made a correct rip fail, or let a wrong one pass): notes a driver ends with GAIN 0 (Cybernator) are compared only while they sound; an echoed note right after its voice's previous one is avoided, and where none is lone the spectrum is information and the waveform (0.95) or spectrum (0.97) must match; notes longer than the 2 s compared get no release tail; a deliberate bug that renders the same samples at the game's key, or moves the tuning under 5 cents with an equivalent envelope, is "no difference", not a miss; a mutant that lost the root is played at the key the game's note measures (it was played at its own claim); new checks for the attack (first 0.1 s of ENVX), the balance and the echo against the game's notes counted in the check (they caught 'game notes ignored' where the long-note average hid a 25 ms attack). `--survey` lists every sample heard and, per voice, the samples and key ranges (looking for key-split instruments).

Result: `rip` PASS on all five games with `--dll` (fresh instance, project reopened elsewhere bit-identical, the DLL's own rip = the headless one). No clean key-split instrument was found in 13 games' first 30 s (Ys IV's voices 2/3 split #2 / #3 at E5 with different envelopes is the nearest); each sample of it rips and plays its own range right, a zoned preset is still I2.

~~Not changed, for the user: a rip keeps the game's pan~~ (half the rips are panned: Ys IV #3 127/0, SMW #2 0/127, Zelda #17 12/127). **Answered 2026-12-03 (section 9 question 7): every new rip is centred**; see 8f.

Album against FL (crstl MIDI ch 3 = FL rack 6, 48 notes, a ripped preset in a fresh PRE-SNES instance at Volume 1000 vs the ROM's capture): pitch within 1 cent on every note (Ys IV #6, SMW #1); level `"preset"` -1.0 to -1.3 dB under the FL instance, `"match"` (the default) follows the SF2 sound it replaces (-5.4 dB here).

---
## 8d. Build status: I1 + I3, plugin side (branch `snes-instr-i1`, 2026-12-03; merged into one implementation, see 8e)

What is built (all paths under `Plugin/`):

- **Format** (`Presets/PresetFile.cs`): `root`, `rip`, `userTags`, `library` (favourite, rating) in the header, written only when present, so an older preset's bytes do not change on a rewrite. **XMD1 mirror blob**: the same fields as their own JSON blob, because an older plugin rewrites the header on a rename (dropping unknown keys) but keeps unknown blobs byte for byte; a reader that finds no fields in the header takes them from XMD1. `GRC1` (game recipes) and `CAP1` (captured note) beside NOTE: a rip with zones moves NOTE v1 / v4-5 aside; GRC1 is written **only when NOTE is busy** with something else (zones), so a plain recipe preset stays NOTE v1 and old plugins still play its voices.
- **Listen window** (`Game.cs`, `SpcSnapshot.ListenNotes`): the snapshot carries the last 20 s of per-note recipes from the existing SPC write log (no new hook). **Heard-slot listing** (`SpcSnapshot.Instruments`): slots past a directory gap that a DSP voice, a recipe or a listen note used are listed (A Link to the Past's samples 10 and 13 were missing).
- **Rip planner** (`Presets/PresetRip.cs`): envelope = the most common in the window, else the voice holding it at the freeze, else the organ default said in words; root = YIN + the game notes' cents grid (concentration >= 0.8), octave fixed so the median played key sits in 24..108; no pitch = drum (tag `drum`, C5); a **software direct-GAIN ramp** becomes a one-zone NOTE v6 with 1 ms ticks (24 nodes max, release [64, 0] over 8 ticks); name = the tree's name, else `<game> <drum|bass|lead|pluck> <note>`. Tuning baked so FL key K sounds concert K.
- **Rip dialog** (`Ui/InstrumentsPanel.cs`, ids 1500-1508): Send to Presets on a SNES sample opens it (title, name, root with source and **- oct / + oct**, envelope source, duplicate line, tags, folder, **Audition** at the root key, **Save**, **Save and load here**, Cancel). **Runaway tree "Save as preset"** (`Bn2Editor.Tree.cs`, id 1800): the picked SNES sample row goes to the Instruments view's rip dialog under the tree's name.
- **Library** (`PresetLibrary.cs`, `Presets/PresetStore.cs`, `Ui/PresetsPanel.cs` ids 1700-1709): extra **read-only roots** (`BROKENNES_PRESETS_EXTRA`, `;`-separated, plus the remembered `PresetRoots` setting; the Folders button adds/removes one), never written (rename, delete, tags refused; **Copy in** copies a row into the library); **user tags** (Tags... edits them in the file; search covers them); **audition at any key** (< key >, FL names, C5 = 60; zones play through their zone); **Dups** filter (same samples = SampleKey of BRR fingerprints; same sound = SoundKey; same + variant listed, the kept one first); **drop-in** (`Ui/DropIn.cs`: `DragAcceptFiles` + `WM_DROPFILES`; a dropped `.bn2preset` loads here and lands in the library once); **Export all...** and **Drag out** (above).
- **Dedup definition**: "19 distinct instruments" in the user's 51-file library = 13 SNES distinct (sample + sound) + 6 Wario's Woods presets, which are NES (counted one each).
- **Not built (left for I2)**: the zone suggester and the key strip (3.2), kits, NOTE v7 (hardware envelope per zone), the "merge duplicates" cleanup pass, favourite/rating UI, folder move, sort options.

Findings: no game on this PC ramps GAIN in software in the first 60 s (SMW) / 150 s (ALttP) (`FruityHost rip-scan`), so test 3 uses a made-up driver log checked against a real `DSP_SFC`'s ENVX. There is no Wario's Woods SNES ROM on the PC.

Tests (headless, scratch libraries only; the user's `%APPDATA%` library is never touched):

| # | Where | Result | Deliberate bug caught |
|---|---|---|---|
| 1 root | `FruityHost rip-test` (SMW, ALttP) | every played sample within 50 cents of concert at its key | 20 octave off, 21 tuning not baked |
| 2 envelope | `rip-test` | 12 samples judged, 7 not held at the freeze | 19 window ignored |
| 3 ramp | `rip-test` (made-up log vs real DSP ENVX) | worst 1.6 % over 1 s | 22 ramp dropped |
| 5 format | `rip-test` format (XMD1, old-plugin rename simulated) + `selftest --only instr-compat` on the **11-30 DLL** (sha256 c149435c...) and on this build: 7 new-format presets (2 made-up incl. a v6 ramp zone, 5 real rips from `BROKENNES_INSTR_RIPS`) load, hold the same bytes, play, and survive project save -> load -> save byte for byte | PASS on both DLLs | 27 extras dropped; 28 format number bumped (the old DLL refuses: "made by a newer BrokenNes2") |
| 6 dedup | `rip-test` dedup on a **copy** of the user's 51 files | 19 distinct, 16 sample sets, 8 groups (25 same, 10 variants) | 23 byte identity |
| 7 drop + roots | `selftest --only instr` | read-only root listed + protected, drop loads + kept once, text file refused, Dups, Tags..., Export all (4 files, smpl chunk), Drag out carries 4 files, tree Save as preset -> rip dialog -> + oct -> Save | 26 drop ignored, 24 read-only writable, UI 1<<28 no rip dialog |
| export | `rip-test` export | .wav smpl unity/loop = the preset's | 25 loop dropped |

Regression on this build: `selftest` presets, imodel-ui, ui, ui-proof, layout, editor, inject, extract, runaway-snes, record: all pass except the two known on main too (presets' "SNES tuning is not set on the engine" mutant missed; record's SMW replay not run, no ROM at X:). `preset-test`: same one missed mutant as main.

**Merge note:** resolved in 8e (branch `snes-instr-combined`): one implementation. Where 8d and 8e differ (the listen window is 30 s, not 20 s; the octave ceiling is key 120, not 108), 8e is current.

## 8e. Build status: ONE implementation (branch `snes-instr-combined`, 2026-12-03)

Main's first build (8b/8c: `Instruments/SnesRip.cs`, `FruityHost rip`, verified against the game's real output) and the I1 + I3 build (8d) are now one code path per job. Which side won, and why:

| Job | Winner | Why |
|---|---|---|
| Rip planner (root, envelope, tuning) | main's `SnesRip.Analyse`, with I1's extras folded in | verified note by note against the game's real output on 5 games. Added from I1: the short-loop harmonic snap (after main's `LoopLocked`), the driver offset only with >= 3 distinct pitches, the octave rule, the user's root (dialog - oct / + oct), the software GAIN ramp (one-zone NOTE v6). `PresetRip.Plan` is now a thin adapter over it. |
| Listen window | main's (30 s, `SpcRecipes.ListenWindowSeconds`) | one window: `SpcSnapshot.ListenNotes`; `Uses` is derived from it, else from the game voices after a reopen (main). |
| Preset building | I1's `PresetRip.Apply` | it keeps the user's edits (fields into the clean instrument, user ops replayed). Main's `MakePreset` builds a template and then calls the same Apply. |
| Duplicates | I1's `PresetPrint` (SampleKey + SoundKey) | covers zones and every field; checked on the user's 51 files (19 distinct). Main's Identity is removed; `PresetStore.Twin` / `Variants` use the same keys. The direct rip (hook 1200) refuses a twin; the dialog warns and lets the user save. |
| Header format | the union | `root` {midi, hz, how, confidence}, `rip` {game, romSha1, frame, srcn[], aram[] ints, brrSha1[], driver, listenSeconds, notes, envelope, playedLo/Hi, gameVol [l, r] (2026-12-03, optional: the game's balance of a centred rip)}. `brrSha1` = the plain SHA-1 of the BRR bytes (main's), because the album pins that. The reader also takes both first builds' shapes (aram "$hex", listenFrames, a drum root with no midi). |
| Sample listing | I1's heard-slot listing + main's `SampleAt` on `TryParseHeard` | ALttP's directory gaps (I1) and shift 13-15 samples (main) both list. |
| Rip UI | I1's dialog | the Runaway tree's Save as preset (1800) now also takes a game voice's row (main's feature) and opens the dialog. |
| Send to Presets / Add | I1's | keeps the name the user typed. |

One change made during the merge: the octave rule's ceiling moved from key 108 to 120. With 108, Super Mario World's high bell (sample 2, really played around key 108) was moved down an octave and `FruityHost rip --dll` failed (+1200 cents at key 108). Now it lands at 0.0 cents.

Tests on this branch (scratch folders only):

| Check | Result | Deliberate bugs |
|---|---|---|
| `FruityHost rip <rom> --dll` on Cybernator, Super Buster Bros., Ys IV, SMW, ALttP | all 5 PASS (22 instruments, 10 warnings for information: software envelopes, driver bends, echo) | per sample: octave off and tuning not baked caught on every pitched sample; game notes ignored caught where audible |
| `rip-test` (copy of the user's 51 presets) | root, envelope, ramp, format, export, readonly-root, dedup all PASS | 19, 20, 21, 22, 23, 24, 25, 27, 29 caught |
| `rip-scan` (Cybernator) | runs | - |
| `selftest --only instr-compat` with `BROKENNES_INSTR_LIBS` = copies of the user's 51 + the album's 158 presets | PASS on the 11-30 DLL and on this build; the per-file reports (checksum + played-sample hash) of the two DLLs are identical for all 209 files | 28 format number bumped |
| `selftest` instr, runaway-snes, imodel-ui, editor, ui, ui-proof, layout | PASS | instr: no rip dialog, drop ignored, read-only writable caught |
| `selftest` presets / `preset-test` | the one missed mutant known on main too ("SNES tuning is not set on the engine") | - |
| Desktop + Workshop build | 0 errors | - |

Left: I2 (zone suggester, key strip, kits, NOTE v7), the "merge duplicates" pass, and the open questions in 9.

Independent check of the merge (2026-12-03, scratch only): the tests above re-run with the same results; old 11-30 DLL loads rips of 4 more games; 17 rips exported and checked by a separate BRR decoder (.wav = the S-DSP decode, smpl loop and root, .brr SHA-1 = the album reader's); export -> import twice -> one copy. New games with `rip --dll`: Out to Lunch and Knights of the Round PASS; Lemmings 2 (one-shot hits: the sample's period is not the note the game plays, a 14-semitone miss on #2) and Radical Rex (#5: the key check's spectral cents disagree with its own Hz reading; #20 drum waveform) fail the same way on main. Fixed: `SnesInstruments` keeps `ListenSeconds` through an edit; `rip` says NOT RUN (exit 2) when the game keyed no sample (Dragon Quest 5 at 1800 and 5400 frames). Gaps: the octave rule never fires on any tested game (switching it off passes every check); a hardware-curve GAIN ramp (Out to Lunch) is not measured, so those rips keep the first GAIN value (31-61 % envelope difference, said as warnings).

## 8f. Centred rips (2026-12-03, branch snes-rip-centre)

The user, asked whether ripped instruments keep the game's left / right balance: "centre them, i can pan in fl".

- **Every NEW rip is saved centred**: `vol.l` = `vol.r` = the louder side's magnitude (`SnesRip.Centre`; at most 127), so a hard-left or right-only sample is not quieter. A surround / negative volume is centred on its magnitude and loses its phase inversion (positive both). The software-GAIN ramp's zone block (NOTE v6 `VolL/VolR`) is centred the same way.
- All rip paths go through it: the Runaway tree's Save as preset and the rip dialog (`PresetRip.Apply`), Send to Presets for a SNES sample (also `PresetRip.Apply`; a sample the game was not heard with has its copy's own weights centred, e.g. 40 / -100 -> 100 / 100), the direct rip (`SnesRip.MakePreset`, hook 1200) and FruityHost `rip` / `rip-test`. A user's own weight edit in the Instruments tab replays on top (it wins), as every other edit.
- The game's balance is kept for reference only: header `rip.gameVol` [left, right] (weights of 127 for the louder side, signs kept; optional, written only by a centred rip, read back by old DLLs as an unknown field), a line in the preset's notes ("Balance: centred (game: 0/127)."), and the rip dialog's envelope row ("Balance centred (game: L/R)"; `RipText` field 5).
- **Existing presets are never rewritten**; loading them is unchanged. A centred rip of a sample already in the library uncentred is a **variant** (the weights are part of the sound key), not a duplicate.
- Checks: `rip` (balance = centred at the louder level and `gameVol` = the game's most common, counted in the check; the DLL's own rip the same; deliberate bug `SnesRip.Mutant` 7 "keeps game pan" caught on every panned sample), `rip-test` `balance` (every heard sample of SMW and ALttP through Send to Presets and the direct rip, the unheard 40 / -100 copy; PresetMutants 30 caught), `format` (gameVol survives the file).

## 8g. The instrument library: key zones + duplicates (branch `snes-instr-lib`, 2026-12-05)

The user (2026-12-05): "start the instrument library now, add to the list megaman x, megaman x2, doom, super bomberman and wwf". Interview picks: key zones "Auto, editable"; duplicates "Detect and ask"; rips local only (`C:/BrokenNes-work/fl-archive`).

- **Key-zone suggester** (`Presets/ZoneSuggest.cs`): from the listening window, the samples played on a voice that also played the ripped one, with the same envelope, melodic (a root or 2+ pitches), in their own memory, over a non-overlapping key range, and **switching back and forth with it at least twice** (next note within 2 s: one musical part, not a new song on the same voice). Ordered by median key; splits halfway between neighbours; outer zones to 0 / 127. Real games: Super Mario World gives two splits (#8 under #3, #8 under #0: 142/142 and 135/135 game notes in their own zone, 0.3 cents); DKC2, Mega Man X give none (their voices change instrument, they do not split one).
- **Zoned preset** (`ZoneSuggest.Build`): NOTE v6 (no new format). The ripped sample is the instrument's own; the other zones carry their BRR bytes at the game's address; per zone the pitch at key 60 from that sample's own rip (tuning baked), the hardware ADSR/GAIN as 1 ms envelope nodes simulated from the S-DSP rules (`DspEnv`; worst 2.4 % vs a real S-DSP's ENVX over 1.5 s), or the software ramp. Rip details list every zone's SRCN / address / BRR SHA-1; tag `zones`. Older DLLs: v6 is read since 2026-11-29; a reader without it plays the plain instrument (simulated in `lib-test`; the 11-30 DLL passes `instr-compat` with a made-up zoned rip + 2 SMW zoned rips).
- **Rip dialog** (`Ui/InstrumentsPanel.cs`): a key strip (ids 1550+ zone bands: click = next sample heard on the voice, double click = remove; 1510+ split handles: drag); Save checks the library (`LibraryDup.Find`: SampleKey = BRR + loop hashed, SoundKey = envelope/root/zones; main + read-only roots, re-listed at the check) and, on a match, asks: **Use existing** (1509: nothing written, loads the library's one for "Save and load here") / **Save as new variant** (1590: written, user tag `variant`). Text fields 21 (zones) / 22 (question). Hook 313: a made-up listening window (tests).
- **Headless**: `FruityHost rip <rom> --out <lib> [--dup use|variant] [--zones]` reports duplicates (same / variant, existing name, action) in the output and `--json` (`duplicates`, `zoned`).
- **Checks**: `FruityHost lib-test` (zones, zone-build, dedup; deliberate bugs ZoneSuggest.Mutant 1 split at lowest key, 2 zone pitch ignores tuning, 3 zone envelope dropped, PresetMutants 31 DupNotAsked: all caught); `selftest --only instr` (+ key strip with a real drag saved, the question, Use existing, Save as new variant; PresetMutants 32 ZonesNotSuggested, 33 ZoneEditsDropped, 31 caught).
- **Not built**: kits ("Rip as kit"), NOTE v7, the zone strip's audition per key, a "merge duplicates" pass.

## 9. Open questions for the user (one at a time)

1. **Edit loop**: after you rework a song in FL 2026, should the ROM be built from that FL 2026 project (notes, tempo, levels and instruments), or do you keep writing notes in the FL 10 projects and use FL 2026 only to choose instruments? (The design supports both per track; the answer sets what is built first.)
   **Answered 2026-12-03:** "build from the fl 2026 project. i dont use fl10 anymore". The ROM is built from the user's FL 2026 project (notes, tempo, levels, instruments). The FL 10 projects are only the historical starting point; "whole song from FL 2026" (6.1) is the main path, "instruments only" a side mode.
2. **Zones**: when a game plays one instrument over several samples, should the rip build the zoned preset by itself (you can still drag the splits), or should you pick the samples and key ranges by hand every time?
3. **First rip targets**: which games do you want to rip from first? On this PC: Super Mario World, A Link to the Past, Wario's Woods.
4. **Album instruments**: should a ripped preset replace an instrument for one track only, or become an album-wide instrument (every track using that MT-32 program gets it)?
5. **Your current library**: may the "merge duplicates" pass propose cleaning your 51 SMW recording presets down to the distinct instruments (you confirm each)?
6. **ROM with game samples**: confirm that the local album ROM may contain samples ripped from commercial games, knowing that ROM then must not be published or shared.
7. **Pan**: should ripped instruments keep the game's left / right balance (half the rips are panned)?
   **Answered 2026-12-03:** "centre them, i can pan in fl". Every new rip is centred at the louder side's level; the game's balance stays in the rip details (8f).

---

## 10. Self-critique (and what was changed above because of it)

- **The rip's envelope and root came from one frozen moment.** First draft reused the freeze; a game's instrument is often silent at the freeze. Fixed: the key-on ring (3.1) and game-notes root (2.2), with the default said in words when the ring has nothing.
- **NOTE could not hold zones and recipes together.** First draft added a NOTE v7 "container". That would make every new preset unplayable as zones on the installed plugin. Fixed: zones stay v6 when they can (IT nodes), v7 only adds the hardware-envelope case, and recipes / captured note move to new blobs that old readers keep (2.3).
- **Re-encoding a ripped BRR is lossy.** Fixed: passthrough with a byte check (5.2, test 8).
- **The `_bn2` projects lost the MIDI channel of each part** when MIDI Out was replaced, so a reader could not know which channel is which part. Fixed: the parts sidecar (6.2 point 5), matched by name, then index; added / deleted channels defined.
- **A library preset can change or vanish under the album build** and the ROM would silently change. Fixed: the fragment records `brrSha1` and the build fails loudly (5.1), per the no-silent-fallbacks rule.
- **Copyright**: an `instruments` map pointing at a preset could tempt copying the file into the repo. Fixed: the repo keeps paths and hashes only; tests use a scratch library; the ROM question goes to the user (9.6).
- **The survey's flattened-envelope mutant scored like the real capture** on SNES (short notes that end when the capture ends). Fixed: every test has a mutant it must catch, and test 3 holds notes past 1 s.
- **flpsong's two bugs** would hit the FL 2026 path first (the drum channel). Fixed: they are phase F1's first item, with the five affected projects as tests.
- **Tempo automation** was a reader caveat; a real rework will change tempo. Added to F1 with test 11.
- **Read-only album presets** would not show in other projects. Fixed: extra library roots (4).
- **Remaining risks, not fixed by design:** a driver that changes SRCN mid-note (the ring sees it; the rip keeps the key-on sample only and says so); real FL 2026 format details only a real save will show; whether FL 2026 delivers WM_DROPFILES to a plugin window (fallback: the existing Import button); SNESMOD's sound RAM fitting several large game samples (the build's budget check reports it; the user chooses what to drop).

## Rip gate (2026-12-05): is a ripped instrument the right one, or a glitch?

`tools/instrlib/rip_gate.py <library> --rom-dir <snes roms> --work <rip work dir> [--plant] [--apply] [--json out]` (tests: `tools/instrlib/test_rip_gate.py`, 24 tests + 11 deliberate bugs, each caught). Every preset must pass:

- **HEARD**: the preset's envelope (S-DSP rates simulated) and weights make a sound above 3 % for 30 ms (10 ms for a no-pitch drum); ADSR off + GAIN direct 0 (`00 00 00`), a decreasing GAIN from silence, both weights 0, or a silent sample = rejected. The rip itself now flags these too (`FruityHost rip`: `silent_envelope` in the report and a FAIL line, `SelfTest.SilentEnvelope`).
- **SANE**: whole 9-byte blocks, END only on the last block, loop pointer on a block inside the sample, no 16-bit overflow / 15-bit wrap noise, not constant / DC, not white-noise static unless a drum, at least 4 blocks when it does not loop. Two hardware tricks pass only when Mesen proves the game plays those exact bytes: shift 13-15 blocks (ALttP #3) and overflow noise on a no-pitch drum (FF6 #4).
- **CROSS**: Mesen 2 (headless `--testRunner`, `tools/instrlib/mesen_keys.py`, the SNES_Album_dev `mesen_dsp_check.py` approach) plays the ROM with the rip's own `--pad` to the rip's frame; in the rip's 30 s window it must key the preset's SRCN (or the same bytes from another slot) with the same BRR (SHA-1 at the end, or FNV-1a hashed at the key-on, for a sample replaced later), and the game's voices must drive ENVX above 64. Stock SNES chip only.
- **KIND**: drum (no pitch, noise spectrum, short one-shot), sfx (the game keys it off any semitone grid: pitch-varied effects), melodic (the rest).

Kept presets move to `<game>/<kind>/`, failures to `rejected/<game>/` with `<name>.reason.txt` (never deleted). `--plant` writes five valid-file garbage controls (GAIN 0, overflow noise, DC, loop outside, a glitch slot the game never keys) that must all be rejected (exit 1 otherwise). `tools/instrlib/mkindex.py` writes INDEX.md (kept by kind, rejected with reasons, the rip windows with reused zoned files named by their file). `FruityHost preset-read <files>` runs PresetFile.Read on files (the controls and root fixes are proven loadable with it).
