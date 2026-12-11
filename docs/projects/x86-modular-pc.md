# Modular x86 PC (386 / 486 / Pentium MMX 166, video card range, Windows 98)

User request 2026-11-15: keep the x86 PC modular (a 386, a 486, a Pentium MMX 166 CPU; a small range of video cards),
add what Windows 98 needs, then climb efficiency until a Pentium MMX 166 + S3 runs at 200% real time on the user's PC.

State on main (ca65ed52): `Windows/NesEmulator/x86/` has the tiny386-derived 386/486 core (`I386*.cs`, `gen` 3/4,
paging, V86) with our block JIT (`I386.Jit.cs`), `PcMachine` with 16 MB `DefaultMemory`, VGA via `Vga` + `IVgaPicture`
(Bochs20Vga / Dosbox072Vga) and PcemCga, sound via `IPcSoundCard`, disks via HLE BIOS INT 13 only.

## 1. Machine config

One immutable record, `PcConfig`, built by presets and editable in the desktop app:

```
PcConfig { CpuModel, ClockKHz, RamMB, Video, Sound[], Storage (Int13Hle | Ide), Bus (Isa | Pci430TX) }   // BIOS is always ours; features switch on with the devices
```

* Presets: `DOS-386` (386DX-33, 4 MB, VGA, ISA, HLE BIOS) = today's default behaviour, `DOS-486` (486DX2-66, 16 MB, ET4000),
  `Win98-P166` (Pentium MMX 166, 64 MB, S3 Trio64, i430TX PCI, IDE + ATAPI, SB16-compatible later, our BIOS with the Win98 feature set).
* The current default config stays byte-identical (battery goldens unchanged): new devices are only built when the config asks.
* Desktop: an "x86 machine" submenu in the core menus (catalog style, short labels), changes apply on reset.
* Save states: the config is serialized first (versioned block); a state loads only into the same config,
  mismatch is a visible error (no silent fallback). Old states without the block load as `DOS-386`/current default.
* `PcMachine` becomes a composition root: `PcMachine(PcConfig)` wires CPU, memory, bus, devices; ports and MMIO
  register through one `IoMap`/`MmioMap` so cards plug in without `PcMachine` knowing their internals.

## 2. CPU models

One core, a `CpuModel` descriptor, no forks:

| Model | gen | FPU | Cache | CPUID | Extras |
|---|---|---|---|---|---|
| 386DX | 3 | optional 387 (off) | none | no | AC flag absent |
| 486DX / DX2 / DX4 | 4 | on | 8 KB modelled as timing only | DX4/late SL: yes | AC flag, BSWAP, CMPXCHG, XADD, INVD/WBINVD, INVLPG |
| Pentium MMX 166 | 5 | on | timing only | yes (family 5 model 4, MMX bit) | RDTSC, CMPXCHG8B, RDMSR/WRMSR (TSC, few safe MSRs), CR4 (PSE, TSD, VME/PVI minimal), MMX regs aliased on FPU stack |

* Feature checks are flags on the descriptor (`HasCpuid`, `HasMmx`, ...) read once into readonly fields so the
  interpreter and JIT specialise without per-op branches; invalid opcodes on a lower model raise #UD exactly.
* MMX: 57 instructions in a new `I386.Mmx.cs` partial, sharing the FPU register file (EMMS/tag semantics).
* Timing: cycles-per-instruction tables per gen (386 / 486 / P5 approx). P5 pairing is NOT modelled; a flat
  per-class cost calibrated so that TopBench/Dhrystone land near real-machine scores. RDTSC = cycle counter scaled
  to ClockKHz, so Windows 98 and games that calibrate on the TSC see a believable 166 MHz.
* Validation: test386 + SingleStepTests 80386 per gen (from the x86-tests lane), plus a CPUID/feature table test.

## 3. Video cards

