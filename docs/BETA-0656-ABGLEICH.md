# Abgleich mit der öffentlichen Beta vom 4. Dezember 2026

**Inoffizieller Fork, kein offizielles Release.** Basis: Draft #79
(`7dc53dd29fb792960a2616a788d5420c5eb68214`, VERSION 0.65.2). Referenz:
[DeepFriedDepp v0.65.6-beta](https://github.com/DeepFriedDepp/KingdomCome-Together/releases/tag/v0.65.6-beta)
(`b0eb46b9872b4dd37f4891e7f7285f6b17bd2751`, VERSION 0.65.6).
Der offizielle Installer wurde heruntergeladen und nicht ausgeführt.
Verglichen wurden die Quellstände, nicht der Inhalt privater Spielstände oder
das Spielbild. Der direkte Tree-Diff betrifft 984 Dateien (+27.057/−99.759);
er ist kein sinnvoller Merge-Plan. Beide Seiten melden Protokoll 10, was
keine Kompatibilität gemischter Clients beweist.

| Thema | Draft #79 | Öffentliche Beta | Entscheidung |
| --- | --- | --- | --- |
| Join, private Saves, Uhr und Rejoin | Eigene Host-Kalenderquittung vor Load, privater Rückkehrbeleg und Save-Leases, sowie in #79 dokumentierter Join- und Abbruchtest | Anderer Implementierungspfad. Die Fork-Dateien für Host-Kalender, Host-Neustart und private Rückkehr fehlen im Release-Tree in dieser Form. | Fork behalten. Kein Wechsel der Speicher- oder Host-Autorität aufgrund des Versionsschilds. |
| Clinch / Griffkampf | Die native Paarprobe verlangt am Ende zwei lesbare Scopes. Ein benannter Clinch wird jedoch vom bestehenden Row-Parser verworfen; bei zu langen Namen wirft die Serialisierung. | WO-224 behebt die Übertragung mit kurzem Hash und ergänzt einen separaten Engine-Start, synchrones Ende und Combos. | **Hash-Kodierung jetzt übernommen.** Nativen Start/Ende und Combos nicht neben den Fork-Pfad stapeln; zuerst A/B-Spielszenen. |
| NPC-Ziel und Gäste | WO-209 wählt zwischen Host, frischem Fallback und Altpfad. | WO-223 lässt NPCs den Gast erkennen und berichtet auf seinem Teststand unter anderem 23/25 Camps mit einem Gegner pro Spieler binnen 5 s; nicht alle Teilziele bestanden. | Kandidat für einen getrennten Port. Erst Repro nach Host-Tod und in der Taverne, dann gemeinsamen Owner festlegen. |
| Tod und Performance | Aktionseigentum wird vor dem Aufräumen geprüft; Frame-Snapshot und Messlog vorhanden. | WO-224 testet eine frühere Engine-Ragdoll-Anfrage ohne rohen 2,5-s-Fallback. Der seltene Gastabsturz bleibt in den Release-Hinweisen offen; die WO-224-Abschlussmessungen fanden drei schlechtere Ortsvergleiche in drei Paaren gegenüber der dortigen Basis. | Kein pauschales „Beta schneller/stabiler“. Den Todespfad nur als eigenes Paket gegen aktuelle Logs prüfen. |

## Übernommener Code: WO-224-Hash für Clinch, ohne Engine- oder Owner-Wechsel

Die [Upstream-Regel in ProtocolWo224.cs](https://github.com/DeepFriedDepp/KingdomCome-Together/blob/v0.65.6-beta/dotnet/KcdMp.Protocol/ProtocolWo224.cs)
von DeepFriedDepp/den Kingdom Come: Together Contributors ist die Vorlage:
32 Hexzeichen für die zweite Row (wenn vorhanden), dann Unterstrich plus
8 Hexzeichen für den FNV-1a-Hash des Gegners (wenn vorhanden). Copyright- und
Herkunftshinweise in NOTICE/AUTHORS bleiben erhalten. Die Implementierung im
Fork nutzt die bestehende ASCII-Namensbegrenzung und vermeidet ein UTF-8-Array
für jeden Lookup. Der Empfänger verwendet die Kennung nur als Fallback,
wenn der bisherige Pfad keinen Gegner findet. Eine unbekannte/mehrdeutige
Kennung bindet kein Ziel; die native Paarprüfung bleibt verbindlich.

- **Basisbeleg:** `Wo197.cs:121–139` schreibt `|name`; `ProtocolV8.cs:219–244`
  lässt nur ASCII-Buchstaben, Ziffern und Unterstrich zu und begrenzt das Feld
  auf 42 Bytes. Repro gegen #79, 7. Dezember, 09:44:42 Europe/Berlin:
  Enter `row-parser-rejected`; zwei Move-Fixtures `name-over-payload-limit`.
  Der Upstream dokumentiert diese Fehlerklasse auch mit 36 gesendeten und 0
  empfangenen Events auf dessen altem Stand. Das ist kein Live-Log des Forks.
- **Löschliste:** Rohname mit Pipe-Trennzeichen und seine nie auf dem Draht
  erreichbare Auswertung entfallen. Kein neuer Nachrichtentyp, Schalter,
  eigener Zustands-Owner oder zweiter Animationspfad.
- **Performance:** höchstens neun Zeichen für den Namenszusatz, höchstens
  41 Bytes Namensfeld bzw. 63 Bytes Event-Payload. Keine neue Rate/Schleife
  pro Frame, kein Engine-I/O. O(n) über bekannte Kopien nur bei einem Clinch,
  wenn die normalen Abfragen keinen Gegner liefern; kein Keys-Snapshot.
  Frames im Spiel sind nicht vermessen.
- **Live-Abnahme:** Mit derselben Build-ID auf beiden PCs Start, Bewegung
  und Ende eines Griffs beidseitig filmen; danach unmittelbar weiterkämpfen.
  Beleg: `MP-W197-STATS clinch_out/clinch_in`, `MP-ACTION ... kind=AvatarClinch`,
  bei genutztem Fallback `source=clinch-hash`, und `MP-FIX PAIR ...` für
  die bestehende Paarbeobachtung. Empfang ist kein Beweis für Bewegung.
  Rollen tauschen, zwei und danach drei/vier Spieler prüfen; nach Reload
  und Rejoin dürfen alte Events nicht wieder aufleben.

## Fairer A/B-Test

Sichert den Spielstand und verwendet pro Build eine separate Kopie desselben
Ausgangspunkts, keine gemischte Sitzung und keine Überschreibung des laufenden
Testprofils. Messt dieselbe Route, Szene und Grafik-/Netzeinstellungen:
(1) Join und Heimkehr, (2) beide greifen denselben Banditen an, (3) Host stirbt,
Gast kämpft weiter, (4) Taverne mit dichtem NPC-Verkehr. Jeweils Host- und
Gast-Logs mit passendem Capture-Tag, Build-ID und Spielbild speichern.
A = #79, B = 0.65.6-beta, C = der spätere verifizierte Port-Kandidat.
Entscheidungsmaßstab wie bei [NightCoop](https://nightcoop.net/sdk-concepts):
ein NPC-Owner und sichtbare gemeinsame Effekte, kein zweiter Schreiber
zum Kaschieren einer fehlenden Animation.

Quellen: [WO-223](https://github.com/DeepFriedDepp/KingdomCome-Together/blob/v0.65.6-beta/docs/WO-223-findings.md)
· [WO-224, Repros und Messwerte](https://github.com/DeepFriedDepp/KingdomCome-Together/blob/v0.65.6-beta/docs/WO-224-findings.md)
· [Draft #79](https://github.com/Cxsmxs-afk/KingdomCome-Together/pull/79).
