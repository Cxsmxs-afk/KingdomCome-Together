# KCD2 Koop · Status und Roadmap

Stand: 2026-12-08T21:21:30+01:00 (Europe/Berlin) · aktualisiert von Grok Bot

**Beobachteter Branch:** `private/world-join` · **HEAD:** `183313dc` (183313dc26920e0f1fe7f987a3e8063db5bf4af1) „Test: pin the pre-role-write boundary for abandoned frame retries“, 2026-12-08T21:15:44+01:00
HEAD geprüft: nein. Letzter von Cursor geprüfter Stand ist ed51d327 (H01 und H03). Alles danach ist ungeprüft.

Maschinenlesbar: [`status/roadmap.json`](status/roadmap.json) · Kommentare: [`status/comments.json`](status/comments.json)

## So lesen und pflegen

Alle Beteiligten (Lasse, Grok Bot, ChatGPT, Codex, Cursor) arbeiten mit demselben Stand. Die Datei `status/roadmap.json` ist die Quelle der Wahrheit, diese Datei ist nur ihre Ansicht.

- **Lesen:** `status/roadmap.json` (Phasen, Pakete, Funde, Tests, Entscheidungen) und `status/comments.json` (Kommentare). Raw-URL: `https://raw.githubusercontent.com/Cxsmxs-afk/KingdomCome-Together/status/status/roadmap.json`.
- **Schreiben nur auf der Branch `status`.** Codex und Cursor dürfen (1) einen Eintrag am Ende von `status/comments.json` anhängen und (2) den `status` ihres Pakets in `status/roadmap.json` ändern (zulässige Werte: `planned`, `in-progress`, `review`, `ok`, `fix`, `blocker`, `deferred`), dazu `commit`, `verdict`, `findings`, `tests`, `lean` des Pakets und `meta.updated_at`/`meta.head`.
- **Nie** `private/world-join`, `main` oder andere Branches durch Status-Pflege anfassen. Kein Merge, kein PR, kein Force-Push.
- **Nur belegte Fakten.** Jeder Fund mit `Datei:Zeile`, jede Zahl mit Commit und Quelle. Unbekanntes bleibt leer oder steht in `meta.unknown`. Nichts schätzen.
- **Kommentar-Format:** `{"id": "c002", "author": "Codex", "at": "2026-12-08T21:00:00+01:00", "package": "H04", "text": "…"}`. `author` ist einer von Grok Bot, ChatGPT, Codex, Cursor, Lasse. `package` ist optional. Zeiten mit Europe/Berlin-Offset.
- **Nach jeder Änderung:** `python3 tools/render_status.py` ausführen und `STATUS.md` mitcommitten. Grok Bot spiegelt den Stand dieser Dateien auf die Seite „KCD2 Koop – Live-Roadmap“. Wer keinen Zugriff auf die Seite hat, liest einfach die Dateien hier.

## Phasen

| Phase | Pakete | Stand |
| --- | --- | --- |
| Meilenstein 1 · Interne Zweier-Version | 🟣 H01 🟣 H02 🟣 H03 🔵 H04 🟣 H05 ⏸️ H06 ⚪ B01a ⚪ B01b 🟣 M01 🟣 M02 ⚪ M03 | 0 von 11 OK |
| NPC-Besitz und Übergabe (Vorbild NightCoop) | 🟣 H07 | 0 von 1 OK |
| Pferde | — | noch keine Pakete definiert |
| Spielbare Beta | — | noch keine Pakete definiert |

Legende: ⚪ geplant · 🔵 in Arbeit · 🟣 wartet auf Review · 🟢 OK · 🟠 FIX nötig · 🔴 BLOCKER · ⏸️ zurückgestellt

## Pakete

