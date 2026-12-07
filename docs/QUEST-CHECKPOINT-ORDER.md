# Verspäteter Quest-Checkpoint beim Gast

Untersuchte Basis `bf3cc1757e64ecd62512648c41b10aebeae9a20c`. Der Feldbericht nennt einen Snapshot 68 ms vor dem Host-Schritt und einen Gastvergleich 1,7 s später. Danach spielte die Hochzeit während des Gefängnisdialogs erneut. [WO-228, Abschnitt 3.2](https://github.com/DeepFriedDepp/KingdomCome-Together/blob/main/docs/WO-228-findings.md#32-what-was-done)

## Was der Test durchläuft

Synthetischer Host → TCP-Relay → Gast-ReceiveLoop → WO-137-Worker bzw. WO-151-Stash → CombatPipe-Questoperation. Ein In-Memory-Endpunkt beantwortet die echten Op-Bytes. Ein bekannter Port löst Op 2 aus, ein fehlender Port läuft über W164NoteMismatch und den vorgezogenen Dialogabgleich mit Op 9. Die lokale Unix-Socket-Erzeugung für die Named Pipe war gesperrt. Die Prüfung beobachtet daher die angeforderte Mutation in einem simulierten Questzustand. Der Engine-Mainthread und echte Spielstände sind unbeteiligt.

Am 7. Dezember 2026 um 10:41:25.9648014 UTC ergab der unveränderte Gastvergleich für den Direktempfang mit Port den Endwert 1 nach zwei Writes. Erwartet waren der neuere Wert 2 und ein Write. Dasselbe Ergebnis lieferten die drei anderen Kombinationen aus Stash und Port. Vier weitere Testfälle lassen ein Host-Delta während der Gastabfrage bzw. unmittelbar vor der simulierten Mutation ankommen. In allen vier führte der alte Auftrag einen Write aus.

Der Reload-Test rückt die bekannte Host-Weltepoche nach dem Stash vor. Der Teilfix erhält den ursprünglichen Stempel und verwirft die alte Arbeit. Ein frischer zweiteiliger Checkpoint vergleicht beide Teile und beseitigt eine absichtliche lokale Abweichung. Die übrigen acht Regressionstests halten die offene Anforderung fest.

## Warum die Empfangszeit nicht genügt

Der Sender merkt sich in GameBridge.Wo137.cs den Wert, Port und lokalen Zeitpunkt. Wo137SendCheckpointAsync liest die Engine asynchron, prüft Wertgleichheit und sendet alle Teile mit Token 0. Die Textform enthält Teilnummer, Gesamtzahl, Wert, Port und Pfad. Ein später Snapshot kann bei einer Rückkehr zum gleichen Wert bytegleich zu einem älteren sein. Auch Wo151HostRebaseAsync kann einen geladenen Zustand ohne neues Delta in die Sendertabelle eintragen. Ein nachträglich auf den Snapshot geklebter aktueller Sequenzstand würde einen während des Reads überholten Wert aufwerten.

Beim Gast erhält der bekannte Port einen Auftrag mit Seq 0. Der direkte Abgleich speichert Hostwert, Gastwert und lokale Zeiten. Die jeweiligen Pipe-Aufträge landen über pipe_server.cpp im Engine-Mainthread. Die Mutationen sind call_void(trig, port) und set_value_call in native/KCDMP/wo137.cpp. Ein vorheriger Wertvergleich kann übereinstimmen, obwohl der Reader inzwischen ein neues Host-Delta angenommen hat.

## Engster belastbarer Lösungsweg

1. Pro Host-Snapshot die bestätigte Welt und den Stand des Host-Queststroms vor dem ersten asynchronen Read festhalten. Die Sendertabelle braucht dafür eine konsistente Revision. Zeilen mit während des Reads geänderter Revision auslassen, auch bei einer Rückkehr zum gleichen Wert. Den Reload-Rebase an den beobachteten Run und dieselbe Welt binden.
2. Den identischen Schnitt durch den Hoststrom in allen Teilen übertragen. Eine eigene Snapshotkennung trennt überlappende Vergleiche mit gleichem Sequenzstand. Der vorhandene Token ist für Checkpoints frei. Bei einem geänderten Format die Versionsgrenze explizit festlegen. Der Gast akzeptiert nur den bestätigten Host. Pro Pfad genügt der neueste angenommene Host-Schritt derselben Sitzung und Welt. Weitere Teile desselben Snapshots dürfen weiterhin passieren.
3. Herkunft und Revision durch Stash, Portqueue, Retry und WO-164-Mismatch bis in den Schreibauftrag mitführen. Nach jedem asynchronen Read nachprüfen. Neue Deltas entwerten alte Arbeit schon beim Reader. Das Entfernen eines alten Mismatch muss an genau diesen Eintrag gebunden sein.
4. Für beide physischen Mutationen eine gemeinsame Reihenfolge zwischen Reader-Annahme und dem tatsächlichen Engine-Aufruf herstellen. Beispielsweise kann ein sitzungsgebundener, prozessübergreifend synchronisierter Revisionsspeicher am Reader aktualisiert werden. Der Engine-Thread prüft darin nach Portauflösung bzw. Typprüfung die noch gültige Revision und löst unter derselben Synchronisation den Write aus. Der kritische Abschnitt darf keine Antwort vom jeweils anderen Prozess benötigen. Reconnect, Reload, Rollenverlust und Pipe-Wechsel entwerten alle ausstehenden Aufträge. Ein weiterer Auftrag auf derselben blockierten Pipe kann einen bereits eingereihten Mainthread-Auftrag nicht rechtzeitig widerrufen.
5. Mit einem gehaltenen nativen Mainthread-Auftrag beide Reihenfolgen messen und die vollständige Ablehnung samt Grund gedrosselt loggen. Pro Pfad gebundene Metadaten beim Weltwechsel freigeben. Bei verdrängtem Verlauf erst einen neu belegten Snapshot zulassen.

## A/B auf zwei Testinstallationen

A mit der genannten Basis, B mit dem vollständigen Fix. In getrennten Wegwerfprofilen dieselbe Queststelle spielen. Einen Host-Checkpoint halten, einen neueren Schritt am Gast bestätigen, dann den alten Checkpoint direkt und über Catch-up freigeben. Je einen Pfad mit Port und ohne Port testen. Im A-Lauf MP-W137 MISMATCH mit anschließendem WO137-APPLY bzw. WO164-QSET zum alten Ziel suchen. Im B-Lauf muss die Zahl solcher Writes null sein. Die Szene darf nur einmal anlaufen.

Im zweiten Durchgang zwischen Stash und Freigabe den Host-Teststand laden. Für den Teilfix ist MP-W206 dropped mit alter und neuer Welt zu erwarten. Danach in derselben neuen Welt einen frischen mehrteiligen Snapshot mit absichtlicher lokaler Drift zustellen. Beide Teile müssen zählen und die Drift muss genau einmal korrigiert werden. Keine Spielprüfung durchgeführt.
