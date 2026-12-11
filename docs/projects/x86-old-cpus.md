# x86 old CPUs: 8088 / 8086 / 286, the MHz picker and the turbo button (lane x86old, 2026-12-10)

User, 2026-12-10: "does x86 have what is needed to reconfigure the cpu so that we can have old games at realtime?" then
"yes, include the x86 8088/286 lane too". Old DOS games time themselves by the CPU (delay loops, no PIT); they need the
real chip at its real clock.

## What exists now

| Model | Id (Parse) | Gen | Clock steps (MHz) | Turbo | CPI | Machine preset |
|---|---|---|---|---|---|---|
| Intel 8088 | `8088`, `XT`, `PC` | 1 | 4.77, 7.16, 8, 9.54, 10 | 4.77 / 8 | 12.8 | `dos-xt`: 1 MB board (DOS 640 KB), BIOS disks, CGA picture (PCEM_CGA) |
| Intel 8086 | `8086` | 1 | same | 4.77 / 8 | 9.5 | (`--cpu 8086` on `dos-xt`) |
| Intel 80286 | `286`, `80286`, `AT` | 2 | 6, 8, 10, 12, 16, 20 | 8 / 12 | 5.1 | `dos-at`: 1 MB, BIOS disks, VGA |

`Parse` takes a clock too: `8088@4.77`, `8088@8`, `286@6`. The models are not in `CpuModel.Ids` (the per-model 386+ suites stay as they were);
`--x86cpu` runs their own checks (see Proof).

### Instruction set (I386.Model.cs `OldOp`, `ModelAllows0F`; I386.Exec.cs)
- Both: no operand / address size prefixes, no FS / GS (64-67 are not prefixes), no 386 0F opcodes, the core never compiles their code (interpreter only: the JIT is off for them).
- 8088 / 8086 (no #UD at all): 0F = POP CS; 60-6F = Jcc 70-7F; C0 / C1 = RET imm / RET; C8 / C9 = RETF imm / RETF; F1 = a LOCK alias (a one-byte no-op);
  D8-DF without an 8087 = ESC (ModR/M decoded, nothing runs); MOV Sreg uses a 2-bit field (8E /1 loads CS); FF /7 = PUSH; D0-D3 /6 = SETMO / SETMOC;
  PUSH SP pushes the new SP; shift / rotate counts are not masked (SHL AX, CL with CL = 33 gives 0: the classic 8086-vs-186 test);
  PUSHF and the interrupt frame carry FLAGS bits 12-15 as 1; #DE pushes the address of the next instruction.
- 286: the 186 / 286 one-byte opcodes (PUSHA / POPA, BOUND, PUSH imm, IMUL imm, INS / OUTS, shift imm, ENTER / LEAVE); 0F 00-03 and 06 (SLDT .. LMSW,
  LAR, LSL, CLTS); #UD on everything else (64-67, the rest of 0F). Real mode: FLAGS bits 12-15 stay 0 (POPF cannot set them); SMSW = FFF0h | MSW;
  SGDT / SIDT store FFh above the 24-bit base (286-vs-386 detection).
- 286 protected mode: entered with LMSW as on the chip, then IOPL / NT become writable. It runs on the 386 core's protected mode with the 386-only
  opcodes gated. Not modelled: the 286's own descriptor checks (the 386 core accepts 386 descriptor types and ignores the 286 rule that the
  descriptor's top word is 0), LOADALL (0F 05, #UD here), and leaving protected mode needs a reset (a triple fault / KBC reset, as on a real AT:
  the machine reset puts FlagsMask back).

