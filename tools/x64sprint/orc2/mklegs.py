# ORC2 leg generator (from the SWEEP lane's mklegs.py): python -I mklegs.py dev|fleet OUTDIR [ids]
# Writes legs_<set>.txt (tag|args|env) for run.ps1. States = every state in states_manifest.json outside x86_win2k/finish.
import sys, os
prof, out = sys.argv[1], sys.argv[2]
if prof == 'dev':
    S = r'C:\BrokenNes-work\x86bench\states'; CD = r'C:\BrokenNes-work\x86_cds'; W = r'C:\BrokenNes-work\x86_win2k'
    P = dict(SC_C=S+r'\hd_scpairC_256.img', SC_D=S+r'\hd_scpairD.img', SC_CD=CD+r'\starcraft_xp_cd1.iso', SC_ST=S+r'\sc98_st_sbingame2.bin',
             AOE_C=S+r'\hd_aoeC.img', AOE_D=S+r'\hd_aoeD.img', AOE_CD=CD+r'\age_of_empires.iso', AOE_ST=S+r'\aoe_st_a23.bin',
             GF_C=S+r'\gf256_q2_c.img', Q2CUE=CD+r'\quake2.cue', GF_ST=S+r'\gf256_q2_timedemo.bin',
             FX_C=S+r'\q2_win98_fx5200_2gb.img', FX_D=S+r'\q2_game.n98d', FX_ST=S+r'\q2_demostart.bin',
             VD_C=S+r'\voodoo_hd_q2.img', VD_ST=S+r'\voodoo_st_q16.bin', QD=S+r'\qdos_quakedos.img', QST=S,
             IPX=r'C:\BrokenNes-work\sc98\hd_ipx.img', W2K_HD=W+r'\hd_w2k.img', W2K_CD=W+r'\win2000_pro_sp4_nokey.iso', W2K_EULA=W+r'\st_eula.bin',
             DMA_C=r'C:\BrokenNes-work\sc98\pair\hd_scpairC_dmastates_base.img')
    PAIR = r'C:\BrokenNes-work\sc98\pair'
else:   # fleet kit layout (C:\brokennes\x86\data)
    D = r'C:\brokennes\x86\data'
    P = dict(SC_C=D+r'\sc98\hd_scpairC_256.img', SC_D=D+r'\sc98\hd_scpairD.img', SC_CD=D+r'\sc98\starcraft_xp_cd1.iso', SC_ST=D+r'\sc98\st_sbingame2.bin',
             AOE_C=D+r'\aoe\hd_aoeC.img', AOE_D=D+r'\aoe\hd_aoeD.img', AOE_CD=D+r'\aoe\age_of_empires.iso', AOE_ST=D+r'\aoe\st_a23.bin',
             GF_C=D+r'\geforce\q2.img', Q2CUE=D+r'\geforce\quake2.cue', GF_ST='',
             FX_C=D+r'\gametest\base.img', FX_D=D+r'\gametest\quake2.n98d', FX_ST=D+r'\gametest\q2_demostart.bin',
             VD_C=D+r'\trickle\vd_hd_q2.img', VD_ST=D+r'\trickle\vd_st_q16.bin', QD=D+r'\bench\quakedos.img', QST=D+r'\trickle',
             IPX=D+r'\gate\hd_ipx.img', W2K_HD='', W2K_CD='', W2K_EULA='', DMA_C='')
    PAIR = D + r'\sc98'
