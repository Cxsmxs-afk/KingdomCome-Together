# Koop-Funktionen auf zwei PCs prüfen

Ladet dieselbe Drop-in-ZIP aus dem im Draft verlinkten Push-Lauf. Prüft dort die Artefakt-ID und im ZIP `install-verify.txt` mit `PASS`. Installiert sie auf beiden PCs und vergleicht `MP-BUILD` im Agenten und die Build-ID der geladenen DLL. Erfasst Rolle, Spielversion, lokale Uhrzeit, Join-ID und die fragliche Szene oder Figur pro Versuch. Verwendet getrennte Kopien der Testspielstände. Übergebt Logs und Videos privat. Bei einem Absturz sichert `crash.txt`, `crash.dmp` und die zugehörigen Agent-, Native- und Spiellogs vor dem nächsten Start.

## Grundlauf

1. A hostet. B tritt mit eigenem Henry bei. Für dieselbe Join-ID erwartet ihr bei B `bootstrap accepted`, `receipt=accepted`, `new-load pre-update latch verified` sowie `clock_in>0` und bei A `reason=ready`. Prüft dieselbe Uhr, eigene Truhen und Kräuter, die Entscheidung beim Dialogstarter sowie Friendly Fire mit den Standardwerten.
2. B bricht einmal vor dem Ladebefehl und einmal während des Ladens ab. B tritt erneut bei, verlässt die geladene Welt und bestätigt die Heimkehr. Vergleicht die Prüfsummen der persönlichen Saves. Wiederholt mit und ohne privaten Spielstand. Notiert die Game-PID und verwendet denselben Spielprozess.
3. A verliert die Verbindung. B beobachtet die Pause. Wenn A zurückkehrt, gelten derselbe Hostsitz, dieselbe Welt-Epoche und Run-ID. Vergleicht `MP-HOST-ABSENT pause/resume` auf dem Relay mit dem Spielbild. Tritt A mit einer neuen Run-ID zurück, folgt der bestätigte Leave- und Join-Pfad.
4. Tauscht die Rollen. Wiederholt den Grundlauf kurz mit drei und vier Spielern. Ein Gast bleibt in der Welt, während ein anderer geht und wieder beitritt. Erwartet auf allen PCs `rp_owner_n>0` und `owner_violations=0`. Prüft im Massenkampf auch blockierte oder verspätete Zustellung.

## Standardprofil und Gegenproben

Lasst beim ersten Lauf alle Schalter auf Standard. `MP-FIX CFG` zeigt einmal bei der ersten Agent-Verbindung die Werte für WO-221 und WO-209 sowie Figuren-Fernkampf, Clinch und Szenen-Hold. Der Host führt die Welt und die Quest-KI, der Gegnerstream wechselt den Zielbesitzer bei Ausfall, und ein gültiger Bogenschuss darf ohne vorherige Charge ankommen. Die Engine muss das Kampf- und Questbild im Spiel bestätigen.

Ändert im Kontrolllauf jeweils einen Schalter. Startet die betroffene Szene oder Kampfsequenz neu. Wiederholt die Schritte mit zwei, drei und vier Spielern und gebt die Rolle jedes PCs an.

## Pakete