### Timing
Clocks per average instruction (CPI) plus the class tables (I386.Model.cs `OldOpCosts`, `OldRepClocks`, `MemCost`) with the 8086 / 286 columns of
Intel's iAPX 86/88 and 80286 manuals (the 8088 adds 4 clocks per word over its 8-bit bus). Starting points: Intel's 0.33 MIPS for the 8086 at 5 MHz,
~0.21 instructions per clock for the 286. Then calibrated against TOPBENCH 0.40c's DATABASE.INI (real-PC timings, local copy in
C:\BrokenNes-tools\x86\tests\topbench, see SOURCES.md there): the CPI and the REP rows were set so the sub-timings match the IBM PC 5150 and the
286 ATs (results below). The shift-by-CL cost is 4 clocks per bit on the 8086, 1 on the 286. The AT's video memory wait is 1500 ns
(a 16-bit ISA card at 8 MHz with wait states); the XT keeps the 650 ns of the 386 board.

### MHz picker and turbo
- `CpuModel.ClockSteps`, `TurboSlowHz`, `TurboFastHz`; `I386.SetClockHz`, `PcMachine.SetCpuClock(hz)` (the clock, then `SetIps`: guest time, PIT and
  TSC continue without a jump), `PcSession.SetCpuClock`, `PcSession.Turbo`, `PcSession.CpuModelNow`.
- Save states already record the model id and clock; a clock-step model now loads a state of another clock at the state's clock (the instruction
  rate comes with the state); a fixed-clock model still refuses one.
- Desktop: Console > x86 machine > CPU clock (the steps, checked = current) and Turbo (slow / fast). A change applies to the running PC at once (no
  restart) and is kept in the config (`PcCpuClockHz`, cleared when the preset changes); the next start of that machine uses it.
- Lite: Console > x86 machine (DOS machines; Windows machines greyed, desktop only), CPU clock and Turbo, plus a TURBO key on the PC touch pad. Stored as Lite prefs pcMachine / pcCpuClock; a clock change is queued and applied by the frame loop before the next frame (Emulator.LiteMenu.cs). lite-align-plan.md X2. Proof 2026-12-10 (Release publish, 1280 / 390 px): dos-at boots the TOPBENCH disk, score 24 at 12 MHz, 17 after CPU clock 8 MHz + reset (= the desktop table); live status 1,568 K instr/s at 8 MHz, 2,352 K with Turbo (menu and touch key). Also fixed: SustainedLowLatency GC threw PlatformNotSupported in WASM, so no x86 machine booted in Lite before.

### Booting FreeDOS on them
The FreeDOS 1.4 Lite image's KERNEL.SYS is the 386 build; on the 8088 / 286 it stops with "To use FreeDOS on this processor please obtain a
compatible build" (its own CPU check sees a pre-386: correct). The same image carries KERNL86.SYS in \PACKAGES\BASE\KERNEL.ZIP:
`tools/x86-tests/oldbench.sh` puts it on the disk as KERNEL.SYS. FreeCOM 0.86 runs on both. The app's own DOS-program disks
(`PcDisks.ForProgram(..., pre386)`, from `PcSession` on dos-xt / dos-at) put KERNL86.SYS on as KERNEL.SYS (no download); their game id is `exe86<sha1>`, so a
pre-386 disk and save never mix with the 386 one. Proof: `--x86cpu --dos HELLO.COM --machine dos-xt|dos-at` (port E9h "HELLO86 END": dos-xt 744 frames, dos-at 224).

## Proof (2026-12-10)

SingleStepTests 8088 (AMD D8088 captures, 3,007,000 tests, local): `--x86sst ...\sst8088 --cpu 8088` legacy core 84.39 %, `--model 8088` 94.18 %.
Left: POP SS / MOV SS / STI interrupt shadow (the harness runs one step), the undefined flags DIV / IDIV push in their #DE frame, word accesses at offset
FFFFh (the 8086 wraps inside the segment, the 386 core faults), FF /6 memory pushes at the segment end.

