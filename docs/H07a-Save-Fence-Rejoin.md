# Wiederbeitritt nach abgebrochenem unmarkiertem Transfer

**Befund am Stand be362e65.** Der Windows-Host verifizierte die Datei und meldete WorldSaved seq=1. A erhielt und prüfte 1 446 223 Bytes. Nach Cancel vor Done/Ready bestätigte der Host die Rückkehr aus dem Hold. B erhielt unmittelbar darauf previous-save-unresolved. Das belegt einen vollständigen Transfer und einen verweigerten Folgebeitritt. Die Zuordnung der Datei zum konkreten Engine-Auftrag bleibt offen.

| Station | Welche Information tatsächlich vorliegt |
|---|---|
| Agent-Admission | GameBridge.Wo178.cs:269–282 legt je Auftrag ein Ledger-Element an. Identify und Transfer können getrennt offen sein. Nur bei vorhandenem Transfermarker wird der Terminalbeobachter angeschlossen. |
| Native Anforderung | wo178.cpp:696 übergibt Typ ManualSave, Slot -1 und optional den Marker. Der Rückgabewert quittiert die Annahme. Der reguläre Aufruf in Zeile 1043 liefert keine Writer-Auftragskennung zurück. |
| Angebot | GameBridge.Wo122.cs:545–562 lässt beim regulären Auftrag eine beobachtete ManualSave-Datei mit aktueller Anfrage, Annahme und Ankündigung zu. Die Dateiquittung erfüllt den Waiter. Sie entfernt kein Ledger-Element. |
| Markierter Vergleichspfad | GameBridge.Wo178.cs:25–49 verlangt passende Loginkarnation, Agent und Scope, terminale Schreibfolge und passenden geprüften Dateiinhalt. Erst dann entfernt Confirmed genau diesen Auftrag. |
| Cancel und B | GameBridge.Wo123.cs:887–890 übernimmt die offenen Aufträge beim Abschluss ohne Ready. Zeile 484 verweigert B vor dem Offer. Lua-Resume betrifft die Eingabesperre. |

**Gegenprobe:** In derselben Welt kann ein gewöhnlicher ManualSave vor oder nach dem Join-Save erfolgreich schreiben. Bei leerem Questnamen tragen Endereignis und Header in beiden Fällen denselben Typ und keine an der Admission reservierte Kennung. Individuelle Dateinamen, Größen und Hashes unterscheiden die Dateien, lassen aber beide Zuordnungen zu. Ein AutoSave ist hierfür keine ausreichende Gegenkontrolle.

**Nächste unterscheidende Messung:** Vor einem weiteren Spiellauf am exakten Windows-Build den Übergabepunkt vom angenommenen ManualSave an den finalen Writer bestimmen. Voraussetzung für Instrumentierung ist eine dort lesbare individuelle Auftragskennung oder die belegte Übergabe desselben lebenden Request-Objekts. Ein nackter wiederverwendbarer Zeiger reicht nicht. Erst bei belegtem Übergabepunkt den lokalen Auftrag an Admission, Übernahme und terminalem Writer-Ergebnis mit Pfad protokollieren. Identify und Transfer einzeln verfolgen. Beide Fremdsave-Reihenfolgen, Cancel vor/nach Abschluss, Duplikat und Scope-Wechsel unterscheiden. Fehlt eine Kante, bleibt der Auftrag offen. Eine Wiederholung allein mit weiteren Transfer-Hashes beantwortet diese Frage nicht.

**Abnahmegrenze:** Die sechs Fälle aus ManualWriteSequenceTests prüfen den Parser einschließlich Reihenfolge, Überlappung und fehlendem Erfolg. Für eine spätere Reparatur zusätzlich den regulären Gast nach A-Cancel über denselben Host bis zum Ready der neuen B-Join-ID verfolgen. Bei falschem, fehlendem oder veraltetem Abschluss muss die Ablehnung vor dem Offer erhalten bleiben.