N = 'X86_NONIC=1'
SCM = '--machine WIN98-P166 --hdd %(SC_C)s --hdd2 %(SC_D)s --cd %(SC_CD)s --apu SB16_D072' % P
# id: (machine args, env, state or None for a cold boot, golden frames, family, extra boot-only args)
F = {
 'sc':      (SCM, N, P['SC_ST'], 2000, 'sc', ''),
 'aoe':     ('--machine WIN98-P166 --hdd %(AOE_C)s --hdd2 %(AOE_D)s --cd %(AOE_CD)s --apu SB16_D072' % P, N, P['AOE_ST'], 2000, 'aoe', ''),
 'gf256':   ('--machine WIN98-P166 --video geforce --apu SB16_D072 --hdd %(GF_C)s --cd %(Q2CUE)s' % P, '', P['GF_ST'], 2000, 'gf256', ''),
 'q2fx':    ('--machine WIN98-P3-866 --video fx5200 --mem 256 --apu SB16_D072 --hdd %(FX_C)s --hdd2 %(FX_D)s' % P, N, P['FX_ST'], 150, 'q2fx', ''),
 'voodoo':  ('--machine WIN98-P166-VOODOO --hdd %(VD_C)s --cd %(Q2CUE)s' % P, N, P['VD_ST'], 2000, 'voodoo', ''),
 'qdos_p166':   ('--machine WIN98-P166 --hdd %(QD)s' % P, N, P['QST']+r'\qdos_p166_f4500.bin', 2000, 'qdos', ''),
 'qdos_386':    ('--machine WIN98-P166 --cpu 386DX+387 --hdd %(QD)s' % P, N, P['QST']+r'\qdos_386_s30000.bin', 2000, 'qdos', ''),
 'qdos_486dx2': ('--machine WIN98-P166 --cpu 486DX2 --hdd %(QD)s' % P, N, P['QST']+r'\qdos_486dx2_s9000.bin', 2000, 'qdos', ''),
 'qdos_486dx4': ('--machine WIN98-P166 --cpu 486DX4 --hdd %(QD)s' % P, N, P['QST']+r'\qdos_486dx4_s6000.bin', 2000, 'qdos', ''),
 'qdos_p2':     ('--machine WIN98-P166 --cpu P2 --hdd %(QD)s' % P, N, P['QST']+r'\qdos_p2_s701.bin', 2000, 'qdos', ''),
 'qdos_p3':     ('--machine WIN98-P166 --cpu P3 --hdd %(QD)s' % P, N, P['QST']+r'\qdos_p3_s301.bin', 2000, 'qdos', ''),
 'w98boot': ('--machine WIN98-P166 --hdd %(IPX)s' % P, '', None, 12500, 'w98boot', '--mac 2'),
 'fdboot':  ('--machine WIN98-P166 --hdd %(QD)s' % P, N, None, 4500, 'fdboot', ''),
 # the extra sc98/pair states (no M0 golden: oracle only)
 'sbmenu':  (SCM, N, PAIR + r'\st_sbmenu.bin', 0, 'x', ''),
 'camp1':   (SCM, N, PAIR + r'\st_camp1.bin', 0, 'x', ''),
 'sby':     (SCM, N, PAIR + r'\st_sby.bin', 0, 'x', ''),
}
if prof == 'dev':
    F['w2kcd'] = ('--machine win2k-p3-866 --hdd %(W2K_HD)s --cd %(W2K_CD)s' % P, '', None, 6000, 'w2k', '--rtc 2026-12-06T12:00:00')
    F['w2keula'] = ('--machine win2k-p3-866 --hdd %(W2K_HD)s --cd %(W2K_CD)s' % P, '', P['W2K_EULA'], 2000, 'w2k', '')
    DM = SCM.replace(P['SC_C'], P['DMA_C'])   # the two DMA-sound states were saved on their own C disk (SWEEP finding M1)
    F['dmaingame'] = (DM, N, PAIR + r'\st_dmaingame.bin', 0, 'x', '')
    F['dmamenu'] = (DM, N, PAIR + r'\st_dmamenu.bin', 0, 'x', '')
else:
    del F['gf256']
only = sys.argv[3].split(',') if len(sys.argv) > 3 else list(F)
def env(*parts): return ';'.join(p for p in parts if p)
def w(name, lines):
    open(os.path.join(out, 'legs_%s.txt' % name), 'w', newline='\n').write('\n'.join(lines) + '\n')