| ID | Lane | Titel | Status | Urteil | Commit |
| --- | --- | --- | --- | --- | --- |
| H01 | Long Task | Synth-Host und Trainingsgast kompatibel machen | 🟣 wartet auf Review | OK | 9ea0f85d |
| H02 | Long Task | NoWrite darf einem aktiven NPC keinen neuen lokalen Gegner erlauben | 🟣 wartet auf Review | — | 14a55147 |
| H03 | Long Task | !live im Zieltrace als stale ausweisen | 🟣 wartet auf Review | FIX | ecf34099 |
| H04 | Long Task | JoinStateRefused nach ersetzter Verbindung | 🔵 in Arbeit | — | — |
| H05 | Long Task | actor_reused und tatsächliche Frame-Kosten | 🟣 wartet auf Review | — | 6afab476 |
| H06 | Long Task | Publisher-Quittung | ⏸️ zurückgestellt | — | — |
| H07 | Long Task | NPC-Handoff nach messbarem Interest | 🟣 wartet auf Review | — | 48ab1117 |
| B01a | Bogen | Fire-Duplikate richtig erkennen, echte Folgeschüsse nicht verlieren | ⚪ geplant | — | — |
| B01b | Bogen | Aim/Hold/Cancel und Spuren nur dort absichern, wo der Pfad offen ist | ⚪ geplant | — | — |
| M01 | Nahkampf | Besitzprüfung über submit_combat_action, nicht nur über ein Prädikat | 🟣 wartet auf Review | — | 81ed5f10 |
| M02 | Nahkampf | Paar-/Clinch-Regression durch den realen Start und observe_pair | 🟣 wartet auf Review | — | daad803c |
| M03 | Nahkampf | Folgethemen abgrenzen, nicht still einschalten | ⚪ geplant | — | — |

## Offene Funde

| Paket | Stufe | Stelle | Fund |
| --- | --- | --- | --- |
| H01 | Niedrig | `dotnet/KcdMp.Relay.Tests/T4BotRelayTests.cs:41` | Der neue Test prüft weder Exitcode, Epoche 1, fehlendes WorldOffer noch einen zweiten Peer. |
| H03 | Mittel | `docs/TEST-2PC-FEATURES.md:29` | Die Zeile erwartete owner=fallback bzw. owner=legacy und nannte weder owner=none reason=stale noch no-sample. Commit ecf34099 ändert docs/TEST-2PC-FEATURES.md:29. Ergänzt ist: Fehlen sowohl eine aktuelle Hostprobe als auch ein gültiger Wunsch, meldet der gebundene Spiegel gedrosselt MP-FIX TGT owner=none: reason=stale bei gealterter Probe, reason=no-sample ohne Probe oder reason=scope bei unpassender Bindung. In derselben Zeile steht weiterhin owner=fallback reason=stale. owner=legacy steht in dieser Zeile auf HEAD 183313dc nicht mehr. Ob der Fund damit erledigt ist, ist ungeprüft. |
| H03 | Niedrig | `native/tests/wo209_tests.cpp:19, native/KCDMP/wo209.cpp:503` | Die gealterte Probe (timely=false) und der echte Aufrufausdruck (sameScope) sind nicht getestet. Commit ecf34099 ergänzt in native/tests/wo209_tests.cpp:23 den Aufruf target_reason(true, true, true, false, false) mit der Meldung „aged sample in the current scope“ (live=true, sample=true, sameScope=true, timely=false). native/KCDMP/wo209.cpp ist in diesem Commit unverändert. Ob der Fund damit erledigt ist, ist ungeprüft. |
| H04 | Mittel | `dotnet/KcdMp.Client/GameBridge.Wo123.cs:803-808` | JoinStateRefused nach einer ersetzten Pipe (Medium-Fund aus dem Review von 9398001). Details und Ursache stehen im Prüfbericht, hier nicht übernommen. |

## Pakete im Detail

### H01 · Synth-Host und Trainingsgast kompatibel machen
Lane: Long Task · Status: 🟣 wartet auf Review · Urteil: OK · Commit: `9ea0f85d`

