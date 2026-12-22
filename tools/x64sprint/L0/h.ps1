$d='C:\brokennes\x86\data'
foreach($f in 'geforce\q2.img','gametest\q2_demostart.bin','gametest\quake2.n98d','gametest\base.img','fx5\Win98_FX5200.img','bench\quakedos.img','trickle\vd_hd_q2.img','trickle\vd_st_q16.bin','trickle\qdos_p166_f4500.bin','geforce\quake2.bin','gate\hd_ipx.img'){ if(Test-Path "$d\$f"){ "$f " + (Get-FileHash "$d\$f").Hash.ToLower() } else { "$f MISSING" } }