COLD = r'{O}\..\cold\%s_cold.st'   # made by set "cold": frame-1 states of the cold boots (the oracle needs --loadstate)
def st(i): return F[i][2] or (COLD % i)
ids = [i for i in F if i in only]
w('cold', ['%s_cold|--x86boot %s %s --frames 1 --framelog {O}\\{T}.fl --savestate {O}\\{T}.st|%s' % (i, F[i][0], F[i][5], F[i][1]) for i in ids if F[i][2] is None])
# item 3: the wide oracle, il against interp. ow = 1 G, synchronous compile, JITHOT 64 (97-100% compiled: SWEEP M4); owd = 300 M, the shipping
# compile policy (background, default JITHOT)
OJ = 'X86_JITSTAT=1;X86_JITSYNC=1'
def orc(i, n, extra=''): return '--x86oracle %s --loadstate %s --instr %d --log {O}\\{T}.log%s' % (F[i][0], st(i), n, extra)
w('ow', ['ow_%s|%s|%s' % (i, orc(i, 1000000000), env(F[i][1], OJ, 'X86_JITHOT=64')) for i in ids])
w('owd', ['owd_%s|%s|%s' % (i, orc(i, 300000000), env(F[i][1], 'X86_JITSTAT=1')) for i in ids])
# item 2: planted errors. In compiled code (alu flag x87 store codemark), the codemark control, the device byte, the old EBX flip, and one
# state error per field class. 100 M instructions, error armed at 50 M (state errors: 40 M, at 20 M).
MUT = ['alu', 'flag', 'x87', 'store', 'codemark', 'codemark-ctl', 'dev', 'ebx']
STM = ['foldflags', 'eflags', 'fpr', 'fpexp', 'ftop', 'ftag', 'fcw', 'fsw', 'fop', 'mmx', 'xmm', 'mxcsr', 'cr4', 'cr2', 'dr', 'msr', 'segbase', 'seglimit', 'gdt', 'tsc']
mut = []
for i in ids:
    if i in ('sc', 'aoe', 'qdos_p166', 'qdos_p3', 'gf256', 'voodoo', 'w98boot', 'w2kcd'):
        for m in MUT: mut.append('mut_%s_%s|%s|%s' % (i, m.replace('-', ''), orc(i, 100000000, " --mutant " + m), env(F[i][1], OJ, 'X86_JITHOT=64')))
    if i in ('sc', 'qdos_p3'):
        for m in STM: mut.append('mst_%s_%s|%s|%s' % (i, m, orc(i, 40000000, ' --mutant state:' + m), env(F[i][1], OJ, 'X86_JITHOT=64')))
    if i in ('sc', 'qdos_p166'):   # what the OLD field list does with the same errors
        for m in ('x87', 'state:fpr', 'state:cr4', 'state:mxcsr', 'dev'): mut.append('mold_%s_%s|%s|%s' % (i, m.replace(':', ''), orc(i, 100000000, " --compare old --mutant " + m), env(F[i][1], OJ, 'X86_JITHOT=64')))
w('mut', mut)
# item 4: the four default-on switches the sweep missed, each OFF, against the SWEEP lane's default legs (same args, pinned reference bin)
def boot(i, frames, wav=True):
    a = '--x86boot %s %s' % (F[i][0], F[i][5])
    if F[i][2]: a += ' --loadstate ' + F[i][2]
    a += ' --frames %d --framelog {O}\\{T}.fl' % frames
    if wav and '--apu' in F[i][0]: a += ' --wav {O}\\{T}.wav'
    return a + ' --savestate {O}\\{T}.st'
SW = ['', 'X86_SEGLAZY=0', 'X86_SUPERB=0', 'X86_ACCFIX=0', 'X86_M7LO=0']
ACC = ['X86_ACCFIXMASK=2E', 'X86_ACCFIXMASK=2D', 'X86_ACCFIXMASK=2B', 'X86_ACCFIXMASK=27', 'X86_ACCFIXMASK=0F']   # one X86_ACCFIX part off at a time
def tagof(s): return (s.split('=')[0][4:].lower() + s.split('=')[1].lower()) if s else 'def'
sw4, acc = [], []
for i in ids:
    if F[i][4] == 'x': continue
    fr = F[i][3] if F[i][2] is None or i in ('q2fx', 'w2keula') else 6000
    for s in SW: sw4.append('%s_%s|%s|%s' % (i, tagof(s), boot(i, fr), env(F[i][1], s)))
    for s in ACC: acc.append('%s_%s|%s|%s' % (i, tagof(s), boot(i, fr), env(F[i][1], s)))
w('sw4', sw4); w('acc', acc)