Startoption --test-separate-training, nur zusammen mit --test-bot und KCDMP_TEST_BOT=1. shared=false wird einmal vor dem ersten Announce gesetzt (Host125.cs:252/383). Kein neues Verb, keine neue Netz-Nachricht, Join wird vor dem WorldOffer abgelehnt. Neuer Commit 9ea0f85d „H01: verify training wire replies, exit status, and pair isolation“ ist gepusht und ungeprüft. Das Urteil OK stammt aus dem Cursor-Review von ed51d327.

Tests: C#-Tests nicht gelaufen (dotnet fehlt in Cursors Umgebung). Native-Suite auf ed51d32: 1059/0.

Lean: 5 Dateien, +42/−4, netto +38. Kein gelöschter Pfad. Ein Flag, eine Zuweisung.

Hinweis: Entscheidung Lasse: Bot-Training läuft gegen den Synth-Host. 9ea0f85d ändert nur dotnet/KcdMp.Relay.Tests/T4BotRelayTests.cs (1 Datei, +57/−1): ergänzt Assert.Equal(1, result.ExitCode) und die Tests Synth_host_replies_to_an_actual_world_request sowie Training_guest_refuses_a_session_with_another_guest. Codex-Commitnachricht: „Focused offline checks passed; integrated release acceptance remains open.“ Ob der offene Fund H01-1 damit erledigt ist, ist ungeprüft.

### H02 · NoWrite darf einem aktiven NPC keinen neuen lokalen Gegner erlauben
Lane: Long Task · Status: 🟣 wartet auf Review · Commit: `14a55147`

Von Codex committet, nicht geprüft. Die Zuordnung zu H02 ist aus dem Dateinamen native/tests/h02_release.py abgeleitet, die Commit-Nachricht nennt kein Paket.

Tests: Codex-Commitnachricht nennt „Rebuilt and locally tested source checkpoint“, ohne Zahlen. Von uns nicht nachgeprüft.

Lean: 5 Dateien, +132/−21, netto +111. Diffstat laut git, nicht von Cursor bewertet

Hinweis: Möglicherweise gehört auch 0ff21595 (Retire NPC target permits across relay and pipe replacement) dazu. Nicht bestätigt.

### H03 · !live im Zieltrace als stale ausweisen
Lane: Long Task · Status: 🟣 wartet auf Review · Urteil: FIX · Commit: `ecf34099`

Logik stimmt: wo209_rules.h:96-100 und Aufruf wo209.cpp:503. Der Writer bleibt bei geschlossenem Gate NoWrite, es gibt keine zweite Log-Kadenz. Offen ist nur die Nachführung der Doku und zwei Testlücken. Neuer Commit ecf34099 „H03: align NPC no-write documentation and aged-sample test“ ist gepusht und ungeprüft. Das Urteil FIX stammt aus dem Cursor-Review von ed51d327.

Tests: Native auf ed51d32: 1059/0, wo209 163 auf 167 Fälle. Getestet wird der Klassifizierer direkt, nicht wo209.cpp.

Lean: 3 Dateien, +14/−2, netto +12. Kein gelöschter Pfad. Die alte Dreierabfrage ist ersetzt, nicht verdoppelt.

### H04 · JoinStateRefused nach ersetzter Verbindung
Lane: Long Task · Status: 🔵 in Arbeit

In Arbeit bei Codex. Ausgangspunkt ist der Medium-Fund aus dem Review von 9398001. Ob ee2a7b21 zu H04 gehört, ist nicht bestätigt (gleiche Datei GameBridge.Wo123.cs, Thema Join und Relay-Bindung).

Hinweis: Kandidat, ungeprüft: ee2a7b21aebe9dc443a4635319f479af7843a6a3 „Bind pre-offer save failure and resume to the requesting relay and join“ (3 Dateien, +123/−18).

### H05 · actor_reused und tatsächliche Frame-Kosten
Lane: Long Task · Status: 🟣 wartet auf Review · Commit: `6afab476`