| Paket | Schritt und erwartetes Bild | Log und Schalter | Beleg |
|---|---|---|---|
| 0 · Queue-Referenzen | Spielt in beiden Rollen einen normalen Kampf und einen Massenkampf. Lasst im normalen Kampf 10–30 s zwischen einzelnen Toden. Für ein Zählerfenster braucht ihr mindestens 64 nachweislich abgeschlossene Queue-Aktionen. Spielt danach mindestens 60 s weiter. | Bei `mp_death_trace on` meldet `MP-FIX REF window=64` die Summen `before`, `after_queue`, `after_finish` und `after` nach der Ledger-Freigabe, außerdem `delta`, den kumulativen Quarantänezähler `quarantined` und `twin`. Bei einem Crash können `MP-FIX ACT stage=finished` oder `stage=queue-uncertain` im Bericht erscheinen. `mp_queue_ref_release off` markiert das Kontrollfenster mit `twin=1`. Prüft die Werte mit `mp_w221_status`. | **DIAGNOSE, braucht In-Game-Zählung.** Die Zähler belegen keine Freigabe durch den Watcher, wenn dessen Referenz noch aktiv ist. |
| 1 · Shop | Prüft dieselben zwei Händler bei gleicher Uhrzeit und Fraktion mit demselben Item in beiden Rollen. Erwartet 10/10 Gespräche und 5/5 Verkäufe bei Händlern, die das Item beim Host ankaufen. Ware und Geld bleiben im Spiel des Verkäufers. | `mp_shop_probe <NPC>` auf beiden PCs. `MP-FIX SHOP npc=… shop=… side=…` zeigt bei standardmäßig aktivem `mp_shop_definition` zusätzlich `keeper_soul`, `faction`, `inventory_entries` und `inventory_classes`. `buy_categories`, `buy_filters` und `inventory_categories` lauten `unobserved`. Mit `mp_shop_definition off` bleiben die drei Grundfelder. | **DIAGNOSE.** Ankaufdefinition und Verkauf bleiben offen. |
| 2 · Eskorte | Vergleicht die unveränderte Quest-Steuerung im Standardprofil mit dem Host-Auftrag im Kontrolllauf. Der Lead wechselt, wenn eine Figur zwei Sekunden mindestens drei Meter näher ist. Prüft auch Abbruch und das Verlassen des Lead-Spielers. | Host `mp_escort_nav on` bei `mp_own_horse off`. `MP-FIX ESC follow=… mode=nav distance=… stage=requested` erscheint beim ersten Auftrag oder Lead-Wechsel. `WO221-ORDER eid=… go gait=… order=… stage=queued` erscheint bei nativer Einreihung. `mp_escort_nearest_all on/off` und `mp_escort_probe <NPC>` prüfen Distanzen. Der Kontrollschalter `mp_escort_nav off` lässt die bisherige Quest-Steuerung allein arbeiten. | **braucht In-Game-Beleg** für Navigation, Quest-KI und Abbruch. Sicherer Rettungsort, dauerhaftes Folgen und der Quest-Commit nach `mp_carry_living` bleiben offen. |
| 3 · Essen | Legt Essen aus beiden eigenen Pferden am Hof und 180 m entfernt ab. Je Zone und Richtung fünf einzeln platzierte und einmal aufgenommene Stücke. Startet an der Hofgrenze mit demselben Essen und zeigt, wie ihr das Host-Pferd bestückt habt. | Auf beiden PCs `mp_drop_probe <Klassen-GUID>`, danach `mp_drop_probe off`. Zu einer Ledger-ID `MP-FIX DROP` für Registrierung, Relay, Platzierung und Verschwinden mit Zeitpunkt und Besitzer. `mp_horse_drop` ist der Bestandsschalter. | **braucht In-Game-Beleg** für Ursache nach der Platzierung am Hof. |
| 4 · Pferdeausrüstung | Vergleicht Sattel, Zaumzeug, Decke, Hufeisen und Satteltaschen beider Pferde nach Kauf, Laden, Rejoin und Pferdewechsel. | Bei gefundenem Pferd schreibt `mp_horse_tack_probe <Pferd>` die Zeile `MP-FIX TACK horse=… own=… inventory_entries=… equipped_slots=unobserved`. `inventory_entries=unknown` bedeutet, dass die Inventartabelle nicht lesbar war. `mp_own_horse` und `mp_saddlebags` steuern die vorhandenen Besitz- und Taschenpfade. | **DIAGNOSE.** Slots und sichtbare Ausrüstung sind offen. |
| 5 · Gesicht | Lest die Setup-Liste auf einem Testsystem mit vollständigen Facialdateien und bei einer fehlenden oder leeren Quelle. Startet dieselbe NPC-Zeile zuerst lokal und hört sie danach vom Partner. Haltet Zeilen-ID und sichtbare Lippenbewegung fest. | Setup öffnen und `Check again` wählen. Erwartet bei fehlender Quelle `MP-FIX FACE source=missing-or-empty ui=warning` im Launcher. Die bestehenden Facial-Fallback-Zeilen dokumentieren Dateivorbereitung. | **braucht In-Game-Beleg** für lokale Zeile und Kopie. Die Setup-Dateiwarnung ist automatisiert geprüft. |
| 6 · Rejoin | Prüft `Neu verbinden` in geladener Gastwelt. Für die reguläre Heimkehr zuerst `Leave` im Koop-Menü, dann nach bestätigter Heimkehr `Neu verbinden` und erneut beitreten. Je fünf Zyklen, auch mit einem weiteren anwesenden Gast. | `MP-FIX REJOIN` mit `guest_lease=held`, `reconnect=refused`, `guest_lease=released` und `reconnect=started` bei derselben Game-PID. | Direkte Agent-zu-Agent-Übergabe bleibt **offen** und **braucht In-Game-Beleg** mit eindeutigem Lease-Owner. |
| 7 · NPC-Ziel | Ein Host-NPC greift nacheinander die vorhandenen Spieler an. Unterbrecht im kontrollierten Netztest den Gegnerstrom einer Kopie für über vier Sekunden und stellt ihn wieder her. Zählt Angriffe am vorgesehenen Körper. Ziel sind mindestens 95 %. | Mit Standardwerten `mp_npc_target_owner on` und `mp_copy_opponent_mirror on` erwarten wir `MP-FIX TGT owner=host reason=fresh`. Beim Wechsel kann ein frischer Kampfwunsch `owner=fallback reason=stale` bzw. `reason=scope` liefern. Fehlen sowohl eine aktuelle Hostprobe als auch ein gültiger Wunsch, meldet der gebundene Spiegel gedrosselt `MP-FIX TGT owner=none`: `reason=stale` bei gealterter Probe, `reason=no-sample` ohne Probe oder `reason=scope` bei unpassender Bindung. Mit `mp_npc_target_owner off` übernimmt der bisherige Pfad. `mp_anim_scope_log on` erfasst `expected`, `request_before`, `active_after` und `active_read`. Danach `mp_anim_scope_log auto`. | **FIX, braucht In-Game-Beleg** für Zielwechsel und sichtbare Angriffe. |
| 8 · Paaraktion | Löst einen Clinch mit einem Host-NPC und dem lokalen Spieler auf dem Empfänger aus. Erfasst dort Einstieg, beide Figuren und Ende. Wiederholt in beiden Rollen. | `mp_copy_paired_engine on`. `MP-FIX PAIR id=… a=… b=… fragment=… stage=… reason=…` meldet `start` nach akzeptiertem Guard-Aufruf, `both` bei gleichzeitigen Clinch-Zuständen und gegenseitigen Gegnern, `end` wenn beide lesbaren Scopes nach der Beobachtung keinen Clinch mehr zeigen. Bei einem unbekannten Aktionstyp wartet die Probe auf einen lesbaren Zustand. `refused` und `unconfirmed` lassen den Ablauf offen. `mp_copy_paired_engine off` ist die Gegenprobe. | **DIAGNOSE.** Vollständige Paaraktionen und Griffe brauchen In-Game-Beleg. |
| 8a · Reaktionen | Probiert Schlag, Block, perfekte Parade und Rückstoß in beiden Rollen und mit Netzstörung. Prüft den tatsächlichen Körper und die Reihenfolge am Bild. | `mp_reaction_sync on/off`. `MP-FIX HIT kind=… seq=… applied=1` meldet die native Installationsbestätigung. `applied=0 reason=out-of-order` meldet eine zu spät eingetroffene Reaktion. | **braucht In-Game-Beleg** für die sichtbare Parade und Trefferreaktion. |
| 9 · Bogen und Armbrust | Pro Waffenklasse Ziehen, Spannen, Zielen, Schuss, Treffer und Ende aufzeichnen. Wiederholt mit Störung und nach Waffen- und Lebenswechsel. Erfasst Schaden getrennt vom Schussbild. Legt zu jeder Armbrust den lokalen ADB-Eintrag mit Fragment und Tags bei. | `mp_figure_ranged on`, `mp_bow_phases on/off`, `mp_w201_status`. Bei aktivem Schalter meldet `MP-FIX BOW phase=fire shot=… hit=unlinked recovered=… class=… peer=… stage=accepted` die zugelassene Feuerphase. `recovered=1` bedeutet, dass für diese Waffe und Figur keine aktuelle Charge oder Aim vorlag. `ranged_phase_unrenderable` zählt Phasen ohne belegte Darstellung. | **FIX, braucht In-Game-Beleg** für Fire nach Verlust der Charge. Spannpose, Zielpose, Flug, Trefferzuordnung und Armbrust-Nachladen bleiben offen. |
| 10 · Cutscene | Löst dieselbe Szene auf beiden Seiten aus. Wiederholt an einem entfernten Quest-Schritt und beim Skip. Erfasst Quest-Port, Anfang und Ende des Schwarzbilds und den Host-Stand danach. | `mp_scene_ingame_hold on/off`, `mp_fader_bound on/off`. `MP-FIX CUT stage=hold-release reason=… held_ms=… handler_state=… active=… in_progress=… action=…` misst den lokalen Hold und den vor der Freigabe gelesenen Engine-Zustand. `WO179-FADE-NATIVE off held_ms=…` kommt aus der separaten Fader-Messung. | **DIAGNOSE.** Host-Anfrage, gemeinsamer Skip und ≤2 s sichtbares Schwarzbild brauchen In-Game-Beleg. |
| 11 · Frame-Kosten | Vergleicht #78 mit diesem Draft in derselben Szene und mit zwei, drei und vier Spielern. Nutzt zusätzlich den Lauf mit deaktiviertem Beobachtercache. | `mp_frame_snapshot on` meldet nach 1.024 erfassten Frames `MP-FIX PERF frame frames=… reads=… reused=… overflow=… throttled=… us_p95=… mean_us=…`. `reused` zählt wiederverwendete Modellproben. Ältere Logs gaben denselben Zähler zusätzlich als `actor_reused` aus. Im Scoreboard heißt das frühere SCORE-Feld `cost95` jetzt `mean_window_p95_ms`. Es ist das arithmetische Mittel der p95-Werte vollständiger FRAME-Fenster des Hosts. Fehlt in einem berücksichtigten Fenster der Wert, bleibt das Ergebnis unbekannt. `throttled` zählt ausgesetzte Aufrufe der separat aktivierbaren Dateiproben nach einem Budgetüberschritt. Mit `mp_frame_snapshot off` vergleicht ihr `FRAME`. `mp_attack_window_snapshot on/off` hat den separaten Zähler `MP-FIX PERF task=wo209-attack-window model_reads_saved=`. | **braucht In-Game-Beleg** für die Spielkosten. Distanzstufen und weitere Engine-Daten bleiben offen. |
| 12 · Relay-Logs | Prüft Annahme und Rückkehr am selben Relay. Vergleicht `id`, `session` und Release mit verwendetem Build. | `MP-FIX RELAY connected session=… name=<redacted> id=… loopback=… protocol=… release=…`. Payload-Smoke prüft dieselbe Zeile aus frischer Standardausgabe plus das zugehörige Ack und Ping/Pong. Der Vergleich zur Basis erfolgt im Test-Relay. | Automatisiert mit veröffentlichtem Payload prüfbar. |
| 13 · Anleitung | Hebt unter derselben Build-ID Grundlauf, Rollenwechsel, normalen Kampf und Massenkampf mit Symptomen und Rohlogs auf. Führt den Kurzlauf mit 3–4 Spielern aus. | `MP-BUILD`, `MP-JOIN`, `MP-HOST-ABSENT`, `MP-FIX REF`, `MP-FIX ACT` und die Paketbelege oben. | Zwei-PC-Abnahme offen. |