CPU detection: V8Power VINFO /P (FreeDOS 1.4's own package): dos-xt 8088 and 8086 = "8086/8088", dos-at = "80286", dos-386 = "80386",
dos-486 = "80486". The FreeDOS 386 kernel refuses both old CPUs.

TOPBENCH 0.40c (lower = faster; real machines from its DATABASE.INI):

| Run | Score | Memory | Eff. addr. | Opcode | 3DGame | Real machine |
|---|---|---|---|---|---|---|
| 8088 4.77 | 4 | 3786 | 2091 | 1775 | 1922 | IBM PC 5150: 4, 3771, 1930, 1744, 1846 |
| 8088 8 | 7 | 2259 | 1248 | 1059 | 1147 | Epson Apex turbo 8088-8: 6, 2246, 1190, 1073, 1135 |
| 8086 8 | 9 | 1863 | 926 | 854 | 947 | IBM PS/2 25 8086-8: 9, 1889, 976, 740, 839; AT&amp;T 6300: 8, 2143, 1115, 838, 925 |
| 286 6 | 14 | 1241 | 664 | 535 | 514 | IBM PC/AT 6 MHz: 11, 1245, 705, 542, 526 |
| 286 8 | 17 | 930 | 497 | 401 | 386 | IBM PC/AT 8 MHz: 13, 923, 514, 397, 388 |
| 286 12 | 24 | 620 | 331 | 267 | 257 | Compaq Deskpro 286-12: 22, 623, 346, 268, 264; AT&amp;T 6286: 25 |

The AT scores sit a few points high because the score weights the video test and our VGA is faster than the IBM AT's EGA / CGA on the 8-bit bus.
Dhrystone 2.1 (DHRY16, Open Watcom -ox): 8088 4.77 472/s (0.27 DMIPS), 8086 8 1018/s, 286 6 1556/s, 286 8 2077/s, 286 12 3112/s (1.77 DMIPS).

Existing models bit-exact: same state hash on main and this branch for a FreeDOS + TOPBENCH + Dhrystone run of 2500 frames on classic, dos-386,
dos-486, win98-p166, win98-p2, win98-p3-866 (JIT on). win2k-p3-866 differs, but main against itself differs too (two runs of the main build: two hashes), so that run is not deterministic today; `--x86cpu` (cpuvec, gating, the new pre-386 checks) and `--x86test` pass.

## Open
- Loading a state saved at another clock moves the running clock but not `PcCpuClockHz`: the next cold start uses the clock picked in the menu.
- 8086 segment wrap at offset FFFFh; the XT's lack of an A20 gate is not enforced (the AT board's KBC is there).
- No 8087 / 287 (ESC is a no-op on the XT, the 286 behaves as the 386 without a 387).
- NEC V20 / V30 and the 386SX: done (x86more lane, below).
- Lite UI (see above).

# NEC V20 / V30 and the 386SX (lane x86more, 2026-12-10)

User, 2026-12-10: "add NEC V20/V30 and a 386SX too."

| Model | Id (Parse) | Gen | Clock steps (MHz) | Turbo | CPI | Machine preset |
|---|---|---|---|---|---|---|
| NEC V20 (uPD70108) | `V20`, `NECV20`, `UPD70108` | 1 | 4.77, 7.16, 8, 10 | 4.77 / 8 | 11.8 | `dos-xt-v20`: the dos-xt board (1 MB, CGA, BIOS disks) |
| NEC V30 (uPD70116) | `V30`, `NECV30`, `UPD70116` | 1 | 8, 10 | 8 / 10 | 9.0 | `dos-xt-v30`: the same board |
| Intel 386SX | `386SX`, `80386SX`, `SX` | 3 | 16, 20, 25, 33 | 16 / 25 | 5.2 | `dos-386sx`: the dos-386 board (16 MB, VGA), 25 MHz |

Menu design: the x86 machine menu lists whole machines, so the NEC chips are their own presets beside `dos-xt` (the board is the same:
`PcConfig.DosOld`, the CGA picture chip). `--cpu V20` on `--machine dos-xt` works too. The CPU clock and Turbo items of the machine menu
(x86old) serve all three with no change: they read `CpuModel.ClockSteps` / `TurboSlowHz` / `TurboFastHz`. States record the model id and clock
(`SaveModelState`): a V20 state refuses an 8088 machine, a 386SX state a 386DX one; a clock-step model loads a state at the state's clock.