Common `IPcVideoCard`: ports, legacy A0000 window, optional linear framebuffer (MMIO), optional option ROM,
optional PCI config space, `Render(into frame)`, Save/Load. The current VGA implementations become the base adapter.

* `VGA` (current, default for DOS presets; Bochs20/Dosbox072 pictures unchanged).
* `Tseng ET4000AX` (ISA, SVGA banked modes, very good DOS compatibility, Win98 driver built in).
* `S3 Trio64` (PCI, LFB, 2D accel: BitBLT, rect fill, line, hardware cursor; Win98 built-in S3 driver; VBE 2.0 via its
  BIOS for DOS games). This is the Win98 target card.
* Cirrus GD5446 deferred (second PCI card only if S3 proves hard).
* Shared SVGA render path: 8/15/16/24/32 bpp linear scanout with dirty-line tracking, palette cache.

## 4. Storage, RAM, BIOS

* IDE: `Ide.cs` with primary (1F0-1F7/3F6, IRQ14) and secondary (170/376, IRQ15) channels, ATA PIO + multi-sector,
  LBA28, IDENTIFY; ATAPI CD-ROM on the secondary master reading ISO files (READ(10/12), TOC, mode sense, media change).
  Bus-master DMA (PIIX4) later, only if PIO is a measured bottleneck. HLE INT 13 stays for the DOS presets.
* RAM: config 4-128 MB, Win98 preset 64 MB; CMOS + E820 report it. Memory stays one flat array.
* PCI: i430TX/PIIX4-style host bridge + ISA bridge + IDE function, config mechanism #1 (CF8/CFC), PCI IRQ routing.
* BIOS decision (user, 2026-11-15): no MIT PC BIOS that boots Windows 98 exists (SeaBIOS is LGPL-3, b-dmitry1/BIOS is
  an 8 KB embedded BIOS), so we EXTEND OUR OWN C# BIOS (`PcMachine.Bios.cs`). No SeaBIOS or other BIOS download.
  Video BIOS (INT 10h + VBE) is also ours, per card. Features, in build order (each gated on the config, so the DOS default
  stays byte-identical):
  1. Real 64 KB ROM image at F0000 (+ C0000 video ROM area) with stubs that trap to C# (the current `_special` pattern),
     correct BDA/EBDA (EBDA at 9FC00, 40:0E), equipment word, POST order: CPU/RAM size -> PIC/PIT/DMA -> video -> disks -> boot.
  2. INT 15h memory: E801, 88h (up to 64 MB), E820 map (0-9FC00 RAM, EBDA/ROM reserved, 1 MB-top RAM, ACPI area if any),
     C0h config table, A20 (port 92 + 2401-2403), 87h block move, 89h (rare).
  3. ATA in the BIOS: detect drives via IDENTIFY on the real `Ide` device, translate CHS (LBA-assist), fill the fixed-disk
     parameter table (INT 41/46) and BDA 40:75; INT 13h 00-15h through the controller (no more image-direct HLE on IDE configs);
     INT 13h extensions 41h-48h (EDD 3.0: extended read/write/verify/seek, 48h drive params with DPTE). Win98 setup needs
     these for >8 GB and for its real-mode stage.
  4. El Torito boot (INT 13h 4Ah-4Dh, no-emulation and floppy-emulation) from the ATAPI CD, boot order CD/HDD/floppy in CMOS.
  5. PCI BIOS (INT 1Ah B1xx: present, find device/class, read/write config, get IRQ routing $PIR table) + the 32-bit
     BIOS32 service directory ("_32_" at E0000-FFFFF) and $PIR table; POST assigns PCI BARs and IRQs (S3 LFB, IDE).
  6. APM 1.2 (INT 15h 53xx, real + 16/32-bit protected-mode interface) so Win98 can power off; idle call = HLT.
  7. PnP BIOS ("$PnP" header, functions 00-02 for system device nodes: PIC, PIT, RTC, KBC, DMA, COM/LPT if present):
     Windows 98 uses it to enumerate legacy devices. ACPI only if Win98 setup proves it needs it (it does not on
     pre-1999 machines; we stay APM + PnP, so Win98 installs the "Standard PC / Plug and Play BIOS" HAL).
  8. Shadow/keyboard/serial polish (INT 14h, INT 17h stubs, INT 16h 10h-12h extended keys, F000:FFF5 date, model byte FC).
  Video BIOS per card: VGA = today's INT 10h; ET4000 = its extended modes 2Dh-38h + VBE 1.2 banked;
  S3 Trio64 = INT 10h + VBE 2.0 (4F00-4F0A, LFB, protected-mode interface 4F0A) via a C0000 option ROM image we generate,
  PCI ROM header so Windows sees a real option ROM. Nothing downloaded.
