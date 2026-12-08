#!/usr/bin/env python3
"""Erzeugt STATUS.md aus status/roadmap.json und status/comments.json.
Aufruf im Wurzelverzeichnis der Branch `status`:  python3 tools/render_status.py
Nur Standardbibliothek. Erfindet nichts: leere Felder werden als „unbekannt“ bzw. „—“ gezeigt."""
import json, pathlib

root = pathlib.Path(__file__).resolve().parent.parent
rm = json.loads((root / "status/roadmap.json").read_text(encoding="utf-8"))
cm = json.loads((root / "status/comments.json").read_text(encoding="utf-8"))

LABEL = {"planned": "geplant", "in-progress": "in Arbeit", "review": "wartet auf Review",
         "ok": "OK", "fix": "FIX nötig", "blocker": "BLOCKER", "deferred": "zurückgestellt"}
ICON = {"planned": "⚪", "in-progress": "🔵", "review": "🟣", "ok": "🟢", "fix": "🟠", "blocker": "🔴", "deferred": "⏸️"}

def esc(t):
    return str(t).replace("|", "\\|").replace("\n", " ")

m = rm["meta"]; h = m["head"]
pk = {p["id"]: p for p in rm["packages"]}
out = []
a = out.append
a("# KCD2 Koop · Status und Roadmap")
a("")
a(f"Stand: {m['updated_at']} ({m['timezone']}) · aktualisiert von {m['updated_by']}")
a("")
a(f"**Beobachteter Branch:** `{m['tracked_branch']}` · **HEAD:** `{h['short']}` ({h['sha']}) „{h['subject']}“, {h['committed_at']}")
a(f"HEAD geprüft: {'ja' if h['reviewed'] else 'nein'}. {h.get('note','')}")
a("")
a("Maschinenlesbar: [`status/roadmap.json`](status/roadmap.json) · Kommentare: [`status/comments.json`](status/comments.json)")
a("")
a("## So lesen und pflegen")
a("")
a("Alle Beteiligten (Lasse, Grok Bot, ChatGPT, Codex, Cursor) arbeiten mit demselben Stand. Die Datei `status/roadmap.json` ist die Quelle der Wahrheit, diese Datei ist nur ihre Ansicht.")
a("")
a("- **Lesen:** `status/roadmap.json` (Phasen, Pakete, Funde, Tests, Entscheidungen) und `status/comments.json` (Kommentare). Raw-URL: `https://raw.githubusercontent.com/Cxsmxs-afk/KingdomCome-Together/status/status/roadmap.json`.")
a("- **Schreiben nur auf der Branch `status`.** Codex und Cursor dürfen (1) einen Eintrag am Ende von `status/comments.json` anhängen und (2) den `status` ihres Pakets in `status/roadmap.json` ändern (zulässige Werte: `planned`, `in-progress`, `review`, `ok`, `fix`, `blocker`, `deferred`), dazu `commit`, `verdict`, `findings`, `tests`, `lean` des Pakets und `meta.updated_at`/`meta.head`.")
a("- **Nie** `private/world-join`, `main` oder andere Branches durch Status-Pflege anfassen. Kein Merge, kein PR, kein Force-Push.")
a("- **Nur belegte Fakten.** Jeder Fund mit `Datei:Zeile`, jede Zahl mit Commit und Quelle. Unbekanntes bleibt leer oder steht in `meta.unknown`. Nichts schätzen.")
a("- **Kommentar-Format:** `{\"id\": \"c002\", \"author\": \"Codex\", \"at\": \"2026-12-08T21:00:00+01:00\", \"package\": \"H04\", \"text\": \"…\"}`. `author` ist einer von Grok Bot, ChatGPT, Codex, Cursor, Lasse. `package` ist optional. Zeiten mit Europe/Berlin-Offset.")
a("- **Nach jeder Änderung:** `python3 tools/render_status.py` ausführen und `STATUS.md` mitcommitten. Grok Bot spiegelt den Stand dieser Dateien auf die Seite „KCD2 Koop – Live-Roadmap“. Wer keinen Zugriff auf die Seite hat, liest einfach die Dateien hier.")
a("")
a("## Phasen")
a("")
a("| Phase | Pakete | Stand |")
a("| --- | --- | --- |")
for ph in rm["phases"]:
    ids = ph["package_ids"]
    if ids:
        ok = sum(1 for i in ids if pk[i]["status"] == "ok")
        cell = " ".join(f"{ICON[pk[i]['status']]} {i}" for i in ids)
        stand = f"{ok} von {len(ids)} OK"
    else:
        cell = "—"; stand = "noch keine Pakete definiert"
    a(f"| {esc(ph['title'])} | {cell} | {stand} |")