### NEC V20 / V30 (I386.Nec.cs, `CpuModel.Nec`)
- The 8088 (V20) / 8086 (V30) bus and everything the core does for gen 1 (no #UD, FLAGS bits 12-15 read 1, PUSH SP pushes SP-2, MOV Sreg 2-bit
  field, FF /7 = PUSH, the unmasked shift count as on the 8086), plus the 80186 set on the core (PUSHA / POPA, PUSH imm, IMUL imm, shift imm,
  ENTER / LEAVE, BOUND, INS / OUTS).
- NEC quirks: AAM / AAD ignore their immediate (base 10 always), D6 is a second XLAT (no SALC), MUL / IMUL leave ZF alone (CF = OF = upper half
  significant), 63-67 never #UD (64 / 65 = REPC / REPNC run as no-ops, 66 / 67 / 63 decode a ModR/M and do nothing).
- NEC 0F group: TEST1 / CLR1 / SET1 / NOT1 (0F 10-1F, CL or imm), ADD4S / SUB4S / CMP4S (0F 20 / 22 / 26), ROL4 / ROR4 (0F 28 / 2A),
  INS / EXT bit fields (0F 31 / 33 / 39 / 3B), BRKEM (0F FF). Other 0F bytes: a two-byte no-op.
- Not modelled: the 8080 emulation mode. BRKEM runs as BRK n (INT n) and stays native; RETEM / CALLN do not exist. The V20 / V30 prefetch
  queue (4 / 6 bytes) is not modelled either, so queue-length tests cannot tell the V30 from the V20 (TOPBENCH names both "NEC V20").
- Timing (`NecOpCosts`, `OldRepClocks`, `MemCost`): the uPD70108 / 70116 data-sheet column (CVTBD 15, CVTDB 7, MULU 21-30, DIVU 19-25, PUSH R 35,
  string loops MOVBK 8n / STM 4n ...; the V20 adds 4 clocks per word), effective address 5 clocks on the V30 (hardware EA unit), 6 on the V20;
  CPI and the V20 string rows then calibrated on TOPBENCH's real V20 / V30 machines (table below).

