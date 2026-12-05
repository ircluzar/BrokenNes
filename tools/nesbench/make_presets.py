# Writes presets.json: the NES-LAZY bench set (7) and holdout set (5) with their input scripts.
# Run: python -I tools/nesbench/make_presets.py     (no ROM is read; ROMs are named as the tests name them and found in the local ROM store)
# Input syntax: "frame:Buttons,frame:Buttons,...; loop FROM PERIOD: offset:Buttons,..."  The part before ';' is --romtest's script; the loop
# part repeats its steps every PERIOD frames from frame FROM to the end of the run (Workshop expands it: NesBenchPresets.ExpandInput).
import json, os
HERE = os.path.dirname(os.path.abspath(__file__))
def script(key):   # an authored script (--nesauthor, see README): tools/nesbench/scripts/<key>.txt
    return open(os.path.join(HERE, "scripts", key + ".txt"), encoding="utf-8").read().strip()
NES = "X:/EMULATION/Nintendo Entertainment System/"
USR = "T:/VRUN_Demo/"
ACT = "0:Right+B,6:Right,12:Right+B,18:Right+A,30:Right"
MENU6 = "60:Start,66:,120:Start,126:,180:Start,186:,240:Start,246:,300:Start,306:"
P = [
 dict(key="smb1", set="bench", rom=NES + "Super Mario Bros. (JU) (PRG0) [!].nes", mapper=0,
      sha256="f61548fdf1670cffefcc4f0b7bdcdd9eaba0c226e3b74f8666071496988248de", play_from=200, preroll=200, input=script("smb1"),
      note="World 1-1, all of it at a walk: stomps or jumps the goombas and koopas, pipes, pits and stairs, to just before the flagpole (x 40 -> 2946 of ~3160) and never dies. Authored by search: --nesauthor --head 31:Start,37: --from 200 --to 3830 --progress 006D,0086 --dead 000E=0B,000E=06,00B5>01 --pace 0.8."),
 dict(key="mm2", set="bench", rom=NES + "Mega Man 2 (U).nes", mapper=1,
      sha256="49136b412ff61beac6e40d0bbcd8691a39a50cd2744fdcdde3401eed53d71edf", play_from=980, preroll=980, input=script("mm2"),
      note="Air Man's stage from the frame Mega Man can move (980: the boss presentation and READY cannot be skipped, so they are the pre-roll): crosses the goblin platforms and the cloud riders, shooting all the way (x 128 -> ~2100) and never dies. Authored by search: --nesauthor --from 980 --to 4700 --progress 0440,0460 --dead 06C0=00,04A0>D8,00A8<03 --pace 0.6 --seg 16 --look 64 --mash B:8."),
 dict(key="contra", set="bench", rom=NES + "Contra (U) [!].nes", mapper=2,
      sha256="26541a5550ee22deeb3d5484e4a96130219b58cff74d068fb1eb6567fa5e5519", play_from=600, preroll=600,
      input="20:Start,26:,50:Up,54:,58:Up,62:,66:Down,70:,74:Down,78:,82:Left,86:,90:Right,94:,98:Left,102:,106:Right,110:,114:B,118:,122:A,126:,130:Start,136:; loop 300 40: " + ACT,
      note="30 lives (the title-screen code), stage 1: runs right, shoots, jumps. Looked at: 600 the jungle of stage 1 (the player drops in), 3600 in play in stage 1."),
 dict(key="kirby", set="bench", rom=NES + "Kirby's Adventure (U) (PRG1) [!].nes", mapper=4,
      sha256="34afcebaf04d57a42c2436fb95b933c7841e1621f1dc3be482380baef33ec3d8", play_from=1270, preroll=1270,
      input="60:Start,66:,120:Start,126:,180:Start,186:,240:A,246:,300:A,306:,360:Start,366:,1180:Left,1194:,1204:Up,1214:; loop 1280 180: 0:Right+B,24:Right,40:Right+A,52:Right,70:Right+B,94:Right,110:Up,116:Right+B,122:Right,130:Left,150:Left+A,162:Left,176:",
      note="New game; the level 1 presentation and the hub are the pre-roll (they cannot be skipped): steps left onto door 1 and enters stage 1-1 (in the stage from frame 1270). There: walks right, inhales, jumps, floats, steps back, 180-frame loop; enemies all the way, score rising, one hit taken, no life lost."),
 dict(key="cv3", set="bench", rom=NES + "Castlevania III - Dracula's Curse (U) [!].nes", mapper=5,
      sha256="1c7b2ed2c1fb5839a6764006aa476f5c9d48f99465b6141980f3a5af1dfec0d6", play_from=520, preroll=520,
      input=script("cv3"),
      note="Default name, prologue skipped. Block 1-01 walking right with whip and jumps (jump pressed after the whip has ended, or it is ignored), into block 1-02 at ~window 1100, kills the first skeleton; from window 1800 on walks left and right in 1-02 with whip and jumps, on and off the stairs, a bone-throwing skeleton above. Never dies."),
 dict(key="vrun4", set="bench", rom=USR + "VRUN CTW/NES (MMC3)/VRUN_CTW_MMC3_2026-11-14_6838abc.nes", mapper=4,
      sha256="28629468c0986d51c05fb5e1adf8b210d975da7869b673d6624421f3025130c2", play_from=150, preroll=150,
      input="60:Start,66:; loop 200 120: 0:Right+B,6:Right,12:Right+B,18:Right+A,36:Right,48:Right+B,60:Left+B,66:Left,72:Left+B,78:Left+A,96:Left,108:Left+B",
      note="NEW GAME, first room: moves right and left, shoots, jumps. Looked at: 600 and 3600 in the room, score rising."),
 dict(key="vrun30", set="bench", rom=USR + "VRUN CTW/NES (mapper 30)/VRUN_CTW_m30_2026-11-14_6838abc.nes", mapper=30,
      sha256="be373423b28a2be01758b017a740b25a96056d704eb113193a0693bb0a6978fc", play_from=150, preroll=150,
      input="60:Start,66:; loop 130 120: 0:Left+B,6:Left,12:Left+B,18:Left+A,36:Left,48:Left+B,60:Right+B,66:Right,72:Right+B,78:Right+A,96:Right,108:Right+B",
      note="NEW GAME, first room (left first: the right-first script walks into the shop menu on this build). Looked at: 600 and 3600 in the room, score rising."),
 dict(key="smb3", set="holdout", rom=NES + "Super Mario Bros. 3 (U) (PRG1) [!].nes", mapper=4,
      sha256="4377a7f5e6eb50bdd2ac6f249bf1a7085500aca8eb41f38545c3a2731c51a579", play_from=560, preroll=560, input=script("smb3"),
      note="World 1-1 at a walk from the frame Mario can move (560): goombas, koopas, the piranha pipes and the pit, to x 2400 (the goal is at ~2680) and never dies. Authored by search: --nesauthor --head <title and map presses> --from 560 --to 4190 --progress 0075,0090 --dead 00F1!00,0736<04 --pace 0.65 --seg 16."),
 dict(key="smb1r", set="holdout", rom=USR + "SMB1 Remake/NES (MMC3)/SMB1_Remake_mmc3.nes", mapper=4,
      sha256="15e9e0cfda7e18a6545f5c987e13ffdd8c4414647dedbfe53c59cf62132d6e31", play_from=200, preroll=200, input=script("smb1r"),
      note="As smb1 (the remake keeps the original's physics; its RAM is laid out differently): World 1-1 at a walk to x 2946, never dies. Authored by search: --nesauthor --head 31:Start,37: --from 200 --to 3830 --progress 0793,0792 --dead 0030=00,07B4<02 --pace 0.8."),
 dict(key="zelda2", set="holdout", rom=NES + "Zelda II - The Adventure of Link (U).nes", mapper=1,
      sha256="ad8c0fbcf092bf84b48e69fd3964eea4ed91bfe62abc352943d537979782680c", play_from=560, preroll=560,
      input=script("zelda2"),
      note="Registers the name A, starts file 1, leaves the North Palace to the right (pre-roll) and walks the overworld right/down/up: random encounters all through the window (grass scenes with bots, forest scenes with moblins and spiders), scrolling, stabbing. Alive at 3600."),
 dict(key="toads", set="holdout", rom=NES + "Battletoads (U).nes", mapper=7,
      sha256="677330f45a1249d24d003792a4674c93f836be57fd18b57125306efe82f3cda8", play_from=2290, preroll=2290, input=script("toads"),
      note="Level 1 from the frame the toad has landed (2290: the logos cannot be skipped, the title comes at ~1300, the descent ends at ~2280; all of it is the pre-roll). A 300-frame loop of steps, depth changes and punches, picked from 24 random loops by the score it reaches: beats the two psyko pigs and the first walker, the screen scrolls on."),
 dict(key="batman", set="holdout", rom=NES + "Batman - Return of the Joker (U).nes", mapper=69,
      sha256="24fb1cf2d308e07dbedadc3822ca07b2b48b7ebc1da0150e63203d2fdedfcc75", play_from=440, preroll=440,
      input=script("batman"),
      note="Stage 1-1: runs right, shoots, jumps through the first street (enemies), enters the tower at ~window 900; from there walks, jumps and shoots left and right among the tower's ledges (the picture scrolls up and down). Does NOT get past the tower shaft: weak after window 900, kept and said so."),
] + [
 # The probe group: timing-sensitive ROMs for the twin (never timed). Inputs are those of the UAT cases that name them (UAT/cases/nes-fix.json).
 dict(key="castelian", set="probe", rom=NES + "Castelian (U).nes", mapper=1, twin_frames=2100,
      sha256="3bc1f133af88b950cb7813d7b2804f12753d25501b20f955678aca2ff89c7f12", play_from=900,
      input="601:Start,607:,757:A,765:Start,771:,921:Right,1031:Right+A,1061:Right,1121:Up,1151:Right+B,1211:,1481:Right,1521:Right+A,1561:Right,1631:Right+A,1661:Right,1721:Right+A,1751:,2051:Right",
      note="nesfix-r5-castelian-frame-irq: the frame IRQ is taken and $4015 is read while it is pending."),
 dict(key="nwc", set="probe", rom=NES + "Nintendo World Cup (U).nes", mapper=4, twin_frames=2300,
      sha256="d6fb9df984d89f4c9c41064f8fa0ce3f0dbb53a9961ceaba274129eb121e53a6", play_from=1000,
      input="421:Start,431:,491:Start,501:,591:A,601:,781:Start,791:,851:Start,861:,951:A,961:,1021:Right,1051:Right+B,1081:A,1091:Right,1121:Right+B,1241:Down+B,1301:Up+A,1361:Left+B,1421:Right+A,1541:Down+B,1601:Left+B,1661:Right+B,1721:Up+A,1781:Right+A,1841:Right+B,1901:Down+A,1961:Right+B,2021:Left+A,2081:Right+A,2141:Down+B,2201:Up+B,2261:Right+B",
      note="nesfix-r5-nwc-mmc3-irq-vs-4015: MMC3 IRQ against $4015 reads."),
 dict(key="p720", set="probe", rom=NES + "720 (U).nes", mapper=1, twin_frames=1800,
      sha256="945d2fd8c7928b0e1a99bf14959031d5ff393d9744ef12b78230641caa222bd4", play_from=700,
      input="421:Start,426:,456:Start,462:,612:Start,620:,740:Right,770:Up+B,890:Left+B,930:Up",
      note="nesfix-r5-720-poweron-frame-irq: the power-on frame IRQ (see the README for what its run does and does not raise)."),
 dict(key="rampart", set="probe", rom=NES + "Rampart (U).nes", mapper=4, twin_frames=900,
      sha256="f1454a3a1e9e4fb8e1be526def0fef4653325d714f1dd2342993f611e00bc4e8", play_from=0, input="",
      note="nesfix-deeprun-rampart-mmc3-ack: MMC3 IRQ acknowledge timing (no input: the title and demo)."),
 dict(key="rbi3", set="probe", rom=NES + "R.B.I. Baseball 3 (U).nes", mapper=4, twin_frames=900,
      sha256="039c5096cbda5602873d9ceed2df290417f2fd7b41b3bbcc16803706185ddced", play_from=0, input="",
      note="nesfix-deeprun-rbi3-mmc3-ack: MMC3 IRQ acknowledge timing (no input)."),
 dict(key="acoin", set="probe", rom="C:/BrokenNes-work/romstore/tests/accuracycoin/AccuracyCoin.nes", mapper=0, twin_frames=3600,
      sha256="76081aeafa8e0df857eb7cace90a826cb562282aabed3b42123d5b8bd9a9d622", play_from=0, input="60:Start,64:",
      note="AccuracyCoin: Start runs every test (the unofficial-opcode tests are not skipped here: this is a twin run, not the graded one)."),
 dict(key="frameirq", set="probe", rom="builtin:frameirq", mapper=0, twin_frames=900,
      sha256="a34d5747bd78bd7362ab00f23ebeb0c711b105e6d4de2f0612b3c9738a3046fa", play_from=0, input="",
      note="Built in memory (Workshop/NesBench/NesProbeRom.cs, no file): the CPU takes the APU frame IRQ with I clear about once a frame, on changing instruction phases, behind SEI / CLI, and after $4017 restarts (ticket t004's horizon; no game ROM of the set does it)."),
 dict(key="nobu2", set="probe", rom=NES + "Nobunaga's Ambition 2 (U).nes", mapper=5, twin_frames=2400,
      sha256="148c5a3c33f075410496ed7e838e4def64592cbc01da7614876af9173450ff68", play_from=1200,
      input="1141:Start,1151:,1211:A,1221:,1262:A,1272:,1332:A,1342:,1432:A,1442:,1533:Down,1543:B,1553:A,1563:,1683:Right,1693:A,1703:,1823:Left,1833:A,1843:,1963:Right,1983:A,2003:,2033:B,2053:Down,2073:Start,2093:Up,2108:Left,2123:Right,2138:A,2153:Select",
      note="nesfix-m005-nobunaga2-map: a second MMC5 board (ticket t002's audio check names it)."),
]
doc = dict(schema=1, climb="NES-LAZY", model="C:/BrokenNes-work/cog/NES-LAZY/MODEL.md section 3",
           warm=600, timed=3000, cores=dict(cpu="FIX", ppu="FIX", apu="FIX"),
           rule="Timing only on set=bench. set=holdout is for exactness checks (twin, hashes) until merge time. set=probe is twin-only (timing-sensitive ROMs). preroll = frames from power-on before the 600 + 3000 window: the window is play from its first frame.", presets=P)
with open(os.path.join(HERE, "presets.json"), "w", encoding="utf-8", newline="\n") as f: json.dump(doc, f, indent=1); f.write("\n")
print("wrote", len(P), "presets")
