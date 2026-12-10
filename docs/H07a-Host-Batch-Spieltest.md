# H07a: Host-Probe gegen den echten NPC-Sender

Windows, 10.12.2026 (Europe/Berlin). Eine KCD2-Modding-Tools-Instanz mit Wegwerfprofil und rein lokalem Host. Diagnosestand: Agent und Startup-Lua aus `be362e65`, native DLL `f26adc17` (nativer Quellstand identisch); keine Release-Abnahme. Kein Gast, kein Eingriff in Spielstände oder die normale Installation. Auswertung mit den unveränderten Prüferdateien aus `7358b664`.

| Kontrolle | Tatsächlicher Befund |
|---|---|
| Sender aktiv, erste Ladung | `batch-row` 11:34:22.831 (Z. 292) und `host-probe` 11:34:23.338 (Z. 293): Jezek, EID `0x1871`, Body-GUID `ac46ad50-6dca-4364`, Ladestempel `4294967323`. |
| Sender aktiv, erneute Ladung | `batch-row` 11:34:39.704 (Z. 333) und `host-probe` 11:34:39.824 (Z. 334): dieselbe EID und Body-GUID, gemeinsamer neuer Ladestempel `8589934635`. |
| Kreuzprobe | Probe der ersten Ladung und Batch-Zeile der zweiten: Prüfer meldet `batch-probe-scope-mismatch`. |
| Sender aus | Nach bestätigtem Abschalten des nativen Senders lieferte die manuelle Probe um 11:34:41.667 (Z. 337) weiterhin dieselbe NPC-Kennung. Im Kontrollfenster von 4,5 s entstand keine neue native Batch-Zeile für Jezek. |
| Abbau | Test und Cleanup Exit 0; Host, Relay und Testspiel geschlossen. Prüfsummen der normalen Saves identisch; beide Spiegel geprüft. |

Die Batch-Zeile stammt aus dem Packpfad (`native/KCDMP/wo138.cpp:400,550`); die gezielte Probe nutzt getrennt den Engine-GUID-Lookup (`native/KCDMP/pipe_server.cpp:2234–2241`, Stand des Prüfers). Positiv- und Kreuzprobe wurden nochmals mit dem separaten Prüfer ausgewertet.

**Beweisgrenze:** Gültiger Host-NPC in der gepackten Zeile, keine Live-Gastbindung, keine Eigentümerübergabe und kein Rejoin-Fix. Der Prüfer akzeptiert weiterhin eine frühere Batch-Zeile desselben Ladestempels zusammen mit der späteren Sender-aus-Probe. Das belegt Identität im Ladeabschnitt, aber keinen neuen Versand zum Zeitpunkt der Probe. Für die Sender-aus-Kontrolle zählt deshalb ausdrücklich nur eine neue Zeile aus dem Kontrollfenster.
