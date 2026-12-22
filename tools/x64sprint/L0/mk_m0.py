# Build the M0 golden set from the L0 runs: reports/L0/golden/*.hashes, reports/L0/m0_legs.json, per-state manifests, aggregate manifest update.
import json, os, re, hashlib, shutil, glob, time
L = 'C:/BrokenNes-work/x64sprint/L0'; X = 'C:/BrokenNes-work/x64sprint'; REP = X + '/reports/L0'
os.makedirs(REP + '/golden', exist_ok=True); os.makedirs(REP + '/census', exist_ok=True); os.makedirs(REP + '/boots', exist_ok=True)
legs = {}
def parse_sum(path, pc):
    for ln in open(path, encoding='utf-8-sig'):
        p = ln.split()
        if not p: continue
        d = dict(kv.split('=', 1) for kv in p[1:] if '=' in kv); d['pc'] = pc; d['set'] = os.path.basename(os.path.dirname(path))
        # 'ms' (framelog sum) and the wall seconds are dropped on purpose: every L0 run shared its PC with other jobs, so they are not timings.
        d.pop('ms', None)
        if 'instr' in d: d['guest_cycles'] = d.pop('instr')   # framelog column 3 = guest Cycle delta (cost-model cycles), NOT retired instructions
        legs[p[0]] = d
for s, pc in (('m0a', 'OPAL'), ('cen', 'OPAL'), ('s3', 'OPAL'), ('orc', 'OPAL'), ('bn', 'OPAL'), ('g0', 'SAPPHIRE'), ('g1', 'SAPPHIRE'), ('g2', 'OPAL'), ('sd', 'OPAL')):
    f = f'{L}/runs/{s}/sum.txt'
    if os.path.exists(f):
        if s == 'cen':   # the cen set re-ran voodoo_jit / qdos_p166_jit on OPAL: keep them as cross-PC legs
            tmp = dict(legs); legs.clear(); parse_sum(f, pc)
            for k in ('voodoo_jit', 'qdos_p166_jit'):
                if k in legs: legs[k + '@OPAL'] = legs.pop(k)
            tmp.update(legs); legs.clear(); legs.update(tmp)
        else: parse_sum(f, pc)
for t in ('w2k_jit', 'w2k_jit_rtc', 'w2k_nojit', 'w2kcd_jit', 'w2kcd_jit_b', 'w2kcd_nojit'):
    f = f'{L}/w2k/{t}.fl'
    if not os.path.exists(f): continue
    rows = [x.split() for x in open(f) if x[0] != '#']; h = ''.join(r[3] for r in rows).encode()
    legs[t] = dict(rc='0', frames=str(len(rows)), pic=hashlib.md5(h).hexdigest()[:10], picsha=hashlib.sha256(h).hexdigest()[:16], last=rows[-1][3],
                   guest_cycles=str(sum(int(r[2]) for r in rows)), pc='DEV', set='w2k')
    open(f'{L}/w2k/{t}.hashes', 'w').write('\n'.join(r[3] for r in rows) + '\n')
def hl(tag):
    # the hash list of THIS leg: taken from the leg's own run set (a failed earlier attempt in another set leaves an empty file with the same name)
    t = tag.split('@')[0]; st = legs[tag]['set']
    p = (f'{L}/w2k/' if st == 'w2k' else f'{L}/runs/{st}/') + t + '.hashes'
    n = sum(1 for x in open(p) if x.strip()) if os.path.exists(p) else 0
    if n != int(legs[tag]['frames']): raise SystemExit(f'hash list of {tag} has {n} lines, leg has {legs[tag]["frames"]} frames: {p}')
    return p
