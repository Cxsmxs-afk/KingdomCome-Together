# H07a · Gegenprobe im echten Windows-Host

Kontrollierter Lauf mit **einer** KCD2-Modding-Tools-Instanz, Wegwerfprofil und lokalem Testbot. Die Einmalmarkierung war ausschließlich für den ersten Transfer im Testprozess aktiv. Der Vergleichslauf ohne Marker ist in [H07a-Save-Fence-Rejoin.md](H07a-Save-Fence-Rejoin.md) dokumentiert.

| Lauf | Transfer A und Cancel | Folgeversuch B |
|---|---|---|
| A ohne Marker | Dateitransfer geprüft, Host aus dem Hold zurück | Vor dem Angebot mit `previous-save-unresolved` verweigert |
| A einmalig markiert | Native Annahme mit passendem Marker; Writer meldete erfolgreichen ManualSave. Der Bot prüfte den Transfer und brach vor Done und Ready ab; der Host bestätigte Resume. | Andere Join-ID, kein Marker, neuer vollständig geprüfter Transfer (`second-transfer-verified`). Nach dem eigenen Cancel von B blieb der reguläre Save-Fence wieder stehen. |

Die getrennten Belege dafür sind das Bot-Log (`attempt=A/B`), der Host-Agent (`phase=saving`, Angebotsfolge 1 und 2, bestätigtes Resume), das native Log (genau eine `WO178-TRANSFER-PROBE`-Annahme) und die Engine-Zeilen zu Abschluss und Disc-Erfolg für beide ManualSaves. Der erste Auswerteversuch verglich Join-IDs mit und ohne das Präfix `0x`; die Nachauswertung normalisierte ausschließlich dieses Präfix und bestätigte beide Versuche in den gespeicherten Logs. Keine Testdaten aus dem echten Spielerprofil wurden verwendet oder veröffentlicht. Reguläre Saves und Spiegel waren nach dem Abbau unverändert.

**Abnahmegrenze:** Der Marker zeigt, dass eine zugeordnete Abschlussquittung den Folge-Transfer ermöglichen kann. Er ist **kein Fix für reguläre Saves**. Der Testbot lädt die Welt nicht und sendet weder Done noch Ready. Für die Spielfreigabe fehlen der belastbare Abschlussbeleg ohne Testmarker und ein regulärer Gast, der nach dem erneuten Beitritt tatsächlich Ready erreicht.