Der getaktete Dauerlauf `--bugfix-soak` ist optional. Das Skript verlangt im Dauerlauf 100 Tode pro Rollenverteilung mit 15 Sekunden Abstand ± 1 Sekunde. Für die Auswertung ohne den Dauerlauf lasst den Schalter weg. Der Befehl und die drei Logdateien je Rolle stehen in der [bisherigen Anleitung](TEST-2PC-BUGFIX.md).

## Frame-Kosten messen

Messt pro Build fünf gleich lange Läufe mit derselben Route, Auflösung und 20 NPCs in Kuttenberg und im Gasthaus. Vergleicht Host und Joiner für normale Verbindung und reproduzierbare Netzstörung. Notiert je Lauf `ours_us_mean`, `ours_us_p95`, `ours_us_max`, Framezahl und Frames über 50 ms aus den vollständigen `FRAME`-Fenstern. Berichtet den Median der fünf Laufwerte und den höchsten Einzelwert je Szene und Teilnehmerzahl. Ziel sind p95 < 2.000 µs und Mittelwert < 1.000 µs ohne zusätzliche dem Mod zurechenbare Frames über 50 ms.

Nutzt `mp_main_cost on` nur in getrennten Messläufen. `MP-FIX PERF task=… us_p95=…` ordnet Arbeit dem einzelnen Aufruf zu. Das Frame-Perzentil kommt aus `FRAME`. Messt das Standardprofil mit `mp_main_cost off` und ohne Dateiproben.