for f in glob.glob(REP + '/golden/*.hashes'): os.remove(f)   # regenerate from scratch (no stale files)
G = {}   # golden id -> definition
def gold(gid, jit, same=(), nojit=None, **kw):
    if jit not in legs or legs[jit].get('rc') != '0' or int(legs[jit].get('frames', 0)) == 0: print('SKIP (not measured cleanly):', gid, jit); return
    a = legs[jit]; e = dict(kw); e.update(frames=int(a['frames']), pic_md5_10=a['pic'], pic_sha256_16=a['picsha'], last_frame_hash=a['last'], guest_cycles_total=int(a['guest_cycles']))
    for k in ('wav', 'wavsha', 'state'):
        if k in a: e[{'wav': 'wav_md5_10', 'wavsha': 'wav_sha256_16', 'state': 'savestate_sha256_16'}[k]] = a[k]
    e['measured_on'] = a['pc']; e['bin'] = 'ref8c05 (8c05d286)'
    rep = [s for s in same if s in legs and legs[s].get('rc') == '0']
    e['repeats_identical'] = {s: (legs[s]['picsha'] == a['picsha'] and legs[s]['guest_cycles'] == a['guest_cycles']) for s in rep}
    if nojit and nojit in legs and legs[nojit].get('rc') == '0' and int(legs[nojit].get('frames', 0)) > 0:
        n = legs[nojit]; e['interp_agrees'] = (n['picsha'] == a['picsha'] and n['guest_cycles'] == a['guest_cycles'] and n.get('wavsha') == a.get('wavsha') and n.get('state') == a.get('state'))
        e['interp_leg'] = nojit
    else: e['interp_agrees'] = None
    src = hl(jit); dst = f'{REP}/golden/{gid}_{a["frames"]}.hashes'
    open(dst, 'wb').write(('\n'.join(x.strip() for x in open(src) if x.strip()) + '\n').encode())   # LF only, so the SHA-256 is the same in git (m0/golden/.gitattributes: -text)
    e['hash_list'] = dst; e['hash_list_sha256'] = hashlib.sha256(open(dst, 'rb').read()).hexdigest()
    hh = ''.join(x.strip() for x in open(dst)).encode()   # self-check: the list must recompute to the leg's pic value
    if hashlib.md5(hh).hexdigest()[:10] != a['pic']: raise SystemExit(f'hash list {dst} does not recompute to pic {a["pic"]}')
    G[gid] = e
D = r'C:\brokennes\x86\data'
gold('sc98', 'sc_jit', ('sc_census', 'sc_cen_a', 'sc_cen_b', 'sc_s3pci0', 'sc_s3pci1'), 'sc_nojit', env={'X86_NONIC': '1'}, args='--x86boot --machine WIN98-P166 --hdd sc98/hd_scpairC_256.img --hdd2 sc98/hd_scpairD.img --cd sc98/starcraft_xp_cd1.iso --loadstate sc98/st_sbingame2.bin --apu SB16_D072 --frames 2000')
gold('aoe', 'aoe_jit', ('aoe_census', 'aoe_cen_a', 'aoe_cen_b', 'aoe_s3pci0'), 'aoe_nojit', env={'X86_NONIC': '1'}, args='--x86boot --machine WIN98-P166 --hdd aoe/hd_aoeC.img --hdd2 aoe/hd_aoeD.img --cd aoe/age_of_empires.iso --loadstate aoe/st_a23.bin --apu SB16_D072 --frames 2000')
gold('gf256', 'gf256_jit', ('gf256_jit_b', 'gf256_census', 'gf256_cen_a', 'gf256_cen_b'), 'gf256_nojit', env={}, args='--x86boot --machine WIN98-P166 --video geforce --apu SB16_D072 --hdd geforce/q2.img (= gf256_q2_c.img) --cd geforce/quake2.cue --loadstate gf256_q2_timedemo.bin --frames 2000')
gold('q2', 'q2fx_jit', ('q2fx_jit_b',), 'q2fx_nojit', env={'X86_NONIC': '1'}, args='--x86boot --machine WIN98-P3-866 --video fx5200 --mem 256 --apu SB16_D072 --hdd gametest/base.img (= q2_win98_fx5200_2gb.img) --hdd2 gametest/quake2.n98d (= q2_game.n98d) --loadstate q2_demostart.bin --frames 150')
gold('voodoo', 'voodoo_jit', ('voodoo_jit@OPAL', 'voodoo_census', 'voodoo_cen_a', 'voodoo_cen_b'), 'voodoo_nojit', env={'X86_NONIC': '1'}, args='--x86boot --machine WIN98-P166-VOODOO --hdd voodoo_hd_q2.img --cd geforce/quake2.cue --loadstate voodoo_st_q16.bin --frames 2000')
for gid, t, cpu in (('qdos', 'p166', ''), ('qdos_386', '386', '--cpu 386DX+387 '), ('qdos_486', '486dx2', '--cpu 486DX2 '), ('qdos_dx4', '486dx4', '--cpu 486DX4 '), ('qdos_p2', 'p2', '--cpu P2 '), ('qdos_p3', 'p3', '--cpu P3 ')):
    gold(gid, f'qdos_{t}_jit', (f'qdos_{t}_jit@OPAL', f'qdos_{t}_jit_b', f'qdos_{t}_census', f'qdos_{t}_cen_a', f'qdos_{t}_cen_b'), f'qdos_{t}_nojit', env={'X86_NONIC': '1'}, args=f'--x86boot --machine WIN98-P166 {cpu}--hdd bench/quakedos.img (= qdos_quakedos.img) --loadstate <state> --frames 2000')