a("")
a("Legende: " + " · ".join(f"{ICON[k]} {v}" for k, v in LABEL.items()))
a("")
a("## Pakete")
a("")
a("| ID | Lane | Titel | Status | Urteil | Commit |")
a("| --- | --- | --- | --- | --- | --- |")
for p in rm["packages"]:
    c = p["commit"][:8] if p["commit"] else "—"
    a(f"| {p['id']} | {p['lane']} | {esc(p['title'])} | {ICON[p['status']]} {LABEL[p['status']]} | {p['verdict'] or '—'} | {c} |")
a("")
a("## Offene Funde")
a("")
openf = [(p["id"], f) for p in rm["packages"] for f in p["findings"] if f["state"] == "open"]
if openf:
    a("| Paket | Stufe | Stelle | Fund |")
    a("| --- | --- | --- | --- |")
    for pid, f in openf:
        a(f"| {pid} | {f['severity']} | `{f['file_line']}` | {esc(f['text'])} |")
else:
    a("Keine offenen Funde eingetragen.")
a("")
a("## Pakete im Detail")
for p in rm["packages"]:
    a("")
    a(f"### {p['id']} · {p['title']}")
    a(f"Lane: {p['lane']} · Status: {ICON[p['status']]} {LABEL[p['status']]}" + (f" · Urteil: {p['verdict']}" if p["verdict"] else "") + (f" · Commit: `{p['commit'][:8]}`" if p["commit"] else ""))
    a("")
    a(p["summary"])
    if p["tests"]["summary"]:
        a("")
        a("Tests: " + p["tests"]["summary"])
    if p["lean"]:
        l = p["lean"]
        a("")
        a(f"Lean: {l['files']} Dateien, +{l['added']}/−{l['deleted']}, netto {l['net']:+d}. {l['note']}")
    if p["notes"]:
        a("")
        a("Hinweis: " + p["notes"])
a("")
a("## Testwerte")
a("")
a("| Stand | Native | FF-Replays | Rig-Python | .NET | Quelle |")
a("| --- | --- | --- | --- | --- | --- |")
for t in rm["tests"]["totals"]:
    nat = f"{t['native_pass']}/{t['native_fail']}" if t["native_pass"] is not None else "unbekannt"
    a(f"| {t['label']} | {nat} | {t['ff_replays'] or '—'} | {t['rig_python'] or '—'} | {t['dotnet'] or '—'} | {t['measured_by'] or '—'} |")
a("")
a(rm["tests"]["game_tests"])
a("")
a("## Entscheidungen")
a("")
for d in rm["decisions"]:
    a(f"- {d['date']} ({d['by']}): {d['text']}")
a("")
a("## Offene Fragen")
a("")
for q in rm["open_questions"]:
    a(f"- {q}")
a("")
a("## Unbekannt")
a("")
for u in m["unknown"]:
    a(f"- {u}")
a("")
a("## Commit-Verlauf seit fe987ac")
a("")
a("| Commit | Zeit | Paket | Prüfung | Betreff |")
a("| --- | --- | --- | --- | --- |")
for c in rm["commits"]:
    a(f"| `{c['short']}` | {c['at']} | {c['package']} | {c['review']} | {esc(c['subject'])} |")
a("")
a(f"Verloren: " + " ".join(f"`{x['sha']}` {x['text']}" for x in m["lost_commits"]))
a("")
a("## Kommentare")
a("")
for c in reversed(cm):
    pkg = f" · {c['package']}" if c.get("package") else ""
    a(f"**{c['author']}** · {c['at']}{pkg}")
    a("")
    a("> " + c["text"].replace("\n", "\n> "))
    a("")
(root / "STATUS.md").write_text("\n".join(out) + "\n", encoding="utf-8")
print("STATUS.md geschrieben")
