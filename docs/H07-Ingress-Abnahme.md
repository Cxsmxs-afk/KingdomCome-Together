# H07 · Offline-Abnahme an der Pipe-Lesegrenze

Basis c94401ae (Avatar-Jump), darauf WO143 Op 4/8 und WO208 Op 133. Übergabe im Spiel aus.

| Replay unter tools/rig/strict-release-replay | Befund |
|---|---|
| jump.py | 8/8, einschließlich Ersatz bei Teilframe und nach vollständigem Empfang |
| shot.py | 11/11, einschließlich gültigem OneShot/Stop, Ersatz vor lokaler Erfassung, Life-Wechsel und Batch |
| fall.py | 9/9, gültiger Fall einmal, verspäteter Fall für B null, auch im Batch |

Jeweils mit Python 3 starten. Der Replay verwendet den nativen Control-Reader, beim Batch dessen Payload-Parser, die Reader-/Dispatch-Stempelausdrücke und die Aufnahme im jeweiligen Handler. Die Fixture steuert die Reihenfolge zwischen Reader und Main. Engine-Ausgang und Windows-Marshaling benötigen eigene Abnahme.

Der erste Byte-Empfang erfasst die atomare Obergrenze publizierter Bindungen. Die einzige produktive Vergabestelle vergibt monoton auf Main und weist Überlauf ab. Der Publisher setzt Slot und Obergrenze unter seiner bestehenden Sperre; der Reader liest ausschließlich die atomare Grenze. Es gibt keine Engine-Abfrage und keinen neuen Mutex beim Lesen. Ein inzwischen gebundener Körper über der Grenze scheidet aus. Die Scope-Prüfung gilt für jede einzelne Batch-Operation bei Ausführung. Die regulären WO208-Animationszeilen bleiben verarbeitbar; die zusätzliche Prüfung betrifft ihre Fallbindung.

Vor dem ersten Byte schon ersetzte Körper bleiben anhand dieses lokalen Belegs ununterscheidbar. Ein bereits zuvor gebundener gleichnamiger Körper ist ebenfalls kein Herkunftsbeleg. Keine Aussage zur Netzwerkherkunft, Gastautorität, Windows-DLL oder Ingame-p95.