Von Codex committet, nicht geprüft. Zuordnung zu H05 aus dem Inhalt abgeleitet (p95-Abdeckung, doppelter Reuse-Zähler in motion.cpp), die Commit-Nachricht nennt kein Paket.

Tests: Codex-Commitnachricht nennt „Rebuilt and locally tested source checkpoint“, ohne Zahlen. Von uns nicht nachgeprüft.

Lean: 4 Dateien, +31/−13, netto +18. Diffstat laut git, nicht von Cursor bewertet

Hinweis: p95 im Zwei-PC-Lauf nicht gemessen.

### H06 · Publisher-Quittung
Lane: Long Task · Status: ⏸️ zurückgestellt

Zurückgestellt. Low-Fund: Die Quittung bleibt absichtlich nur geloggt (tools/rig/pair.py:675-677). Wird zusammen mit dem Testbot-Menü gebaut, in diesem Paketset kein Patch.

Hinweis: Entscheidung Lasse, 2026-12-08.

### H07 · NPC-Handoff nach messbarem Interest
Lane: Long Task · Status: 🟣 wartet auf Review · Commit: `48ab1117`

Kampf-Owner-Übergabe hinter einem Schalter, der bis zur Messung aus bleibt. Host-Autorität bleibt (kdcmp.lua:4631), der Gast claimt nie (:9809). Etappen: (a) Identität und Spec, (b) bestätigte Übergabe, (c) Freigabe erst nach Messung. Codex hat 48ab1117 „H07: retire NPC claims atomically with their relay connection“ gepusht, ungeprüft.

Tests: Codex-Commitnachricht: „Focused offline checks passed; integrated release acceptance remains open.“ Ohne Zahlen. Von uns nicht nachgeprüft.

Lean: 3 Dateien, +80/−31, netto +49. Diffstat laut git für 48ab1117, nicht von Cursor bewertet

Hinweis: Commit 48ab1117 ändert dotnet/KcdMp.Server/Features/ClientHandling/ClientHandler.cs und ClientSessionRunner.cs und legt dotnet/KcdMp.Relay.Tests/NpcClaimLifetimeTests.cs an (3 Dateien, +80/−31).

### B01a · Fire-Duplikate richtig erkennen, echte Folgeschüsse nicht verlieren
Lane: Bogen · Status: ⚪ geplant

Lane 1 (Bogen und Armbrust). Im Git-Verlauf bis HEAD kein Commit dazu gefunden. Ob die Lane schon läuft, ist unbekannt.

### B01b · Aim/Hold/Cancel und Spuren nur dort absichern, wo der Pfad offen ist
Lane: Bogen · Status: ⚪ geplant

Lane 1 (Bogen und Armbrust). Im Git-Verlauf bis HEAD kein Commit dazu gefunden.

### M01 · Besitzprüfung über submit_combat_action, nicht nur über ein Prädikat
Lane: Nahkampf · Status: 🟣 wartet auf Review · Commit: `81ed5f10`

Von Codex committet, nicht geprüft (Offline-Test native/tests/m01/submit.cpp).

Tests: Codex-Commitnachricht nennt „Rebuilt and locally tested source checkpoint“, ohne Zahlen. Von uns nicht nachgeprüft.

Lean: 5 Dateien, +114/−1, netto +113. Diffstat laut git, nicht von Cursor bewertet

### M02 · Paar-/Clinch-Regression durch den realen Start und observe_pair
Lane: Nahkampf · Status: 🟣 wartet auf Review · Commit: `daad803c`

Von Codex committet, nicht geprüft (Offline-Test native/tests/m02/pair.cpp).

Tests: Codex-Commitnachricht nennt „Rebuilt and locally tested source checkpoint“, ohne Zahlen. Von uns nicht nachgeprüft.

Lean: 2 Dateien, +138/−0, netto +138. Diffstat laut git, nicht von Cursor bewertet

