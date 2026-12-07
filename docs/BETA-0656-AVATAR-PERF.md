# Beta 0.65.6: Avatar-Suche und Hänger im Koop

Status: lokaler Quellkandidat auf dem kombinierten Beta-Port von Draft #79. Kein Installer und kein Live-Fix-Nachweis.

## Was belegt ist

- [Offene Upstream-PR #12 von paulwetzi](https://github.com/DeepFriedDepp/KingdomCome-Together/pull/12), Commit `30faba42`: Auf offizieller 0.65.6 ging die Avatar-Suche über den vollständigen REST-Index auf dem Spiel-Thread. Bericht: Dorf 38 MB, Stadt 148 MB. Auf dem langsameren PC in der Stadt ca. 9,2 s ohne Frame etwa alle 12 s. Abfrage des einzelnen Avatars: 37–81 ms bei derselben Identität. Das sind Fremdmessungen, keine Messung unseres Forks.
- Auf dem lokalen Kombistand `fb99fbc` ist derselbe Vollscan in `GameBridge.Wo144.cs` und `HttpGameTransport.cs` weiterhin vorhanden. Die separate PR ist nicht Teil des [öffentlichen Beta-Installers vom 4.12.](https://github.com/DeepFriedDepp/KingdomCome-Together/releases/tag/v0.65.6-beta)

## Kandidat

Den bestehenden lokalen Ghost-Körper (Entity, Generation, Lua-Geburt) über den vorhandenen WO-147-Op-3-Pfad lesen. Den vom Spiel gemeldeten GUID-Suffix bestätigen und den Körper nach der Antwort erneut prüfen. Pro Avatar ist höchstens eine Antwort in Arbeit. Keine Vollabfrage und kein neuer Pakettyp. In der Outfit-Konvergenz auf die bestätigte Live-Figur warten, statt während eines Fehlversuchs die gespeicherte gleichnamige Figur anzuziehen. Die übrigen direkten REST-Aufrufer bleiben unverändert.

Anders als die offene PR fügt der Fork weder einen Debug-Schalter noch eine Entity-ID zum Lua-Event hinzu: Das bestehende `ghostid`-Mapping ist die Quelle. Deshalb fehlende/verspätete Bindung gezielt im Spiel abnehmen. Kein Eingriff in Spielstände, Quest-, Uhr- oder NPC-Autorität.

## Zwei-PC-Abnahme

- Zwei Kopien desselben Ausgangssaves je Variante (offizielle Beta, unveränderter Fork, Kandidat). Beide Spieler immer auf derselben Version; ein Save im Dorf und einer in einer vollen Stadt. Je 90 s nach Verbindung, Rollen tauschen, anschließend Host neu laden. Zusätzlich mit einem dritten Spieler prüfen.
- Vorher/Nachher `FRAME frame_ms_worst`, `slow_frames`, `ours_us_p95` und `MP-W144 avatar_soul ... outcome=bound elapsed_ms=...` sammeln. Ziel: keine durch diesen Pfad verursachten zusätzlichen >50-ms-Frames, `ours_us_p95 < 2000`, sichtbare Ausrüstung am richtigen Körper auch nach dem Reload. Einen Save nutzen, der beim Speichern schon einen Partner enthielt; die alte gleichnamige Figur darf nicht die neue Ausrüstung tragen. `elapsed_ms` enthält die Pipe-Wartezeit und ist separat von der Framezeit.
- Separat: [WO-228 Feldbericht](https://github.com/DeepFriedDepp/KingdomCome-Together/blob/main/docs/WO-228-findings.md#4-phase-2--the-rejoin-after-the-hosts-load). Vor dem Host-Reload in einer NPC-Prügelei zuerst am Gast belegen, dass die lokale Kopie tatsächlich als Gegner geführt wird. Upstream: 141 s im Feld; Bench bis 1,7 s ohne negative Kontrolle, die den Gegnerzustand reproduzierte. Ohne diese Vorbedingung ist ein schneller Reload kein Nachweis. Nicht in diesem Patch implementiert.

## Lokaler Nachweis

Drei Integrationsfälle zunächst rot (0 native Aufrufe im alten Avatar-Handler), anschließend 44 gezielte xUnit-Fälle grün: Live/Speicher-ID, neue Körperbindung, laufende doppelte Anfragen und Reconnect trotz wiederverwendeter Entity-ID, plus die gefilterten WO-144/214/197/224-Prüfungen. Kein vollständiger CI-/Windows-Lauf und kein Nachweis im Spiel. Dichter Stadt-Join und Reload bleiben die Freigabekriterien.