gold('boot_win98', 'w98boot', ('w98boot_b', 'w98boot_vl'), 'w98boot_nojit', env={}, args='--x86boot --machine WIN98-P166 --hdd gate/hd_ipx.img --mac 2 --frames 12500   (cold boot, no state)',
     fixed_frame=12499, desktop_frame=2703, desktop_frame_hash='DBD2A0B8487C5E21',
     desktop_note='frame 2703 = first frame of the finished desktop with the Welcome to Windows 98 dialog (clock 12:00 PM), held 1631 frames; the clock redraws at 4334 (12:01) and 8539 (12:02). Screenshots reports/L0/boots/w98_f02800.png, w98_f04400.png, w98_f08600.png',
     s3pcibus='pictures identical with X86_S3PCIBUS unset (PCI, CR36=1Ah) and =0 (VL): leg w98boot_vl; only the end savestate differs (1f581f2435dfc821 with =0). Gate runs leave it unset.')
gold('boot_freedos', 'fdboot', ('fdboot_b',), 'fdboot_nojit', env={'X86_NONIC': '1'}, args='--x86boot --machine WIN98-P166 --hdd bench/quakedos.img --frames 4500   (cold boot, no state)',
     fixed_frame=4499, desktop_frame=860, desktop_note='FreeDOS boots and AUTOEXEC starts Quake: 720x400 text until frame 859, mode 13h (shown 640x400) from frame 860. Screenshots reports/L0/boots/fd_f*.png. Frame 4500 is where qdos_p166_f4500.bin was saved.')
gold('boot_win2k_cd', 'w2kcd_jit', ('w2kcd_jit_b',), 'w2kcd_nojit', env={}, args='--x86boot --machine win2k-p3-866 --hdd x86_win2k/hd_w2k.img --cd x86_win2k/win2000_pro_sp4_nokey.iso --rtc 2026-12-06T12:00:00 --frames 6000   (cold boot from the key-free CD, no state)',
     fixed_frame=5999, desktop_frame=1127, desktop_frame_hash='F340F434534EDD55',
     desktop_note='NOT the Windows 2000 desktop: the only disk that boots to the desktop is key-bearing (x86_win2k/finish, never opened). This leg is the NT kernel booting into text-mode Setup; frame 1127 = the partition list screen (final picture). Screenshot reports/L0/boots/w2kcd_end.png. --rtc is pinned because the NT preset starts the RTC at the host date.',
     inputs_sha256={'hd_w2k.img': '274fbb979251bcaceab594dd89d5adfec310e8851e320b5b5f90fd5f18d76149', 'win2000_pro_sp4_nokey.iso': '643f3e82e25b889f294cf2ad6d8a2990a47f86d64828fea0be26cab4ef4a7754'})
gold('win2k_st_eula', 'w2k_jit', ('w2k_jit_rtc',), 'w2k_nojit', env={}, args='--x86boot --machine win2k-p3-866 --hdd x86_win2k/hd_w2k.img --cd x86_win2k/win2000_pro_sp4_nokey.iso --loadstate x86_win2k/st_eula.bin --frames 2000',
     desktop_note='GUI Setup at the License Agreement page (key-free state). Weak leg: only the caret blinks (2 distinct pictures); identical with and without --rtc.',
     inputs_sha256={'st_eula.bin': '207266a771d738a0c89dfa5b62d0261c081c46adaea8702edeea8750632e928f'})
json.dump({'generated': time.strftime('%Y-%m-%d %H:%M:%S'), 'ref_bin': 'ref8c05', 'ref_commit': '8c05d286943ffe515b2fb92bdeb70d532265ea64', 'ref_dll_sha256': '495a5895eaab9dc3dfac9f112e820bd901fa905c5365cfcb56ef798d36d8ae76',
           'units': 'guest_cycles = sum of the framelog column 3 = guest Cycle delta (cost-model cycles), not retired instructions. No timing fields: L0 runs shared their PCs.',
           'hash_convention': 'pic_md5_10 = first 10 hex of MD5 over the concatenated 16-hex per-frame --framelog hashes (r9 sum.ps1 convention); pic_sha256_16 = first 16 hex of SHA-256 over the same string; wav_* = MD5/SHA-256 of the --wav file',
           'golden': G, 'legs': legs}, open(REP + '/m0_legs.json', 'w'), indent=1)
