# T4 visible-action acceptance

Use a disposable local test profile, a matching fork client and relay, a separate save copy, and level ground with three metres of clearance to either side and two metres ahead. The operator chooses a scene before starting the test session. Reserve one lane per actor. To test two actors, prearrange both lanes in that same session. Do not launch other jobs, rerun a bot, or reconnect during the session.

The existing human host loads the test profile first. A second human can observe from another PC. Run the test tool from the host machine with Python 3 and a .NET 8-compatible SDK. The host native log must already exist and be readable. Substitute the actual local path and local relay port. PowerShell example:

```powershell
$env:KCDMP_TEST_BOT = '1'
python tools/bothost/bot-joiner --test-bot --role joiner --scenario visible-action-left --bind-log "<host native log>" --port <local-relay-port> --duration 60
```

For the optional second actor use `visible-action-right` in its own prearranged console. The clock starts independently at each actor’s bind. Match UTC milliseconds and peer IDs across consoles. Synchronize the two PC clocks before recording both screens. Ctrl+C stops the foreground run. A run has a 90-second maximum and a 20-second bind timeout. After an abort, verify proxy removal on both screens before starting a fresh isolated session.

| Scene time | Required event | Record on host and observer screens |
|---|---|---|
| Before 0 | Join, verified world, Ready/Resume, fresh native bind for the assigned peer and a nonzero entity ID | One identifiable proxy appears at the host-relative start. An event alone does not certify rendering. |
| 0–2 s | Stand at host X ±3 metres | Compare the stationary proxy on both screens. |
| 2–8 s | Walk 2 m along positive world Y, pause 1 s, walk back, pause 1 s | Check both endpoints, facing change, gait and stationary feet. |
| 8–10 s | One regular T4 attack commit using the existing swing row | Record any swing independently on each screen. |
| 10–13 s | Stationary crouch | Check held posture on both screens. |
| 13–15 s and leave | Clear crouch, neutral pose, close peer connection | Both screens return to standing, then remove the proxy. Record leftover bodies or stuck poses. |

**Combat acceptance.** The scene can emit an attack intent. Its T4 interface lacks an authoritative command to acquire a specific NPC target, execute a target-directed attack or reactive block, and return the engine result for that peer and target. For the separate engine test, capture the target identity, authoritative contact/block event, outcome, and matching guest presentation. Mark contact and final receipt unknown until those observations exist. Visible motion, relay delivery and an NPC animation alone do not establish contact. This scene emits no hit or HP commands.

**Cloud check.** Run `dotnet test dotnet/KcdMp.Relay.Tests --filter FullyQualifiedName~T4Bot`. The fixture supplies a synthetic native bind line and observes the real relay. Rendering, collision, NPC AI, actual contact, and Windows packaging require separate acceptance. Keep logs, save files, configuration and captures outside the repository.

## Solo-Training am lokalen Host

Ein Host und ein Testavatar können im vorhandenen Modus für getrennte Welten trainieren.
Der Host muss diesen Modus am Relay ausdrücklich gemeldet haben. Der bestehende Host meldet
ihn nach dem Wechsel von gemeinsamer zu getrennter Welt. Auf einem frisch gestarteten Host
ohne Modusmeldung wartet der Bot bis zum Laufzeitlimit. Der Host braucht eine geladene Welt,
eine freie Trainingsfläche und sein aktuelles natives Log. Start wie oben mit
`--scenario solo-training` und `--bind-log`. Ctrl+C beendet den Peer.

Nach der nativen Bindemeldung steht der Bot, geht zwei Meter, hält, geht zurück,
sendet einen Angriff und hält anschließend drei Sekunden die rechte Deckung. Die
letzten zwei Sekunden sind neutral. Bewegte Positionssamples haben einen Mindestabstand
von 100 ms außerhalb von Phasenwechseln. Der Log zählt geschriebene Positions- und
Aktionspakete. Ein bestätigter NPC-Bind belegt die Zuordnung des Proxys. Sichtbare Schritte,
Deckung und Gegnerkontakt brauchen eigene Spielbeobachtung. Beim Abbruch schließt der
Test seinen Relay-Peer; dessen regulärer Disconnect räumt den zugehörigen Proxy auf.

Für Schlagtraining verwende im selben Aufruf `--scenario solo-training-long`.
Nach den regulären 15 Sekunden bleibt der Testavatar weitere 180 Sekunden neutral
an seinem Endpunkt. Der Timer läuft ab Figurenbindung. Strg+C im Bot-Terminal
beendet den Lauf früher. Das normale `solo-training` endet weiterhin nach 15 Sekunden.

