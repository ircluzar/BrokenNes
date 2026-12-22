# ORC2 fix pass (after review REV-ORC2): leg lists for the fleet PC (DIAMOND paths) and the dev PC.
# usage: python -I mkfix.py OUTDIR   -> OUTDIR/legs_<set>.txt  (tag|args|env; {O} out dir, {T} tag; run by kit/legs.ps1)
import sys, os
out = sys.argv[1]; os.makedirs(out, exist_ok=True)
D = r'C:\brokennes\x86\data'; ST = r'C:\brokennes\x86\x64s\ORC2\st'
ENV = 'X86_JITSTAT=1;X86_JITSYNC=1;X86_JITHOT=64'
S = {  # state: (args, env)
 'sc':  (rf'--machine WIN98-P166 --hdd {D}\sc98\hd_scpairC_256.img --hdd2 {D}\sc98\hd_scpairD.img --cd {D}\sc98\starcraft_xp_cd1.iso --apu SB16_D072 --loadstate {D}\sc98\st_sbingame2.bin', 'X86_NONIC=1;' + ENV),
 'aoe': (rf'--machine WIN98-P166 --hdd {D}\aoe\hd_aoeC.img --hdd2 {D}\aoe\hd_aoeD.img --cd {D}\aoe\age_of_empires.iso --apu SB16_D072 --loadstate {D}\aoe\st_a23.bin', 'X86_NONIC=1;' + ENV),
 'qd':  (rf'--machine WIN98-P166 --hdd {D}\bench\quakedos.img --loadstate {ST}\qdos_p166_f4500.bin', 'X86_NONIC=1;' + ENV),
 'qp3': (rf'--machine WIN98-P166 --cpu P3 --hdd {D}\bench\quakedos.img --loadstate {ST}\qdos_p3_s301.bin', 'X86_NONIC=1;' + ENV),
 'q2fx': (rf'--machine WIN98-P3-866 --video fx5200 --mem 256 --apu SB16_D072 --hdd {D}\gametest\base.img --hdd2 {D}\gametest\quake2.n98d --loadstate {D}\gametest\q2_demostart.bin', 'X86_NONIC=1;' + ENV),
}
B = r'C:\BrokenNes-work\x86bench\states'
DEV = {
 'gf256': (rf'--machine WIN98-P166 --video geforce --apu SB16_D072 --hdd {B}\gf256_q2_c.img --cd C:\BrokenNes-work\x86_cds\quake2.cue --loadstate {B}\gf256_q2_timedemo.bin', ENV),
}
def leg(tag, st, extra, instr=100000000, tab=S):
    a, e = tab[st]
    return rf'{tag}|--x86oracle {a} --instr {instr} --log {{O}}\{{T}}.log {extra}|{e}'.replace(' |', '|')
sets = {}
# c: the tool defect (a chunk under the board batch): the review's three legs that ended rc 4, the chunk-16 one, and a plain run
sets['c'] = [leg('c_qd_x87any_c256', 'qd', '--mutant x87any --chunk 256'), leg('c_aoe_x87any_c256', 'aoe', '--mutant x87any --chunk 256'),
             leg('c_qd_x87_c256', 'qd', '--mutant x87 --chunk 256'), leg('c_qd_x87any_c16', 'qd', '--mutant x87any --chunk 16', 60000000),
             leg('c_qd_plain_c256', 'qd', '--chunk 256 --memevery 256', 30000000), leg('c_sc_plain_c256_strict', 'sc', '--chunk 256 --memevery 256 --strictflags', 30000000),
             leg('c_sc_alu_c256', 'sc', '--mutant alu --chunk 256'), leg('c_aoe_flag_c64', 'aoe', '--mutant flag --chunk 64', 60000000)]
# u: the blind spot: one float ulp (bit 40) and one double ulp (bit 11) in ST(0), by compare spacing
sets['u'] = [leg(f'u_{s}_b{b}_c{c}', s, f'--mutant x87any --x87bit {b} --chunk {c}') for s in ('qd', 'qp3', 'aoe', 'sc', 'q2fx') for b in (40, 11) for c in (65536, 16384, 4096, 1024)]
# k: every in-block kind added by the fix pass, at the x87 default spacing (4096), and the old ones again (the bisect changed)
sets['k'] = [leg(f'k_{s}_{k}', s, f'--mutant {k}' + (' --mutn 1' if k == 'mmx' else '')) for s in ('sc', 'aoe', 'qd', 'qp3', 'q2fx') for k in ('x87', 'x87any', 'x87exp', 'x87cw', 'x87top', 'x87tag', 'x87dc', 'mmx', 'segld', 'segov', 'seglim')]
sets['o'] = [leg(f'o_{s}_{k.replace("-", "")}', s, f'--mutant {k}') for s in ('sc', 'qd', 'q2fx') for k in ('alu', 'flag', 'store', 'codemark', 'codemark-ctl')]
# s: comparator: the double cache (rule R2, FDCBAD), the TLB control, mxcsr on a model without SSE (must say NOT MADE)
sets['s'] = [leg(f's_{s}_{k}', s, f'--mutant state:{k}', 40000000) for s in ('sc', 'qp3', 'q2fx') for k in ('fdc', 'tlb', 'mxcsr', 'fpr')] + \
            [leg(f's_{s}_old_{k}', s, f'--mutant state:{k} --compare old', 40000000) for s in ('qp3',) for k in ('mxcsr', 'fdc')]
# p: plain oracle with the new field, default spacing and --x87
sets['p'] = [leg(f'p_{s}_{n}', s, x, 300000000) for s in ('sc', 'aoe', 'qd', 'qp3', 'q2fx') for n, x in (('def', ''), ('x87', '--x87'))]
# id: the emulator is unchanged (x86boot, lane bin against the pinned reference)
def idleg(tag, st):
    a, e = S[st]
    return rf'{tag}|--x86boot {a} --frames 2000 --framelog {{O}}\{{T}}.fl --wav {{O}}\{{T}}.wav --savestate {{O}}\{{T}}.st|' + e.split(';' + ENV)[0]
sets['id'] = [idleg('id_sc', 'sc'), idleg('id_aoe', 'aoe'), idleg('id_qd', 'qd')]
# dev PC: GeForce 256 (no x87 block ran in the review's 50M window: longer, armed early and late)
sets['dev'] = [leg(f'd_gf256_{k}_{t}', 'gf256', f'--mutant {k} --mutat {at}', 300000000, DEV) for k in ('x87any', 'x87') for t, at in (('a20', 20000000), ('a150', 150000000))] + \
              [leg('d_gf256_x87_def', 'gf256', '--x87', 300000000, DEV)]
for n, l in sets.items(): open(os.path.join(out, f'legs_{n}.txt'), 'w', newline='\n').write('\n'.join(l) + '\n')
print({n: len(l) for n, l in sets.items()})
