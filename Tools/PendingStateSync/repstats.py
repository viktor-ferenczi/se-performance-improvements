"""repstats.py TICK_LOG [--from ISO] : summarizes the tick probe's replication fields per 10 s window
and splits the windows by whether a client was still waiting for replicables (pending > 1000)."""
import re, sys, statistics as st
rows = []
for line in open(sys.argv[1]):
    if "filter_ms=" not in line:
        continue
    if len(sys.argv) > 3 and line[:19] < sys.argv[3]:
        continue
    f = dict(re.findall(r"([a-z_/0-9]+)=([0-9.]+)", line))
    clients = re.findall(r"\[q=(\d+) due=(\d+) groups=(\d+) reps=(\d+) pend=(\d+)", line)
    checks = re.findall(r"dirty=(\d+) lost=(\d+) stuck=(\d+)", line)
    held = sum(int(h) for h in re.findall(r" held=(\d+)", line))
    pend = sum(int(c[4]) for c in clients)
    rows.append(dict(t=line[11:19], ups=float(f["ups"]), mean=float(f["mean_ms"]), su=float(f["sendupdate_ms"]),
                     fi=float(f["filter_ms"]), sch=float(f["schedule/t"]), snd=float(f["sendstate/t"]),
                     cre=float(f["create/t"]), pend=pend, n=len(clients),
                     atbase=sum(1 for c in clients if int(c[3]) > 10000),
                     lost=sum(int(c[1]) for c in checks), stuck=sum(int(c[2]) for c in checks), dirty=sum(int(c[0]) for c in checks), held=held,
                     lost_checks=int(f.get("lost_checks", 0)), lost_max=int(f.get("lost_max", 0)), held_max=int(f.get("held_max", 0))))
print(f"{'time':8} {'ups':>5} {'mean':>6} {'sendupd':>8} {'filter':>7} {'sched/t':>7} {'send/t':>6} {'create/t':>8} {'pend':>6} base dirty/lost/stuck")
for r in rows:
    print(f"{r['t']} {r['ups']:5.1f} {r['mean']:6.2f} {r['su']:8.3f} {r['fi']:7.3f} {r['sch']:7.0f} {r['snd']:6.0f} {r['cre']:8.1f} {r['pend']:6d} {r['atbase']}/{r['n']} {r['dirty']}/{r['lost']}/{r['stuck']}" + (f" every-tick lost_max={r['lost_max']} held_max={r['held_max']}" if r['lost_checks'] else ""))
for name, sel in (("pending>1000", [r for r in rows if r["pend"] > 1000]), ("settled", [r for r in rows if r["pend"] <= 1000 and r["n"]])):
    if sel:
        print(f"{name:13} windows={len(sel)} sendupdate_ms={st.mean(r['su'] for r in sel):.3f} filter_ms={st.mean(r['fi'] for r in sel):.3f} "
              f"schedule/t={st.mean(r['sch'] for r in sel):.0f} sendstate/t={st.mean(r['snd'] for r in sel):.0f} "
              f"lost={sum(r['lost'] for r in sel)} stuck={sum(r['stuck'] for r in sel)} held={sum(r['held'] for r in sel)} "
              f"lost_checks={sum(r['lost_checks'] for r in sel)} lost_max={max(r['lost_max'] for r in sel)} held_max={max(r['held_max'] for r in sel)}")