### M03 · Folgethemen abgrenzen, nicht still einschalten
Lane: Nahkampf · Status: ⚪ geplant

Paaraktion, Eskorte oder neue Reaktionen erst anfassen, wenn M01 und M02 belegt sind und der Hauptchat den Scope zuteilt. Bestehende Defaults bleiben.

## Testwerte

| Stand | Native | FF-Replays | Rig-Python | .NET | Quelle |
| --- | --- | --- | --- | --- | --- |
| Basis 9398001 | 1055/0 | — | — | nicht gelaufen | Cursor |
| ed51d32 (H01 + H03) | 1059/0 | 12/12 | 123 grün | nicht gelaufen (dotnet fehlt in Cursors Umgebung) | Cursor |
| HEAD daad803c | unbekannt | — | — | — | — |
| HEAD 183313dc | unbekannt | — | — | — | — |

Keine. Spielpause, Windows-Gameplay und Zwei-PC-Lauf sind nicht abgenommen.

## Entscheidungen

- 2026-12-08 (Lasse): Codex ist die Haupt-Build-Linie und pusht jedes geprüfte Paket direkt auf private/world-join.
- 2026-12-08 (Lasse): Cursor prüft nur und liefert Funde als Codex-Prompts, keinen eigenen Code. Cursor läuft ohne Fast-Modus und nur für Aufgaben, die Lasse freigibt.
- 2026-12-08 (Lasse): Codex darf lokal ohne Spiel testen.
- 2026-12-08 (Lasse): H01 wird gegen den Synth-Host gefixt (Bot-Training läuft gegen den Synth-Host).
- 2026-12-08 (Lasse): H06 wird zurückgestellt und zusammen mit dem Testbot-Menü gebaut.
- 2026-12-08 (Lasse): H07: Kämpfer-Owner hinter einem Schalter, der aus bleibt, bis gemessen wurde.

## Offene Fragen

- Soll die Doku-Zeile (H03-1) und die zwei Testlücken (H03-2, H01-1) in den nächsten Codex-Prompt? Antwort von Lasse steht aus.
- Zweitmeinung des Cursor-Projects zu den Codex-Prompts läuft als einmalige Ausnahme, Ergebnis steht aus.

## Unbekannt

- Ob ee2a7b21 und 0ff21595 zu H04 bzw. H02 gehören (Commit-Nachrichten nennen kein Paket).
- Teststände auf HEAD 183313dc: Codex-Commitnachrichten nennen „Focused offline checks passed“ (48ab1117, ecf34099, 9ea0f85d) bzw. „Focused offline suites: 22 passed“ (183313dc). Keine Gesamtzahlen, von uns nicht nachgeprüft.
- Ob Lane 1 (Bogen B01a/B01b) schon läuft: kein Commit im Verlauf.
- Jeglicher Spieltest und Zwei-PC-Lauf: nicht durchgeführt, Spielpause gilt.
- Zu welchem Paket 183313dc („Test: pin the pre-role-write boundary for abandoned frame retries“) gehört: der Betreff nennt kein Paket.

## Commit-Verlauf seit fe987ac