# census files
for f in glob.glob(f'{L}/runs/cen/*_cen_a.txt') + glob.glob(f'{L}/runs/g1/gf256_cen_a.txt'):
    shutil.copyfile(f, f'{REP}/census/' + os.path.basename(f).replace('_cen_a', '_census'))
# boots screenshots
for s, d in (('runs/shots/w98shots/f02800.png', 'w98_f02800.png'), ('runs/shots/w98shots/f04400.png', 'w98_f04400.png'), ('runs/shots/w98shots/f08600.png', 'w98_f08600.png'), ('runs/shots/w98shots/f02000.png', 'w98_f02000.png'),
             ('runs/shots/fdshots/f00600.png', 'fd_f00600.png'), ('runs/shots/fdshots/f00900.png', 'fd_f00900.png'), ('runs/shots/fdshots/f04499.png', 'fd_f04499.png'), ('w2k/w2kcd_jit.png', 'w2kcd_end.png'), ('w2k/w2k_jit.png', 'w2k_eula_end.png')):
    if os.path.exists(f'{L}/{s}'): shutil.copyfile(f'{L}/{s}', f'{REP}/boots/{d}')
# manifests
mp = X + '/states_manifest.json'; man = json.load(open(mp, encoding='utf-8'))
man['ref_commit'] = '8c05d286943ffe515b2fb92bdeb70d532265ea64'; man['ref_bin'] = 'ref8c05 (fleet C:/brokennes/x86/bin/ref8c05; refbuild/8c05d286/REFBUILD.txt)'
man['s3pcibus_rule'] = ('G1 rule (measured by L0 on ref8c05): CR36 is carried in the savestate, so --loadstate legs give identical pictures, sound and end state with X86_S3PCIBUS unset, =0 and =1 '
                        '(legs sc_s3pci0/sc_s3pci1/aoe_s3pci0). No pin on loadstate legs. Cold-boot legs: X86_S3PCIBUS is left unset (the gate convention); the Win98 cold boot gives the same pictures with =0, only the end state differs.')
ids = {s['id']: s for s in man['states']}
alias = {'sc98_soak': 'sc98', 'aoe_soak': 'aoe', 'gate_boot_hd_ipx': 'boot_win98'}
for s in man['states']:
    g = G.get(s['id']) or G.get(alias.get(s['id'], ''))
    if g: s['m0_ref8c05'] = g
for nid, desc in (('boot_freedos', 'FreeDOS cold boot into the Quake timedemo (bench/quakedos.img)'), ('boot_win2k_cd', 'Windows 2000 text-mode Setup cold boot from the key-free CD (NT kernel)'), ('win2k_st_eula', 'Windows 2000 GUI Setup, License Agreement page (key-free state)')):
    if nid in G and nid not in ids: man['states'].append({'id': nid, 'game_os': desc, 'state': {'path': None, 'note': 'see m0_ref8c05.args'}, 'm0_ref8c05': G[nid], 'used_by': ['M0 boot golden (L0)']})
    elif nid in G: ids[nid]['m0_ref8c05'] = G[nid]
man['generated_m0'] = time.strftime('%Y-%m-%d %H:%M:%S')
json.dump(man, open(mp, 'w', encoding='utf-8'), indent=1)
md = 'C:/BrokenNes-work/x86bench/states/manifests'; os.makedirs(md, exist_ok=True)
for s in man['states']:
    json.dump(dict(s, ref_commit=man['ref_commit'], s3pcibus_rule=man['s3pcibus_rule']), open(f"{md}/{s['id']}.manifest.json", 'w', encoding='utf-8'), indent=1)
print('golden', len(G), 'legs', len(legs), 'states', len(man['states']), 'with m0', sum('m0_ref8c05' in s for s in man['states']))
for k, e in G.items(): print('%-14s fr=%-5d pic=%s wav=%s interp=%s repeats=%s' % (k, e['frames'], e['pic_md5_10'], e.get('wav_md5_10', '-'), e['interp_agrees'], e['repeats_identical']))