## Mitspieler im Testterminal

Im lokalen, explizit freigegebenen Solo-Training denselben Aufruf mit
`--scenario companion` verwenden. Nach der neuen Bindemeldung im Bot-Terminal
einen Befehl eingeben und Enter drücken:

| Befehl | Wirkung im gesendeten Bewegungszustand |
|---|---|
| `follow` | Auf den laufend empfangenen Host-Standort zugehen, bei 2 m halten. |
| `here` | Den jetzt empfangenen Host-Standort als festen Zielpunkt merken. |
| `goto X Y Z` | Weltkoordinaten mit Dezimalpunkt anlaufen, bei 0,25 m halten. |
| `halt` | Aktuelles Ziel verwerfen und stehen bleiben. |
| `leave` | Neutralen Zustand senden und Verbindung schließen. |

Auf freier, ebener Trainingsfläche benutzen. Der Peer sendet gerade Schritte
mit höchstens 1 m/s. Hindernisse kann er weder erkennen noch umgehen. Ziele
über 20 m Entfernung oder mit mehr als 0,5 m Höhenunterschied brechen den
Auftrag ab. Nach drei Sekunden ohne frische Hostposition oder 30 Sekunden
Befehlsalter ist ein neuer Befehl erforderlich. Die Szene endet nach 180 s
ab Bindung, bei einem Sitzungswechsel oder bei Verbindungsabbruch.

**Lokaler Anschluss für ein späteres Testbot-Menü.** Ein Eintrag bezeichnet
den aktuellen Bot-Prozess und dessen Relay-Peer aus `PEER connected id=…`.
Erst `spawned=native-bind-confirmed` ordnet diesem Peer eine Figur zu.
Der Konsolenadapter übergibt die obigen Befehle an
`CompanionControl.Dispatch` auf dem Bewegungsloop. Ein späterer lokaler
Adapter muss dieselbe gebundene Instanz adressieren und beim Disconnect seine
Auswahl und ausstehenden Befehle verwerfen. Befehle erhalten eine lokale Sequenznummer und eine Quittung mit Grund
(`Accepted`, `Rejected`, `Halted` oder `Expired`). Separat protokolliert der Peer
`pose=sent reason=…` und der Prozessabschluss. Zielerreichung bezeichnet
die gesendete Position. Sichtbarkeit und Kollision sind im Spiel zu prüfen.
Ein Kartenwegpunkt und ein Menütransport sind hier noch offen.

Rejoin bleibt ein separates Paket mit neuer Sitzung, Bindung und leerer
Befehlsliste. Für die spätere Story-Fixture auf einem eigenen Testsave einen
regulären Dialog am Host beginnen und dessen angebotene Wahl über den
vorhandenen Dialogpfad bestätigen. Host-Ergebnis und Gastanzeige getrennt erfassen.

### Voraussetzung für die Steuerung über Standardpipes

Der Rig-Aufruf in `tools/rig/scenarios.py` leitet die Ausgabe in das
Szenariolog. Der Wrapper `tools/bothost/bot-joiner` vererbt die
Standardstreams an AvatarPeer. Keiner dieser Aufrufe richtet für Companion
ein eigenes Paar anonymer Steuerpipes mit Sitzungs- und Botlaufkennung ein.
AvatarPeer weist umgeleitete Eingabe für Companion beim Start ausdrücklich
ab. Eine umgeleitete Eingabe allein belegt keinen Start durch den Rig.

Der Host-Adapter muss beim expliziten Testsitzungsstart beide Pipe-Enden
dem einen Kindprozess zuordnen und Sitzung und Botlauf festlegen. Erst nach
`VisibleAction.AwaitBind` und `companion.Begin(myId, entity)` kann das Kind
die aktuelle Bindung für diesen Lauf zurückmelden. Jeder Auftrag referenziert
Sitzung, Lauf, Bindung und eine innerhalb des Laufs steigende Befehls-ID.
Zulässige Operationen sind Folgen, Ziel (lokal geprüfte Koordinate oder Here)
und Halt. Die Bewegungsschleife prüft die Bindung vor Dispatch und ordnet die
Quittung derselben Befehls-ID zu. Eine Positionssendung wird separat gemeldet.

Der Host-Gate-Patch muss außerdem die Trennung von Protokollausgabe und
normalen Konsolenlogs festlegen. Für EOF, verlorene Bindung, ersetzten Lauf
und Überlast muss der Adapter ausstehende Bewegung verwerfen und neutral
enden. Bis dieser Startvertrag vorliegt, bleibt die Terminalsteuerung der
vorhandene Einstieg.