NightCoop trennt die Sitzung vom tatsächlichen Laden der Welt. Seamless Co-op beschreibt den Beitritt zu einer Spielerwelt und die Rückkehr in die eigene Welt. Für KCT erfasst der Grundlauf deshalb Sitzungsrolle, Welt und Spielbild jeweils mit ihrem eigenen Beleg. [NightCoop SDK](https://nightcoop.net/sdk-concepts.html) · [Seamless Co-op](https://ersc-docs.github.io/how-to-install-and-update/)

## Doku-Zeile ↔ Code-Fundstelle

| Log oder Konsolenbefehl | Doku-Zeile | Code-Fundstelle |
|---|---|---|
| `MP-FIX ACT` | [TEST-2PC-FEATURES.md:22](TEST-2PC-FEATURES.md#L22), [TEST-2PC-FEATURES.md:36](TEST-2PC-FEATURES.md#L36) | [crash_capture.cpp:344](../native/KCDMP/crash_capture.cpp#L344), [combat_actions.cpp:294](../native/KCDMP/combat_actions.cpp#L294), [combat_actions.cpp:719](../native/KCDMP/combat_actions.cpp#L719) |
| `MP-FIX BOW` | [TEST-2PC-FEATURES.md:32](TEST-2PC-FEATURES.md#L32) | [GameBridge.Wo201Ranged.cs:320](../dotnet/KcdMp.Client/GameBridge.Wo201Ranged.cs#L320) |
| `MP-FIX CFG` | [TEST-2PC-FEATURES.md:14](TEST-2PC-FEATURES.md#L14) | [GameBridge.Wo221.cs:277](../dotnet/KcdMp.Client/GameBridge.Wo221.cs#L277) |
| `MP-FIX CUT` | [KNOWN-ISSUES.md:90](KNOWN-ISSUES.md#L90), [TEST-2PC-FEATURES.md:33](TEST-2PC-FEATURES.md#L33) | [wo194.cpp:356](../native/KCDMP/wo194.cpp#L356) |
| `MP-FIX DROP` | [TEST-2PC-FEATURES.md:25](TEST-2PC-FEATURES.md#L25) | [kdcmp.lua:17633](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L17633), [kdcmp.lua:17653](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L17653), [kdcmp.lua:17674](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L17674), [kdcmp.lua:17797](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L17797), [kdcmp.lua:17847](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L17847) |
| `MP-FIX ESC` | [TEST-2PC-FEATURES.md:24](TEST-2PC-FEATURES.md#L24) | [kdcmp.lua:27136](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L27136), [kdcmp.lua:37670](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37670), [kdcmp.lua:37674](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37674), [wo201_near.cpp:206](../native/KCDMP/wo201_near.cpp#L206) |
| `MP-FIX FACE` | [TEST-2PC-FEATURES.md:27](TEST-2PC-FEATURES.md#L27) | [Home.Wo150.cs:107](../KCDMP_launcher/Pages/Home.Wo150.cs#L107) |
| `MP-FIX HIT` | [TEST-2PC-FEATURES.md:31](TEST-2PC-FEATURES.md#L31) | [rp_timeline_actions.cpp:161](../native/KCDMP/rp_timeline_actions.cpp#L161) |
| `MP-FIX PAIR` | [TEST-2PC-FEATURES.md:30](TEST-2PC-FEATURES.md#L30) | [wo197.cpp:89](../native/KCDMP/wo197.cpp#L89), [wo197.cpp:117](../native/KCDMP/wo197.cpp#L117), [wo197.cpp:120](../native/KCDMP/wo197.cpp#L120) |
| `MP-FIX PERF` | [TEST-2PC-FEATURES.md:34](TEST-2PC-FEATURES.md#L34), [TEST-2PC-FEATURES.md:44](TEST-2PC-FEATURES.md#L44) | [motion.cpp:2339](../native/KCDMP/motion.cpp#L2339), [wo209.cpp:438](../native/KCDMP/wo209.cpp#L438), [main_thread.cpp:155](../native/KCDMP/main_thread.cpp#L155) |
| `MP-FIX REF` | [TEST-2PC-FEATURES.md:22](TEST-2PC-FEATURES.md#L22), [TEST-2PC-FEATURES.md:36](TEST-2PC-FEATURES.md#L36) | [combat_actions.cpp:592](../native/KCDMP/combat_actions.cpp#L592) |
| `MP-FIX REJOIN` | [TEST-2PC-FEATURES.md:28](TEST-2PC-FEATURES.md#L28) | [GameBridge.Wo124.cs:1054](../dotnet/KcdMp.Client/GameBridge.Wo124.cs#L1054), [GameBridge.JoinEngineReceipt.cs:43](../dotnet/KcdMp.Client/GameBridge.JoinEngineReceipt.cs#L43), [Home.W8Reconnect.cs:122](../KCDMP_launcher/Pages/Home.W8Reconnect.cs#L122), [Home.W8Reconnect.cs:156](../KCDMP_launcher/Pages/Home.W8Reconnect.cs#L156) |
| `MP-FIX RELAY` | [TEST-2PC-FEATURES.md:35](TEST-2PC-FEATURES.md#L35) | [ClientSession.cs:470](../dotnet/KcdMp.Server/Features/ClientHandling/ClientSession.cs#L470), [ClientSession.cs:206](../dotnet/KcdMp.Server/Features/ClientHandling/ClientSession.cs#L206) |
| `MP-FIX SHOP` | [TEST-2PC-FEATURES.md:23](TEST-2PC-FEATURES.md#L23) | [kdcmp.lua:37622](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37622), [kdcmp.lua:37650](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37650) |
| `MP-FIX TACK` | [TEST-2PC-FEATURES.md:26](TEST-2PC-FEATURES.md#L26) | [kdcmp.lua:37699](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37699) |
| `MP-FIX TALK` | [KNOWN-ISSUES.md:83](KNOWN-ISSUES.md#L83) | [kdcmp.lua:37965](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37965) |
| `MP-FIX TGT` | [TEST-2PC-FEATURES.md:29](TEST-2PC-FEATURES.md#L29) | [wo209.cpp:277](../native/KCDMP/wo209.cpp#L277), [wo209.cpp:509](../native/KCDMP/wo209.cpp#L509), [wo187.cpp:848](../native/KCDMP/wo187.cpp#L848), [wo187.cpp:679](../native/KCDMP/wo187.cpp#L679) |
| `mp_allow_fly` | [KNOWN-ISSUES.md:109](KNOWN-ISSUES.md#L109) | [kdcmp.lua:36353](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L36353) |
| `mp_anim_scope_log` | [TEST-2PC-FEATURES.md:29](TEST-2PC-FEATURES.md#L29) | [kdcmp.lua:31350](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L31350) |
| `mp_attack_window_snapshot` | [TEST-2PC-FEATURES.md:34](TEST-2PC-FEATURES.md#L34) | [kdcmp.lua:37523](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37523) |
| `mp_bow_phases` | [KNOWN-ISSUES.md:38](KNOWN-ISSUES.md#L38), [TEST-2PC-FEATURES.md:32](TEST-2PC-FEATURES.md#L32) | [kdcmp.lua:37524](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37524) |
| `mp_carry_living` | [TEST-2PC-FEATURES.md:24](TEST-2PC-FEATURES.md#L24) | [kdcmp.lua:31179](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L31179) |
| `mp_cart_seat` | [KNOWN-ISSUES.md:120](KNOWN-ISSUES.md#L120) | [kdcmp.lua:37519](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37519) |
| `mp_cart_wheels` | [KNOWN-ISSUES.md:120](KNOWN-ISSUES.md#L120) | [kdcmp.lua:37519](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37519) |
| `mp_combat_action_end` | [KNOWN-ISSUES.md:113](KNOWN-ISSUES.md#L113) | [kdcmp.lua:37517](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37517) |
| `mp_copy_opponent_mirror` | [TEST-2PC-FEATURES.md:29](TEST-2PC-FEATURES.md#L29) | [kdcmp.lua:36174](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L36174) |
| `mp_copy_paired_engine` | [TEST-2PC-FEATURES.md:30](TEST-2PC-FEATURES.md#L30) | [kdcmp.lua:36176](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L36176) |
| `mp_corpse_look` | [KNOWN-ISSUES.md:119](KNOWN-ISSUES.md#L119) | [kdcmp.lua:37519](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37519) |
| `mp_death_trace` | [KNOWN-ISSUES.md:31](KNOWN-ISSUES.md#L31), [TEST-2PC-FEATURES.md:22](TEST-2PC-FEATURES.md#L22) | [kdcmp.lua:37520](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37520) |
| `mp_drive` | [KNOWN-ISSUES.md:9](KNOWN-ISSUES.md#L9), [KNOWN-ISSUES.md:12](KNOWN-ISSUES.md#L12), [KNOWN-ISSUES.md:117](KNOWN-ISSUES.md#L117) | [kdcmp.lua:37517](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37517) |
| `mp_drop_probe` | [TEST-2PC-FEATURES.md:25](TEST-2PC-FEATURES.md#L25) | [kdcmp.lua:37608](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37608) |
| `mp_escort_nav` | [KNOWN-ISSUES.md:91](KNOWN-ISSUES.md#L91), [TEST-2PC-FEATURES.md:24](TEST-2PC-FEATURES.md#L24) | [kdcmp.lua:37523](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37523) |
| `mp_escort_nearest_all` | [TEST-2PC-FEATURES.md:24](TEST-2PC-FEATURES.md#L24) | [kdcmp.lua:37522](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37522) |
| `mp_escort_probe` | [TEST-2PC-FEATURES.md:24](TEST-2PC-FEATURES.md#L24) | [kdcmp.lua:37681](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37681) |
| `mp_fader_bound` | [TEST-2PC-FEATURES.md:33](TEST-2PC-FEATURES.md#L33) | [kdcmp.lua:32414](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L32414) |
| `mp_figure_ranged` | [TEST-2PC-FEATURES.md:32](TEST-2PC-FEATURES.md#L32) | [kdcmp.lua:34318](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L34318) |
| `mp_frame_snapshot` | [KNOWN-ISSUES.md:44](KNOWN-ISSUES.md#L44), [TEST-2PC-FEATURES.md:34](TEST-2PC-FEATURES.md#L34) | [kdcmp.lua:37523](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37523) |
| `mp_holders` | [KNOWN-ISSUES.md:15](KNOWN-ISSUES.md#L15) | [kdcmp.lua:37517](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37517) |
| `mp_horse_drop` | [KNOWN-ISSUES.md:56](KNOWN-ISSUES.md#L56), [TEST-2PC-FEATURES.md:25](TEST-2PC-FEATURES.md#L25) | [kdcmp.lua:37519](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37519) |
| `mp_horse_tack_probe` | [TEST-2PC-FEATURES.md:26](TEST-2PC-FEATURES.md#L26) | [kdcmp.lua:37703](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37703) |
| `mp_main_cost` | [TEST-2PC-FEATURES.md:44](TEST-2PC-FEATURES.md#L44) | [kdcmp.lua:31172](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L31172) |
| `mp_npc_bands` | [KNOWN-ISSUES.md:39](KNOWN-ISSUES.md#L39) | [kdcmp.lua:36525](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L36525) |
| `mp_npc_target_owner` | [TEST-2PC-FEATURES.md:29](TEST-2PC-FEATURES.md#L29) | [kdcmp.lua:37522](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37522) |
| `mp_own_horse` | [KNOWN-ISSUES.md:118](KNOWN-ISSUES.md#L118), [TEST-2PC-FEATURES.md:24](TEST-2PC-FEATURES.md#L24), [TEST-2PC-FEATURES.md:26](TEST-2PC-FEATURES.md#L26) | [kdcmp.lua:37518](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37518) |
| `mp_queue_ref_release` | [TEST-2PC-FEATURES.md:22](TEST-2PC-FEATURES.md#L22) | [kdcmp.lua:37522](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37522) |
| `mp_ragdoll_once` | [KNOWN-ISSUES.md:114](KNOWN-ISSUES.md#L114) | [kdcmp.lua:37520](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37520) |
| `mp_reaction_sync` | [TEST-2PC-FEATURES.md:31](TEST-2PC-FEATURES.md#L31) | [kdcmp.lua:37524](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37524) |
| `mp_route` | [KNOWN-ISSUES.md:18](KNOWN-ISSUES.md#L18) | [kdcmp.lua:36866](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L36866) |
| `mp_saddlebags` | [TEST-2PC-FEATURES.md:26](TEST-2PC-FEATURES.md#L26) | [kdcmp.lua:37519](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37519) |
| `mp_scene_ingame_hold` | [TEST-2PC-FEATURES.md:33](TEST-2PC-FEATURES.md#L33) | [kdcmp.lua:32273](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L32273) |
| `mp_shop_definition` | [KNOWN-ISSUES.md:85](KNOWN-ISSUES.md#L85), [TEST-2PC-FEATURES.md:23](TEST-2PC-FEATURES.md#L23) | [kdcmp.lua:37524](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37524) |
| `mp_shop_keeper` | [KNOWN-ISSUES.md:116](KNOWN-ISSUES.md#L116) | [kdcmp.lua:37518](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37518) |
| `mp_shop_probe` | [TEST-2PC-FEATURES.md:23](TEST-2PC-FEATURES.md#L23) | [kdcmp.lua:37656](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37656) |
| `mp_talk_force` | [KNOWN-ISSUES.md:116](KNOWN-ISSUES.md#L116) | [kdcmp.lua:37518](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37518) |
| `mp_talk_hold` | [KNOWN-ISSUES.md:116](KNOWN-ISSUES.md#L116) | [kdcmp.lua:37517](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L37517) |
| `mp_w201_status` | [TEST-2PC-FEATURES.md:32](TEST-2PC-FEATURES.md#L32) | [kdcmp.lua:34845](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L34845) |
| `mp_w221_status` | [TEST-2PC-FEATURES.md:22](TEST-2PC-FEATURES.md#L22) | [kdcmp.lua:38320](../kdcmp/Data/Scripts/Startup/kdcmp.lua#L38320) |

## Solo-Auswertung: Host und Gast getrennt erfassen

Für WO-220 pro Aufnahme einen neuen Collect-Tag verwenden. `scoreboard.py` wertet nur ein vollständiges Paar mit identischem Tag aus und nennt den gewählten Tag in `score.md` und `score.json`. Eine neuere Einzelaufnahme ersetzt keine Hälfte des Paars. Ohne vollständiges Paar beendet sich die Auswertung mit `no matching host/joiner bundles`. Prüft vor einem Vergleich, ob der ausgegebene Tag zur vorgesehenen Aufnahme gehört. Der Solo-Lauf ersetzt nicht die Zwei-PC-Abnahme.

## Community-Regression: Unsichtbare Gegner nach Host-Tod

[Nexus, 28. November 2026](https://www.nexusmods.com/kingdomcomedeliverance2/mods/3757?tab=posts#comment-180709947): Nur der Host beginnt einen Banditenkampf. Nach seinem Tod sind die Banditen für andere Teilnehmer unsichtbar, verursachen aber weiter Schaden. Der Maintainer erwartet seit dem 4. Dezember einen Fix im öffentlichen Release. Das ist kein Nachweis für Draft #79: Der öffentliche Build ist 0.65.6-beta; #79 basiert auf dem 0.65.2-Fork. Die Meldung enthält keinen Build und keine Rohlogs.

1. Nutzt je Build auf beiden PCs dieselben Dateien, einen separaten Testspielstand und keine anderen Mods. Behaltet genau einen Banditen auf dem Bild des Gasts. Dieser greift nicht ein, bis der Host im Kampf fällt.
2. Markiert Host-Tod, erste Schadensanzeige beim Gast und Rückkehr in die Welt separat. Behaltet den Banditen bis zum Reload bzw. Ende des Kampfes auf Gastseite im Bild. Ein Treffer durch einen unsichtbaren Gegner ist **FAIL**. Eine lediglich fehlende Animation oder ein fehlender Treffer ist ein separates Ergebnis, kein PASS.
3. Wiederholt mit vertauschten PCs und danach mit zwei Gästen. Vergleicht Host-Tod, Reload und Sichtbarkeit anhand von Video und privaten LogPacks aus demselben Lauf. Erfasst Build-ID, Join-ID und die vorhandenen `MP-FIX TGT`-Zeilen für den markierten Gegner. Diese Zeilen belegen Zielwahl, nicht Sichtbarkeit; das Spielbild entscheidet.
4. Nicht mit dem separaten, weiterhin offenen Joiner-Absturz nach vielen NPC-Toden vermischen. Dafür gilt der bestehende [Kampf-Dauerlauf](TEST-2PC-BUGFIX.md).

Historische [WO-88-Logauswertung](https://github.com/DeepFriedDepp/KingdomCome-Together/blob/v0.65.6-beta/docs/WO-88-findings.md) ist Beleg für alte Reload- und Uhrprobleme, nicht für den Nexus-Fehler. Die [Release-Notizen zu 0.65.6-beta](https://github.com/DeepFriedDepp/KingdomCome-Together/releases/tag/v0.65.6-beta) nennen den seltenen Joiner-Absturz nach vielen Toden weiterhin als offen und sind kein Ersatz für die Abnahme des Forks.

## Lokale Trainingssitzung mit SynthPeer

Für die Loopback-Probe am laufenden lokalen Test-Relay in einer Shell mit
`KCDMP_TEST_BOT=1` den C#-Host starten:

```sh
dotnet run --project tools/wo118/synthpeer -- --test-bot --join-host125 /tmp/training.whs --world-time 28800 --test-separate-training
```

`/tmp/training.whs` steht für eine separat bereitgestellte Wegwerf-Fixture außerhalb des Checkouts.
Der Host kündigt getrennte Welten an. Der Trainingsgast kann diesen Status ohne Save-Transfer
erkennen. Ein leerer Bindungsnachweis lässt die Bestätigung einer gespawnten Figur offen.

### H07a · Native Messung einer NPC-Körperbindung

**Lauf 1 – Namen ermitteln.** Auf beiden PCs Steam vollständig beenden und ohne `KCDMP_TEST_NPCPROV` aus einer frischen Umgebung starten. Einen regulären WO-131-Stand-in abwarten. Im Gast-`kcd.log` (Spielordner) eine Zeile `WO131-STANDIN spawn npc=<Name> ... kind=exact ...` auswählen und den exakten Wert von `npc` für Lauf 2 notieren. Bei `exact` wurde die bekannte NPC-/NPC_Female-Vorlage des Hosts für den Spawn angefordert. Die Zeile protokolliert die lokale EID und das von WO-131 für diesen Spawn vergebene Token. Ein Name aus diesem Lauf bestimmt nur die Auswahl für den nächsten.

**Lauf 2 – den Körper neu zuordnen.** Steam und Spiel auf beiden PCs beenden. Mit `setx KCDMP_TEST_NPCPROV "<Name>"` den notierten Namen auf beiden setzen und Steam aus einer neuen Umgebung starten. Im nativen Log neben der DLL (`kcdmp-native.log`, bei benannter Testinstanz `kcdmp-native-<Instanz>.log`) auf beiden Seiten `MP-NPCPROV armed` mit diesem Namen prüfen. In diesem Lauf erneut einen Gast-Spawn mit `kind=exact` und den Hosteintrag `stage=batch-row name=<Name>` sowie den Gasteintrag `stage=accepted-bind name=<Name> eid=<lokale EID>` belegen. Die Hostzeile zeigt das Packen; Empfang gesondert zuordnen. Für den Gast muss die EID des akzeptierten Binds im selben Welt- und Körperlebensabschnitt zum WO-131-Eintrag mit passendem Körper-Token gehören. Auf dem Gast nach accepted-bind mit der dort angegebenen Hex-EID (ohne 0x) einmal `mp_npc_trace identity <Name> <hexEid>` ausführen. In derselben Sitzung die Spawnzeile und `MP-NPC-DIST standin=exact-owned` anhand von Name, lokaler EID und vollständigem Token vergleichen. Der Trace verlangt eine aktuell quittierte native Lease. Ein von XGen zurückgegebenes Handle muss per direktem Engine-Lookup genau diesen Körper liefern und dessen lokaler EID entsprechen; ein direkt zurückgegebenes Körperobjekt wird auf Objektidentität geprüft. Fehlen Rückgabeobjekt oder Lease, bleibt `standin=unknown`. Zur Wiederholungsmessung `mp_npc_trace identity <Name>` verwenden; nach Rebind oder Weltwechsel mit `identity-off` beenden und mit der neuen akzeptierten EID frisch beginnen. WO-147 kann einen Körperwechsel melden. Nach Entfernung, Ersetzung oder Reload ist eine neue Zuordnung erforderlich.

**Erwartung und Urteil.** Beim so belegten Stand-in ist der Name gleich und es werden unterschiedliche, vorhandene `body_guid` auf Host und Gast erwartet. Verschiedene Werte belegen diese einzelne Gegenprobe. Gleiche Werte bei sicher nachgewiesener anderer Herkunft widerlegen GUID-Gleichheit als hinreichenden Herkunftsnachweis. Ohne erneuten exakten Spawn, akzeptierten Bind, eindeutige Körperzuordnung oder beide GUID-Werte lautet das Ergebnis **unbelegt**. Keinen Spawn erzwingen. Die positive Originalprobe verlangt separat den Bezug zur autorierten Level-Platzierung auf beiden Rollen. H07a bleibt ohne diese Nachweise host-only.

Die Variable akzeptiert 1–4 verschiedene exakte ASCII-Namen (Buchstaben, Ziffern, Unterstrich, Bindestrich, je 1–63 Zeichen). Fehlend oder leer bleibt still. Eine ungültige oder überlange Liste meldet einmal `disabled`; gültige unbekannte Namen bleiben ohne Probe. `load_gen` ist der lokale Änderungszähler im erfassten Setup-/Play-Stamp. Nach der Messung Steam beenden, den persistenten Benutzerwert mit `[Environment]::SetEnvironmentVariable('KCDMP_TEST_NPCPROV',$null,'User')` entfernen und aus frischer Umgebung starten.

### H07 · gemeinsame Testkarte für einen Gasttermin

1. **Vor dem Termin (Host).** Gleiche freigegebene Build-ID für DLL, Agent, Relay und PAK vorbereiten. Wegwerfprofile, Original-NPC mit dokumentierter Level-Platzierung, Stand-in-Kandidat und beide lokalen Logpfade bereitlegen. Falls der exakte WO-131-Name noch fehlt, den ersten Ermittlungslauf aus dem H07a-Abschnitt einplanen. Ohne verfügbaren Gast-Bind bleibt die jeweilige Probe offen.
2. **Sitzung beginnen (beide).** Gleichen Build und denselben Join dokumentieren. Beide prüfen im eigenen nativen Log, dass die ausgewählten Namen unter `MP-NPCPROV armed` stehen. Host und Gast probieren je einmal `mp_npc_handoff_on`: im jeweiligen Agent-Log bleibt `effective=off`, beim verbundenen Host mit gemeinsamer Welt wegen `npc-origin-unproven`, beim Gast wegen `requires-current-host`.
3. **Original, dann gleichnamiger Stand-in.** Für das Original Host-Batch, Empfang, Gast-Bind und autorierte Platzierung auf beiden Seiten zusammenführen. Für den Stand-in die Körperzuordnung im aktuellen Lauf wie oben wiederholen. Als Zusatzmessung ist `mp_npc_trace identity <name> <hexEid>` mit der jeweils lokalen aktuellen EID möglich; anschließend `mp_npc_trace identity-off`. Körper-GUID, erfolgreiche lokale Auflösung und vererbbare SharedSoulGuid allein lassen die Herkunft offen.
4. **Rebind, Weltwechsel und Wiederbeitritt.** Alten lokalen Körper und Ladeabschnitt festhalten. Nach Wechsel auf beiden Seiten frische Zeilen und neue lokale Zuordnung verlangen. Beim Wiederbeitritt Join-ID, Gast-Ready und Host-Resume für denselben Versuch prüfen. Eine Ablehnung wegen eines ungeklärten unmarkierten Saves separat erfassen. Nur die betreffenden Zeilen ohne Personenkennungen aufbewahren.
5. **Ende.** Messoptionen wie im H07a-Abschnitt entfernen. Ein aktiver Owner-Wechsel gehört erst in eine spätere Abnahme mit belegter Herkunft, bestätigtem Schreibstopp des alten Owners und gebundenem Commit des Relays. Mit dem vorliegenden Build endet der gemeinsame Termin nach Schritt 4.

### H07a: Solo-Abgleich nach Welt-Reload

Für einen ausgewählten NPC (z. B. `ttkc_jezek`) dieselbe geprüfte Layerdatei und
dieselbe Level-PAK verwenden. Im abgeschlossenen nativen Hostlog desselben
Spielprozesses die beiden physischen `MP-NPCPROV stage=batch-row`-Zeilen vor
und nach dem bewusst ausgeführten Welt-Reload auswählen. Beispiel mit
Platzhaltern für Dateien und Zeilennummern:

```text
python tools/digest/npc_placement.py LAYER LEVEL_PAK ttkc_jezek --host-log HOST_LOG --host-lines VOR NACH
```

Exitcode 0 und `host_observation.relation=equal` dokumentieren zwei lokale
GUID-Roundtrips mit der geprüften Platzierungsreferenz bei gestiegener
Ladegeneration. Fehlt die zweite Probe, bleibt der Vergleich offen.
`live_binding=unverified` gilt auch bei Gleichstand: Originalherkunft,
Stand-in-Gegenprobe und aktuelle Gastbindung sind gesondert zu belegen.

**Solo ohne NPC-Stream.** PAK, Agent und DLL aus demselben Stand verwenden.
Vor dem Prozessstart genau einen Kontrollnamen mit
`KCDMP_TEST_NPCPROV=ttkc_jezek` auswählen. Nach bestätigtem Host-Play
`mp_npc_trace host-probe GUID` einmal in der Spielkonsole ausführen. GUID ist
der vollständige 8-4-4-Wert des erfolgreichen statischen Platzierungsprüfers.
Die DLL liest den Körper über diese GUID auf Main; der Name dient nur dem
Abgleich des Ergebnisses. Im nativen Log die Zeile `stage=host-probe` suchen.
Erst nach einem echten Reload und erneutem Host-Play den Befehl wiederholen.
Für diese beiden physischen Zeilen den obigen Offline-Aufruf um
`--host-probe` ergänzen. Höchstens acht aktivierte Versuche pro DLL-Prozess.
Bei Ablehnung oder fehlender zweiter Probe bleibt der Vergleich offen.

Vor dem Solo-Aufruf den Host-Agenten samt Shared-World-Rolle **vor** einem
regulären Laden der isolierten Testwelt verbinden. Im selben Lauf auf
`MP-W206 host: a load`, die Identifikation `MP-HENRY host: world … henry=on`
und den aktuellen Agentzustand `role=host gen=G world=W phase=Play link_hold=0`
mit G und W jeweils ungleich null warten. Eine zusätzliche Speicherung ist
hierfür nicht vorgesehen. Bleibt W null, endet die Vorbereitung ohne Probe.

Vor dem Konsolenaufruf im vorhandenen lokalen Lua-Lesezugang des Harness
`KCD2MP.w137.host == true`, `KCD2MP.w137.joiner == false` sowie die
**tatsächlich gelesene** Tabelle `KCD2MP.w136.loadSequence` prüfen:
enabled, phase 5, flags 0, generation gleich G (als Dezimalzeichenfolge),
session des aktuellen Publishers und positive aktuelle revision. Bei fehlendem
Readback oder einem zwischenzeitlichen Rollen-/Loadwechsel abbrechen.
Der Agent vergleicht Publisher und Revision bei der Anfrage erneut.
`w137.active=false` ist beim alleinigen Host erwartbar.
