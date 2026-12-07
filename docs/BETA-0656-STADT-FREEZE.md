# WO-151: Straftatauflösung ohne Meldungsstoß

**Status:** lokaler Quellkandidat auf Kombistand `0ac18df`. Keine Windows-Freigabe, keine eigene Messung im Spiel.

## Beleg und Änderung

[Upstream PR #13 von paulwetzi, Commit fb43c7b4](https://github.com/DeepFriedDepp/KingdomCome-Together/pull/13) dokumentiert zwei Stillstände in Kopien eines Stadt-Spielstands auf der Dezember-Beta: 820 bzw. 977 NPCs im 300-m-Radius. Der Fork hatte denselben synchronen Lua-Pfad: `GameBridge.Wo151.cs` ruft beim geklärten Partnerfall `KCD2MP_W151Forget(300, ...)` auf, `KCD2MP_W139Cleared` auf der Gastseite mit 150 m. Ein Test durch den echten Lua-Pfad mit nachgebildeter Engine sah 980 Nachrichten vor der Rückgabe. Die Dauer und das Engine-Verhalten unseres Forks sind nicht gemessen.

Der Fork behält die Engine-Meldung und den Radius. Anstelle des Vollversands prüft eine Timer-Kette pro Schritt höchstens acht Kandidaten. Ein zweiter Auftrag in derselben Runde teilt sich das Limit. Die Schicht ändert kein Drahtformat, keine Netzwerkfrequenz und nicht die Host-Autorität. Der Radius-Scan selbst bleibt ein einzelner Engine-Aufruf und muss im Stadt-Test separat beurteilt werden. Wir übernehmen nicht den Upstream-Sofortstoß mit bis zu 120 NPCs. Da der Spiel-Thread die Zeit zwischen Timer-Aufrufen bestimmt, sind 16 ms ein Mindestabstand, keine Zusage über Abschlusszeit.

Körper werden vor dem Senden anhand derselben aktiven Entity-Tabelle geprüft. Pausierte Zivilisten bleiben pausiert; der bekannte Sonderpfad für Wachen wird beibehalten, mit einem an Körper und Pausenmarkierung gebundenen Rücktimer. Rollenwechsel, Laden und neu erfasste Straftaten brechen ausstehende Löschungen ab, damit ein alter Auftrag kein neueres Delikt löscht. Wird eine alte Auflösung durch ein neues Delikt unterbrochen, erfolgt kein automatischer Neuversuch, weil die Engine-Meldung nicht nach alter und neuer Straftat trennt. Der nächste echte Abschluss räumt dann auf. Ein begrenzter Rückstau von acht Aufträgen wird explizit protokolliert.

## Spieltest (auf denselben Kopien)

1. Offizielle Beta oder Draft #79 und Kandidat getrennt starten; beide PCs jeweils auf demselben Build. Mit Sicherungskopien und Standardprofil arbeiten.
2. In einem Dorf und in voller Stadt je einmal eine geteilte Straftat durch die normale Wachen-Interaktion erledigen. Rollen wechseln. Auf beiden Bildschirmen auf Rückkehr der Kontrolle, Fahndungsanzeige und Wachenverhalten achten; danach mit drei Spielern wiederholen.
3. Kandidat: `WO151-CRIME forget ... examined=... batch=8` mit `FRAME frame_ms_worst`, `slow_frames` und `ours_us_p95` zeitlich abgleichen; optional separater Diagnose-Lauf mit `mp_main_cost on`. Kein eingefrorenes Fenster und kein neuer diesem Pfad zurechenbarer Frame über 50 ms; Budget am Spiel messen. Ist der Radius-Aufruf selbst teuer, muss der als separater Schritt optimiert werden.
4. Zweiter Lauf: direkt neu laden oder erneut eine Straftat begehen. Erwartet `forget cancelled why=load` bzw. `why=new-crime`, keine Aktionen gegen Figuren aus der alten Welt. Wenn der Gastgeber den Abschluss auslöst, dasselbe auf der Gastseite bestätigen.

## Lokaler Nachweis

- Rot: 160 bestanden, vier neue Prüfungen fehlgeschlagen (980 Meldungen im ersten Aufruf; keine verteilte Verarbeitung, kein Austritts- oder ID-Reuse-Schutz).
- Grün: WO-151 168/168 einschließlich 980 eindeutiger Zustellungen, maximal acht pro Schritt, gedrosselter Überlappung und Abbruch bei Austritt, Reload oder neuem Delikt. Weitere Lua-/Strukturprüfungen: WO-139 132, WO-154 249, WO-175 29, Lua-Locals 6. Zusammen 584 bestanden. Skills-Gate grün.
- Kein neuer vollständiger Client-/Relay-/Windows-Lauf. Spielverhalten, Framezeit und Windows-Drop-in stehen aus.