* Windows 98 media: only from the user. Never downloaded.

Disk identity (2026-12-11): a state names its disks by a hash of the whole image, p256 now, the plain SHA-256 in states from before 2026-11-21.
IMAGE.p256 beside an image over 64 MB keeps the hashes made of it (p256 or "-", `sha1:`, `id:` = volume, file id and NTFS change time, `sha256:`).
The SHA-256 counts only while `id:` is the file's own stamp: any write moves the change time, also with the last-write time put back. An `id:` of the same file with
another change time voids the whole sidecar (p256 and SHA-1 too); a sidecar copied beside a copied image keeps its p256 and SHA-1 on size + time +
samples, as before. The hashes of an image inside the asset library are kept in %LOCALAPPDATA%\BrokenNes\diskhash instead (the library is never written). Measured on the i7-8700 dev PC, AoE st_a23 (C: 1 GB + D: 2 GB, SHA-256 names): state load
7.3-12.9 s before (every time), 4.9 s the first time (both disks hashed side by side), 0.12-0.18 s after. (A state that
matched no disk could also end in "was closed and is read again", from a disk whose machine had ended, instead of the refusal: fixed.) Test: Workshop `--diskhashtest` (in UAT/battery.ps1).

## 5. Speed plan

* Metric: `--x86bench <config> <workload> <seconds>` reports emulated cycles / (ClockKHz * wall seconds) = % real time,
  plus host ms per frame split by CPU / video / devices. Run on the user's main PC (the 200% target machine);
  fleet boxes for regression only (relative numbers).
* Workloads: Dhrystone, TopBench, Doom timedemo (when the user gives a Doom WAD... shareware is redistributable but still
  counts as a download needing approval), Quake timedemo, FreeDOS boot, later Win98 boot-to-desktop time.
* Expected biggest wins, in order:
  1. JIT coverage: compile the 32-bit protected/paged path (today the hot Win98 path), flags lazily, block linking,
     invalidation by 4 KB page write bitmap.
  2. Memory fast paths: software TLB (page -> host offset) with RAM/ROM/MMIO tag, so plain RAM accesses are one lookup;
     unaligned split only at page edges.
  3. Video: LFB writes go straight to RAM with a dirty bitmap, render only dirty lines; planar VGA write-mode fast paths;
     S3 accel ops as tight loops.
  4. Interrupts/timers: event scheduler (next-event cycle) instead of polling PIT/PIC/devices per block; batched
     device catch-up on port access.
  5. FPU/MMX: double-precision fast path (80-bit only where a test needs it), MMX as ulong ops.
* Target: Pentium MMX 166 + S3 Trio64 + 64 MB at >= 200% real time in Quake timedemo and Win98 desktop use;
  climb with the playtest checkpoint rule (report each step, hand a build at "near 200%").
* Guard: battery goldens + a frame-hash per DOS game on the default config after every speed commit.

## 6. Test plan