| Commit | Zeit | Paket | Prüfung | Betreff |
| --- | --- | --- | --- | --- |
| `183313dc` | 2026-12-08T21:15:44+01:00 | unbekannt | ungeprüft | Test: pin the pre-role-write boundary for abandoned frame retries |
| `9ea0f85d` | 2026-12-08T21:06:03+01:00 | H01 | ungeprüft | H01: verify training wire replies, exit status, and pair isolation |
| `ecf34099` | 2026-12-08T21:05:49+01:00 | H03 | ungeprüft | H03: align NPC no-write documentation and aged-sample test |
| `48ab1117` | 2026-12-08T21:05:29+01:00 | H07 | ungeprüft | H07: retire NPC claims atomically with their relay connection |
| `daad803c` | 2026-12-08T19:48:30+01:00 | M02 | ungeprüft | M02: exercise paired action routing and refusals offline |
| `81ed5f10` | 2026-12-08T19:48:11+01:00 | M01 | ungeprüft | M01: exercise native submit and reference ledger offline |
| `14a55147` | 2026-12-08T19:47:37+01:00 | H02 (abgeleitet) | ungeprüft | Preserve pending NPC release and confirm owned target pin removal |
| `0ff21595` | 2026-12-08T19:46:43+01:00 | unbekannt | ungeprüft | Retire NPC target permits across relay and pipe replacement |
| `6afab476` | 2026-12-08T19:38:39+01:00 | H05 (abgeleitet) | ungeprüft | Report window p95 coverage and remove duplicate reuse counter |
| `ee2a7b21` | 2026-12-08T19:36:44+01:00 | unbekannt (H04?) | ungeprüft | Bind pre-offer save failure and resume to the requesting relay and join |
| `ed51d327` | 2026-12-08T19:29:35+01:00 | H01 | OK | Announce separate worlds for explicit SynthPeer training |
| `e648a061` | 2026-12-08T19:25:03+01:00 | H03 | FIX | Report a closed live gate as stale in NPC target diagnostics |
| `d1dd3bcd` | 2026-12-08T19:23:44+01:00 | Basis 9398001 (neu geschrieben) | Basis-Review 9398001 (gleicher Inhalt) | Gate developer staging on the live owned solo host run |
| `9c0c9abe` | 2026-12-08T19:23:37+01:00 | Basis 9398001 (neu geschrieben) | Basis-Review 9398001 (gleicher Inhalt) | Bound WO121 capture rejection traces across reconnects |
| `c82c65f4` | 2026-12-08T19:23:31+01:00 | Basis 9398001 (neu geschrieben) | Basis-Review 9398001 (gleicher Inhalt) | Stage a build-stamped AvatarPeer for explicit local developer use |
| `5a4f7642` | 2026-12-08T19:23:26+01:00 | Basis 9398001 (neu geschrieben) | Basis-Review 9398001 (gleicher Inhalt) | Report native frame windows after the scene separately and fence ambiguous dates |
| `8d1699ce` | 2026-12-08T19:23:19+01:00 | Basis 9398001 (neu geschrieben) | Basis-Review 9398001 (gleicher Inhalt) | Prepare isolated MSVC compile-only evidence with a verified toolchain |
| `fe987ac9` | 2026-12-08T17:34:10+01:00 | Vorgänger der Kette | — | Bind join manual save admission to the owning agent instance |

Verloren: `0e4045c` Codex-M1-Bericht (12 Commits, +821/−79) ging bei einem Cloud-Rollback verloren und ist nicht wiederherstellbar.

## Kommentare

**Grok Bot** · 2026-12-08T19:55:02+01:00 · H01

> Review H01 und H03 auf ed51d327 (Cursor, ohne Fast-Modus, nur gelesen). H01 ist OK. H03 braucht einen kleinen FIX: Der Code stimmt (wo209_rules.h:96-100, wo209.cpp:503, Writer bleibt NoWrite), aber docs/TEST-2PC-FEATURES.md:29 erwartet noch owner=fallback bzw. owner=legacy und kennt weder owner=none reason=stale noch no-sample. Niedrig: gealterte Probe (timely=false) und Aufrufausdruck ungetestet (H03), H01-Test prüft weder Exitcode, Epoche 1, fehlendes WorldOffer noch zweiten Peer. Lean: H03 3 Dateien +14/−2, H01 5 Dateien +42/−4. Tests auf ed51d32: Native 1059/0, FF-Replays 12/12, Rig-Python 123 grün; die H01-C#-Tests liefen nicht (kein dotnet). Die Doku-Zeile ist auf HEAD daad803c noch unverändert. HEAD ab ee2a7b21 ist ungeprüft.