### 386SX (`CpuModel.Sx`)
- The 386DX core and opcode set, interpreter only (no JIT: the bus costs and the address wrap live on the interpreter's paths).
- 16-bit data bus: every dword memory operand (ModR/M with a 32-bit operand) costs one more bus cycle (2 clocks, carried as a fixed-point
  fraction `_sxFrac` that is saved with the model state), each dword a REP string instruction moves too; PUSHAD / POPAD +2 units; REP rows x1.2.
- 24-bit address bus: physical addresses are masked to 24 bits in the interpreter's translation (`_amask`): linear 1000123h reads 123h.
  `PcMachine` refuses more than 16 MB on a 386SX.
- CPI 5.2 (the DX 4.4: the SX boards' slower memory), from TOPBENCH's real 386SX machines.

### Proof (2026-12-10)
`--x86cpu`: new `NecSxChecks` (AAD / AAM immediate, D6, MUL ZF, PUSHF / PUSH SP, 186 opcodes, no #UD, SET1 / CLR1 / NOT1 / TEST1, ROL4 / ROR4,
ADD4S / SUB4S / CMP4S, INS / EXT, AAM cost, V20 clock step + state round trip + refusal by an 8088, 386SX 24-bit wrap, 32 MB refused, dword cost
(1000 loads: SX word 4002 / dword 4386 units, DX 4002 / 4002), SX clock step + state + refusal by a 386DX, Parse aliases, presets): all pass.
`--x86test` 106/106. No V20 SingleStepTests suite is on this PC (only sst8088 / sst80386; nothing downloaded).

CPU detection (local tools only): TOPBENCH's own detection (Database Ops > Add this system) names **"NEC V20"** on dos-xt-v20 and on
dos-xt-v30 (no queue model: see above), "Intel 80C88" on dos-xt (8088 and 8086). VINFO /P says "8086/8088" on the V20 / V30, as on real ones
(its only pre-186 test is the shift count, which a V-series does not mask) and "80386" on the 386SX (it has no SX test). TOPBENCH's detection does
not finish on any 386 model (386DX too, before this lane: it stops at "CPU speed..." with the CPU halted; unverified guess: it waits for the
RTC periodic interrupt, which only the NT strict machines raise), so no detection tool here names the SX.

TOPBENCH 0.40c `/i` (lower = faster):

| Run | Score | Memory | Eff. addr. | Opcode | 3DGame | Real machine (DATABASE.INI) |
|---|---|---|---|---|---|---|
| V20 4.77 | 5 | 2443 | 1925 | 1456 | 1436 | IBM PC 5150 + V20: 6, 2481, 1858, 1510, 1396; NCR PC4: 5, 2478, 1860, 1511, 1394 |
| V20 8 | 9 | 1457 | 1149 | 868 | 856 | PCjr V20-8: 9, 1440, 1060, 873, 805; Goldstar Turbo Plus-2: 10, 1455, 1076, 884, 815 |
| V30 8 | 12 | 1139 | 876 | 659 | 676 | IBM PS/2 25 (V30): 12, 1214, 778, 602, 571; AT&amp;T 6300 (V30): 12, 1324, 874, 672, 635 |
| V30 10 | 15 | 911 | 701 | 528 | 541 | AT&amp;T 6300 WGS (V30-10): 13, 1027, 648, 513, 494 |
| 386SX 16 | 38 | 470 | 253 | 196 | 195 | PS/2 55SX: 21, 475, 265, 201, 196; Magnavox HeadStart 500: 30, 470, 237, 184, 174 |
| 386SX 20 | 44 | 376 | 202 | 155 | 155 | PS/2 35SX: 40, 434, 209, 158, 156; Philips 386: 41, 372, 227, 177, 162 |
| 386SX 25 | 51 | 300 | 161 | 124 | 124 | Amstrad MegaPC 386: 46, 304, 140, 108, 113; Dell 325SX: 47, 298, 161, 138, 120 |
| 386SX 33 | 63 | 227 | 122 | 93 | 93 | M396B: 65, 227, 133, 113, 87; AMD 386SX-33 clone: 61, 241, 152, 118, 109 |

Dhrystone 2.1 (DHRY16): V20 4.77 558/s (0.32 DMIPS), V20 8 934/s, V30 8 1218/s, V30 10 1524/s; 386SX 16 4214/s (2.40 DMIPS), 20 5262/s,
25 6585/s, 33 8690/s (4.95 DMIPS) (RUNS=200000 for the SX).

Existing models bit-exact: a 2500-frame FreeDOS (KERNL86) + Dhrystone + TOPBENCH run, `--savestate` sha256 with main (4c3b8dd0) and this branch:
classic e218fc14.., dos-386 d4d664ff.., dos-486 f2f7136d.., win98-p166 d10b290a.. (JIT on), dos-xt 73dafe70.., dos-at 4be34523..: identical, disks identical.

### Open (x86more)
- 8080 emulation mode (BRKEM / RETEM / CALLN). (The prefetch queue: done, x86queue lane below.)
- TOPBENCH's CPU detection hangs on every 386+ model: cause found, not fixed (x86queue lane below; the RTC guess was wrong).
- The 24-bit wrap covers the interpreter's translation paths (the SX never runs the JIT); a paged access whose two halves straddle 16 MB is not split.
- NEC: REPNC / REPC (64h / 65h) run as no-ops (the next string op runs once); PUSH SP, 63/66/67/F1 skip their _opCost charge; IMUL imm (69/6B)
  runs on the shared core (ZF rule only checked for F6/F7); INS / EXT field order not checked against the manual or MAME.
- 386SX cost: the dword charge hits every 32-bit ModR/M memory form (LEA and byte ops in 32-bit code too); 32-bit PUSH/POP, A1/A3 and far
  pointer loads are not charged. Tuned to TOPBENCH, approximate. Page-table walks and JIT OptAddr are not 24-bit masked (JIT never runs on SX).
- The old det_V20.txt / det_386SX.txt in x86more_run predate the final CPI (they say 10.2 / 4.4, the model has 11.8 / 5.2).
- Lite: no x86 machine menu yet; presets `dos-xt-v20`, `dos-xt-v30`, `dos-386sx` and the session API (`PcSession.CpuModelNow`, `SetCpuClock`,
  `Turbo`) are what it needs.

# The prefetch queue (lane x86queue, 2026-12-10)

Task: model the pre-386 instruction prefetch queue so self-modifying-code queue tests tell 8088 from 8086 and V20 from V30.

`I386.Queue.cs` (`PqStep1`; `_pq` is null on every 386+ model, so `Exec1` / `Exec1Dbg` run exactly as before there):
- Lengths: 8088 / V20 4 bytes (8-bit bus), 8086 / V30 / 286 6 bytes. `X86_NOPQ=1` turns it off (A/B).
- Model ("full queue"): while an instruction runs, the queue holds the Q bytes after it as they were before it ran. Its writes reach memory
  (data reads see them); the old bytes are what runs next. Done by swapping the stale bytes into RAM for the one instruction that runs them
  (memory holds the true bytes between instructions, so states, the debugger and data reads are unchanged); only below A0000h.
- Flushed by: a taken jump / call / return / INT / IRET / far transfer (opcode classes incl. the 8086 aliases 60-6F, C0/C1/C8/C9, POP CS, MOV CS,
  FF /2-/5, NEC BRKEM), a fault, an interrupt between instructions, a CS change. A conditional branch of displacement 0 taken is not told apart
  from not taken (no flush).
- Not modelled: refill timing (Intel fetches when 1 / 2 bytes are free, the NEC parts have their own bus rules); the queue is always full,
  which is what the long instructions the tests use (REP STOS / MUL / DIV) give on every one of these chips. Not saved in a state (a load
  starts with an empty queue).

Proof:
- `--x86cpu` new "prefetch queue" checks: backwards REP STOSB over 8 INC DX: 8088 4, 8086 6, V20 4, V30 6, 286 6, 386DX / 386SX 0;
  with JMP $+2 after it: 0 on all. All pass, `--x86test` 106/106.
- TOPBENCH 0.40c detection (Database Operations > Add this system, tbu.img from x86more_run): dos-xt 8088 "Intel 80C88", dos-xt 8086@8
  "Intel 80C86" (was 80C88), dos-xt-v20 "NEC V20", dos-xt-v30 "NEC V30" (was NEC V20), dos-at "Intel 80286". (Its MHz guesses come from the timing
  model: V20 4.77 shows 3, V30 8 shows 6, unchanged by this lane.)
- Bit-exact: the x86more 2500-frame A/B (x86more_run/ab/ab.img: FreeDOS KERNL86 + Dhrystone + TOPBENCH, `--x86boot --hdd COPY --machine M
  --frames 2500 --savestate st.bin`; script x86queue_run/ab/ab.sh), main 32d0aa44 vs this branch, `--savestate` sha256 identical and disks
  identical: classic e218fc14.. (no --machine), dos-386 d4d664ff.., dos-486 f2f7136d.., dos-386sx 69536eb9.., win98-p166 d10b290a.. (JIT on),
  and also the queue machines dos-xt 73dafe70.., dos-at 4be34523.., dos-xt-v20 6b1a72df.., dos-xt-v30 212c7200.. (that run never writes into its
  own queue).

TOPBENCH on 386+ (dos-386, dos-486; "CPU speed..." forever): cause found, NOT fixed.
- It is not the RTC: the CPU sits on a HLT at 347E:0533 with IF = 0, which no maskable interrupt can end (RTC or PIT).
- IF goes to 0 in TOPBENCH's chipset / Cyrix probe at 3053:3829: CLI; IN AX, 22h; every exit of the routine (FFFFh = nothing there, and
  the later checks) is CLC/STC + RET (3053:378C / 378E), with no STI or POPF; nothing sets IF again before the speed loop's HLT. The 286 path never
  calls the probe (works). Reading ports 22h / 23h as a PIC alias (partial decoding on AT boards) was tried: it takes the other branch but
  still leaves through 378E with IF = 0 (experiment removed).
- So on our machines nothing re-enables interrupts there; on real PCs something does (unknown: a BIOS / DOS INT 21h path that returns with IF = 1,
  or a chipset that answers on 22h). Not fixed: anything touching ports 22h / 23h or INT 21h returns would reach the Win98 machines.
  Next step: run it under MS-DOS instead of FreeDOS (FreeDOS's INT 21h 25h / 35h fast path at 06C0:01A6 returns by IRET with the caller's IF = 0).
- Lane x86hot (2026-12-11), the full path, single-stepped on dos-386 (main 8ec7e9c2, `--bp` / `--traceat --tracering` on x86queue_run/t_dos-386.img):
  1. 3053:367A INT 15h AX=C910h (PS/2 "CPU type") returns CF=1, so 3053:3829 (the port 22h probe) runs: CLI, IN AX,22h = FFFFh, exit 378E (STC; RET), IF = 0.
  2. 3053:39B7: SMSW (PE = 0), INT 21h 350Dh / 250Dh / 3506h / 2506h, then RDMSR (0F 32): #UD on the 386 / 486; its handler 39EF is
     ADD SP,4; POPF, which pops the FLAGS of the fault (IF = 0 still). No STI, no POPF / IRET with IF = 1 anywhere after.
  3. 3053:314D ("CPU speed") far-calls 347E:0514, the tick sync: HLT, then a loop on BIOS 40:3F (floppy motor) and 40:6C; with IF = 0 the first HLT never ends.
     The same routine ran earlier with IF = 1 (its two HLTs wake on IRQ 0 as they should), so the timer, PIC and HLT model are fine.
  - Between the probe and the HLT our BIOS / DOS is entered eight times: six INT 21h inside step 2 (350Dh, 250Dh, 3506h, 2506h, then 2506h and 250Dh
    again to put the vectors back, each of these two between PUSHF and POPF), and from 3053:3A06 on only INT 10h AH=03 (our BIOS stub, IRET),
    twice (re-traced 2026-12-11, about 1,270 steps from 3053:3829 to the HLT; the IVT's INT 21h segment 00D8 is not entered after 3A06).
  - On a real PC there are two ways past it, neither checked on real hardware or MS-DOS (none here): a BIOS / DOS handler that returns with
    IF = 1 (RETF 2 after STI), or the CLI never runs: step 1's INT 15h C910h answered with CF = 0 and a CH the routine knows (3053:3681..36DF:
    33h, 43h, A3h, A4h, 84h, or 04h with CL = 02h) sets the CPU type and returns before the port 22h probe. Ours answers CF = 1.
  - Under a V86 monitor it gets past the HLT (JemmEx 5.85 from the FreeDOS 1.4 package, DEVICE=\JEMMEX.EXE NOEMS X=TEST on dos-386; its HLT
    emulation does STI; HLT in ring 0 even with the client's IF = 0; MS EMM386 freezes, per Jemm's own comment). Plain TOPBENCH refuses to start
    there ("The system appears to be in protected mode ... boot clean") and names its own override: `TOPBENCH /p` starts, and Database
    Operations > Add this system finishes: "C&T 38600SX @ 31 MHz", VGA, the entry ready to edit. (The name is wrong, the machine is a 386DX 33,
    and TOPBENCH itself warns that results in protected mode are skewed.) `/p` without JemmEx still hangs at "CPU speed..." after 6,000 frames.
  - So no emulator change: making HLT wake with IF = 0, or IRET leave IF set, would be a cheat visible to every guest. Left open.
