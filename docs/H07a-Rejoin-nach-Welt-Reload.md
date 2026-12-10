# H07a · Koop-Wiederbeitritt nach erneutem Laden

**Ergebnis: Ein Welt-Reload reicht nicht.** Der Host verweigert den Wiederbeitritt weiterhin vor dem Weltangebot mit `previous-save-unresolved`.

## Spieltest am 10.12.2026 (Europe/Berlin)

Isolierter Windows-Host in KCD2 Modding Tools, lokales Relay, Wegwerfprofil, Testbot ohne Spielinstanz. Entwicklungsbuild: Host-Agent und Lua aus [`be362e65`](https://github.com/Cxsmxs-afk/KingdomCome-Together/commit/be362e65b5176bac7a330da560c3c2a8f9baeac0), native Basis `f26adc17`; Lua im PAK und lose identisch. Kein Testmarker für den Transfer. Spiel, Agent und Relay liefen über beide Ladevorgänge unverändert weiter.

| Prüfung | Beobachtung |
|---|---|
| Host wieder spielbereit | Agent Z. 625, 11:54:58.143: Generation 1, Welt 2, `Play`, `link_hold=0`. |
| Unmarkierter Transfer und Abbruch | Agent Z. 1523, 11:55:08.608: Angebot/Save-Sequenz 1, verifiziert. Bot bestätigte den vollständigen Empfang und brach vor `Done` und `Ready` ab (`done=0 ready=0`). Agent Z. 1533–1536: Abbruch erkannt, Engine-Hold aufgehoben. |
| Sofortiger Wiederbeitritt | Agent Z. 1547, 11:55:08.802: `previous-save-unresolved`, kein Angebot. |
| Reload und neuer Bot-Prozess | Agent Z. 2105, 11:55:25.342: Generation 2, Welt 3, `Play`, `link_hold=0`. Z. 2141, 11:55:25.701: neuer Join ebenfalls vor dem Angebot mit `previous-save-unresolved` verweigert. |

Code am getesteten Stand: `dotnet/KcdMp.Client/GameBridge.Wo123.cs:480–486,876–892` hält und prüft die offenen Speicheraufträge; `GameBridge.Wo178.cs:267–287` registriert den Auftragsbeobachter für einen markierten Transfer. Der geprüfte Dateitransfer beweist nicht, dass die Engine dem konkreten unmarkierten Speicherauftrag seinen Abschluss zugeordnet hat.

Der Diagnoselauf und der Abbau endeten mit Exitcode 0. Die normalen Spielstände waren vor und nach dem Test bytegleich laut Prüfsummen; beide Testspiegel bestanden die Integritätsprüfung. Keine Änderung am Produktcode. Ein vollständiger Neustart wurde in dieser Reihe nicht geprüft. Das ist kein Zwei-PC-Nachweis: Der Bot lädt die Welt nicht. Die Sperre bleibt bestehen; ein Fix braucht eine eindeutige Abschluss- oder Ablehnungsquittung für den betreffenden Speicherauftrag.
