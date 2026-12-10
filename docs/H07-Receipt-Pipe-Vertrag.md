# WO173 · Eingangskontrolle für eine spätere Pipe-Aushandlung

**Entscheidung auf 738e2bf7.** Die bestehende Capability gehört dem Edge-Transport. Der Agent sendet im Rahmen 0x2B genau FF. Die DLL antwortet im Rahmen 0xAC mit 01 seq FF 00 01. Die letzte Eins ist die Edge-Version. Alter und neuer Agent würden mit dieser Anfrage dieselben Bytes senden. Die DLL kann daraus keine Zustimmung zu Trefferquittungen ableiten.

| Geprüfte Grenze | Folge für gemischte Builds |
|---|---|
| Native Reader und ingest akzeptieren für diese Sofortantwort genau ein Body-Byte (pipe_control_reader.h, immediate; pipe_server.cpp, ingest). | Ein Anhang an FF landet beim alten Reader im normalen FIFO. Keine erweiterte Testanfrage senden. |
| CombatPipe.Edge.cs, ProbeEdgeAsync, verlangt die exakte fünf Byte lange Erfolgsantwort. | Ein Trailer oder eine höhere Version würde beim alten Agent den regulären Edge-Transport deaktivieren. |
| Der Agent speichert den Erfolg pro Pipe-Objekt und löscht ihn in OnDropEdge. | Ein späterer Receipt-Vertrag muss seinen eigenen Zustand beim Austausch des Streams verwerfen. EdgeActive allein reicht nie aus. |

**Freigabebedingungen für eine spätere Erweiterung.** Vor dem ersten zusätzlichen Byte braucht der Agent eine unabhängig belegte, zur aktuellen DLL-Instanz gehörende Entdeckungsmöglichkeit. Eine gleichlautende Build-ID oder ein gemeinsamer Umgebungsschalter reicht hierfür nicht. Erst mit dieser Voraussetzung einen separaten, rein lesenden Versionsaustausch erproben. Beide Seiten müssen ausdrücklich zustimmen. Bei fehlender Antwort, unbekannter Version oder Streamwechsel bleibt der Receipt-Pfad aus. Eine verspätete Antwort der alten Pipe darf die neue Instanz nicht freischalten. Für den neuen Stream sind Entdeckung und Zustimmung zu wiederholen.

Die spätere Agent-Auftragsnummer unter dem vorhandenen Schreib-Lock nach letzter Prüfung des konkreten Streams unmittelbar vor WriteFrameLockedAsync vergeben. Parallele Aufrufer dürfen sie nicht vorab reservieren. Bei unklarem Write den Auftrag auf der Verbindung nicht wiederholen. Die native Dispatch-ID, die Hold-ID und die einmalige Receipt-ID haben getrennte Aufgaben. Op18 (33 Antwortbytes) und Op28 (34 Antwortbytes) behalten ihren Vertrag. Der lokale Teststand hält acht Tickets; ein neuntes verdrängt keinen Eintrag.

**Abnahme.** Der Agent-Test Edge_probe_accepts_only_its_exact_existing_reply benutzt CombatPipe und einen Named-Pipe-Server als DLL-Double. Der native Test wo216_tests speist vollständige Frames in den Produktionsreader. Diese Kontrollen prüfen den vorhandenen Einstieg. Die spätere beidseitige Aushandlung braucht zusätzlich beide Mischrichtungen, Ablehnung bei einseitigem Opt-in und Reconnect mit verspäteter Altantwort. Bis dahin bleiben Trefferanwendung, Finisher und Namensfallback aus diesem Vertrag unerreichbar.

## Getrennte Entdeckung über WO211-Status

Op144 ist eine bereits registrierte, lesende Statusabfrage. Der neue Agent sendet auf dem konkret erfassten Stream zunächst genau die bestehende Statusanfrage. Nur ein Testbuild der DLL mit KCDMP_TEST_BOUND_RECEIPT_APPLY und explizitem KCDMP_TEST_RECEIPT_DISCOVERY=1 stellt seinem regulären Statustext das Angebot voran. Ein alter Agent zeigt diesen zusätzlichen Text bei einer so armierten DLL lediglich an. Bei einer alten DLL bleibt der Agent beim ersten normalen Statusframe. Der Agent benötigt denselben expliziten Umgebungsschalter. Das Testbuild-Makro allein reicht nicht.

Die zweite Anfrage innerhalb derselben Statusoperation enthält RCP?, Version 1 und 16 frische Zufallsbytes. Nur die vollständige typisierte RCP!-Antwort mit unveränderter Challenge auf derselben Pipe zählt. Der Agent teilt pro Stream genau einen zeitbegrenzten Versuch; auch ein Fehlschlag wird für diesen Stream gespeichert. Ein neuer Stream beginnt neu. Der bestehende WO211-Statusaufruf löst die Prüfung aus. Die opt-in Ergebniszeile MP-RECEIPT discovery=v1 belegt die erfolgreiche Nur-Lese-Abfrage. Sie gibt keinen Auftrag frei. Die DLL speichert keine Einlöseberechtigung. Build-ID, Prozess-ID, Instanzname und Logs sind keine Eingaben des Vergleichs.

Abnahme: ReceiptDiscoveryTests und Exact_edge_reply_parser im Clienttestprojekt, außerdem python3 tools/rig/hit-receipt-replay/status_discovery.py. Die Engine und der Relay sind für diese Tests nicht erforderlich.