1. Per CPU model: test386, SingleStepTests 80386 (and 8088 for real mode), CPUID/feature table, MMX unit vectors (own).
2. Devices: IDE IDENTIFY/read/write tests via FreeDOS `fdisk`/`format`, ATAPI with a FreeDOS CD driver and an
   ISO we build ourselves; VBE modes via a small own test COM; S3 accel vs a software reference.
3. DOS games on every preset: existing Vaults DOS, Super VRUN DOS, catalog games; default preset frame-hash identical.
4. FreeDOS install from ISO (El Torito) onto an IDE image under our BIOS (dry run of the Win98 path).
5. Windows 98 SE setup from the user's ISO -> boot to desktop -> S3 driver at 800x600x16 -> timing/benchmarks.

## Phases

M1 PcConfig + IoMap + save-state block (no behaviour change) · M2 CPU models (486 FPU/CPUID, Pentium + MMX) ·
M3 IDE + ATAPI + RAM · M4 PCI + our BIOS Win98 features (E820, INT 13 ext, El Torito, PCI BIOS, APM, PnP) · M5 ET4000 + S3 Trio64 + VBE ·
M6 speed climb to 200% · M7 Windows 98 with the user's media.

## Status (2026-11-15, integration branch x86-integ)

Landed together: x86-modular (this plan), x86-machine (PcConfig, IDE/ATAPI, El Torito, BIOS IDE extensions), x86-cpu
(CpuModel presets 386DX..P55C, full x87, MMX, CPUID/MSR/TSC), x86-video (S3 Trio64 + our own VBE 2.0 BIOS), x86-speed
(`--x86speed` harness, profiling hooks). Default machine unchanged (goldens identical, x86 PC 9/9).

Done: M1, M2 (timing not calibrated), M3 (no DOS driver test of the ATA ports yet), M5 S3 only (no ET4000/Cirrus).
Open: M4 PCI bus (CF8/CFC) + PCI BIOS/$PIR/BIOS32, APM, PnP, bus-master DMA; desktop-app machine/CPU/video menu;
test386 stops at POST 0Bh on every model (pre-existing core bug); M6 speed climb not started; M7 needs the user's Win98 SE ISO.

Speed baseline (i7-8700, shared, +-2x noise), % real time: P55C+S3 dhry 25-28, bench32 14-22, v13 37, vlfb 89;
LEGACY dhry 63-69. Target 200% = ~302 M instr/s real code; 8-15x short. Biggest items: JIT is off under paging
(Win98 would be interpreted, ~13% of a P166), slow background block-compile install, uncompiled REP string ops / 16-bit
forms (~34%), blocks ending at CALL/RET and page edges.

## Status r2 (2026-11-15, branch x86-r2)

M4 BIOS (our C# BIOS, `PcMachine.Pci.cs`, only on a `Bus = Pci430TX` config: the Win98-P166 preset): PCI bus 0 via CF8h/CFCh
(i430TX 8086:7100 at 00.0, PIIX4 ISA 8086:7110 at 07.0 with PIRQ router 60h-63h + ELCR 4D0h/4D1h + CF9h reset, PIIX4 IDE 8086:7111
at 07.1 legacy mode, S3 Trio64 at 09.0 with INTA# -> PIRQA -> IRQ 11), PCI BIOS 2.10 (INT 1Ah B101-B10F incl. routing options 0Eh),
BIOS32 directory + "$PCI" 32-bit entry, $PIR table, APM 1.2 (INT 15h 53xx, 16/32-bit PM connect, idle = HLT, set-power-state off stops
the machine), PnP BIOS 1.0 ($PnP, functions 00/01/02/40, nine system device nodes). PM entry points trap through ports E1h-E4h + RETF.
E820 and INT 13h 41h-48h were already in. Tests: `Workshop --x86pci` (in the battery). Desktop: Console > x86 machine (Classic,
DOS 386DX-33, DOS 486DX2-66, Win98 Pentium MMX 166 + S3 + PCI); config key `PcMachine`, a change restarts a running x86 game.
