# Writes presets.json: the NES-LAZY bench set (7) and holdout set (5) with their input scripts.
# Run: python -I tools/nesbench/make_presets.py     (no ROM is read; ROMs are named as the tests name them and found in the local ROM store)
# Input syntax: "frame:Buttons,frame:Buttons,...; loop FROM PERIOD: offset:Buttons,..."  The part before ';' is --romtest's script; the loop
# part repeats its steps every PERIOD frames from frame FROM to the end of the run (Workshop expands it: NesBenchPresets.ExpandInput).
import json, os
NES = "X:/EMULATION/Nintendo Entertainment System/"
USR = "T:/VRUN_Demo/"
ACT = "0:Right+B,6:Right,12:Right+B,18:Right+A,30:Right"
MENU6 = "60:Start,66:,120:Start,126:,180:Start,186:,240:Start,246:,300:Start,306:"
SMB_PIPE = ("90:Start,100:," + ",".join(f"{160+48*i}:Right+B,{168+48*i}:Right+B+A,{194+48*i}:Right+B" for i in range(9)) + ",590:; loop 600 60: 0:,10:A,30:")
P = [
 dict(key="smb1", set="bench", rom=NES + "Super Mario Bros. (JU) (PRG0) [!].nes", mapper=0,
      sha256="f61548fdf1670cffefcc4f0b7bdcdd9eaba0c226e3b74f8666071496988248de", play_from=300, input=SMB_PIPE,
      note="World 1-1 from frame ~300: runs and jumps to the first pipe, then hops on top of it (goombas pass below). Looked at: 600 on the pipe in 1-1 (TIME 386), 3600 same place (TIME 299)."),
 dict(key="mm2", set="bench", rom=NES + "Mega Man 2 (U).nes", mapper=1,
      sha256="49136b412ff61beac6e40d0bbcd8691a39a50cd2744fdcdde3401eed53d71edf", play_from=960,
      input="30:Start,36:,70:Start,76:,110:Start,116:,150:Start,156:,226:Start,232:,300:Up,306:,320:Start,326:; loop 860 60: 0:Right+B,6:Right,10:Left+B,16:Left,20:B,26:A,44:,50:B",
      note="Air Man's stage. NOT in play at frame 600: the boss presentation (cannot be skipped) runs to ~780, READY to ~960, then play: steps, shoots and jumps on the first platform. Looked at: 600 boss presentation, 3600 in play."),
 dict(key="contra", set="bench", rom=NES + "Contra (U) [!].nes", mapper=2,
      sha256="26541a5550ee22deeb3d5484e4a96130219b58cff74d068fb1eb6567fa5e5519", play_from=600,
      input="20:Start,26:,50:Up,54:,58:Up,62:,66:Down,70:,74:Down,78:,82:Left,86:,90:Right,94:,98:Left,102:,106:Right,110:,114:B,118:,122:A,126:,130:Start,136:; loop 300 40: " + ACT,
      note="30 lives (the title-screen code), stage 1: runs right, shoots, jumps. Looked at: 600 the jungle of stage 1 (the player drops in), 3600 in play in stage 1."),
 dict(key="kirby", set="bench", rom=NES + "Kirby's Adventure (U) (PRG1) [!].nes", mapper=4,
      sha256="34afcebaf04d57a42c2436fb95b933c7841e1621f1dc3be482380baef33ec3d8", play_from=520,
      input="60:Start,66:,120:Start,126:,180:Start,186:,240:A,246:,300:A,306:,360:Start,366:; loop 420 60: 0:Right,10:Right+A,20:Right,25:Right+A,35:Right,44:Up,50:Right+B",
      note="New game, the Vegetable Valley hub (a playable room, status bar split, music): walks, jumps and floats against its right wall. It does not enter a numbered stage. Looked at: 600 and 3600 Kirby moving in the hub."),
 dict(key="cv3", set="bench", rom=NES + "Castlevania III - Dracula's Curse (U) [!].nes", mapper=5,
      sha256="1c7b2ed2c1fb5839a6764006aa476f5c9d48f99465b6141980f3a5af1dfec0d6", play_from=520,
      input="60:Start,66:,120:Start,126:,180:Start,186:,240:Start,246:,300:Start,306:,360:Start,366:,420:Start,426:,480:Start,486:; loop 540 40: " + ACT,
      note="Default name, prologue skipped, block 1-01: walks right, whips, jumps. Looked at: 600 in play (TIME 0498), 3600 in play (TIME 0452)."),
 dict(key="vrun4", set="bench", rom=USR + "VRUN CTW/NES (MMC3)/VRUN_CTW_MMC3_2026-11-14_6838abc.nes", mapper=4,
      sha256="28629468c0986d51c05fb5e1adf8b210d975da7869b673d6624421f3025130c2", play_from=150,
      input="60:Start,66:; loop 200 120: 0:Right+B,6:Right,12:Right+B,18:Right+A,36:Right,48:Right+B,60:Left+B,66:Left,72:Left+B,78:Left+A,96:Left,108:Left+B",
      note="NEW GAME, first room: moves right and left, shoots, jumps. Looked at: 600 and 3600 in the room, score rising."),
 dict(key="vrun30", set="bench", rom=USR + "VRUN CTW/NES (mapper 30)/VRUN_CTW_m30_2026-11-14_6838abc.nes", mapper=30,
      sha256="be373423b28a2be01758b017a740b25a96056d704eb113193a0693bb0a6978fc", play_from=150,
      input="60:Start,66:; loop 130 120: 0:Left+B,6:Left,12:Left+B,18:Left+A,36:Left,48:Left+B,60:Right+B,66:Right,72:Right+B,78:Right+A,96:Right,108:Right+B",
      note="NEW GAME, first room (left first: the right-first script walks into the shop menu on this build). Looked at: 600 and 3600 in the room, score rising."),
 dict(key="smb3", set="holdout", rom=NES + "Super Mario Bros. 3 (U) (PRG1) [!].nes", mapper=4,
      sha256="4377a7f5e6eb50bdd2ac6f249bf1a7085500aca8eb41f38545c3a2731c51a579", play_from=520,
      input=MENU6 + ",386:Right,394:,414:Up,422:,444:A,450:; loop 560 50: 0:A,30:",
      note="World 1-1: hops in place at the start (the first goomba is stomped at ~1050; nothing else comes without scrolling). Looked at: 600 and 3600 in 1-1."),
 dict(key="smb1r", set="holdout", rom=USR + "SMB1 Remake/NES (MMC3)/SMB1_Remake_mmc3.nes", mapper=4,
      sha256="15e9e0cfda7e18a6545f5c987e13ffdd8c4414647dedbfe53c59cf62132d6e31", play_from=300, input=SMB_PIPE,
      note="As smb1: on the first pipe of 1-1. Looked at: 600 (TIME 386) and 3600 (TIME 299)."),
 dict(key="zelda2", set="holdout", rom=NES + "Zelda II - The Adventure of Link (U).nes", mapper=1,
      sha256="ad8c0fbcf092bf84b48e69fd3964eea4ed91bfe62abc352943d537979782680c", play_from=560,
      input="100:Start,106:,160:Select,166:,190:Start,196:,270:A,274:,284:Select,288:,298:Select,302:,312:Select,316:,326:Start,330:,390:Start,396:; loop 600 120: 0:Right,30:Right+A,40:Right,50:Right+B,60:Left,90:Left+A,100:Left,110:Left+B",
      note="Registers the name A, starts file 1: North Palace, walks right and left, jumps, stabs. Looked at: 600 and 3600 in the palace."),
 dict(key="toads", set="holdout", rom=NES + "Battletoads (U).nes", mapper=7,
      sha256="677330f45a1249d24d003792a4674c93f836be57fd18b57125306efe82f3cda8", play_from=2200,
      input="1300:Start,1306:,1400:Start,1406:,1500:Start,1506:,1600:Start,1606:; loop 2000 40: " + ACT,
      note="NOT in play at frame 600: the logos cannot be skipped (title at ~1300), level 1 starts at ~2200. Exactness runs should use 4200 frames or more. Looked at: 600 logos, 2200-4200 level 1 in play."),
 dict(key="batman", set="holdout", rom=NES + "Batman - Return of the Joker (U).nes", mapper=69,
      sha256="24fb1cf2d308e07dbedadc3822ca07b2b48b7ebc1da0150e63203d2fdedfcc75", play_from=440,
      input="40:Start,46:,100:Start,106:,160:Start,166:,220:Start,226:,280:Start,286:; loop 440 40: " + ACT,
      note="Stage 1-1: runs right, shoots, jumps. Looked at: 600 and 3600 in play."),
]
doc = dict(schema=1, climb="NES-LAZY", model="C:/BrokenNes-work/cog/NES-LAZY/MODEL.md section 3",
           warm=600, timed=3000, cores=dict(cpu="FIX", ppu="FIX", apu="FIX"),
           rule="Timing only on set=bench. set=holdout is for exactness checks (twin, hashes) until merge time.", presets=P)
here = os.path.dirname(os.path.abspath(__file__))
with open(os.path.join(here, "presets.json"), "w", encoding="utf-8", newline="\n") as f: json.dump(doc, f, indent=1); f.write("\n")
print("wrote", len(P), "presets")
