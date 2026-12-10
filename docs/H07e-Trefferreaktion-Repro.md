# H07e · Ziel der verzögerten Trefferreaktion

Im Repo-Stamm ausführen: `texlua tools/wo121/repro_cosmetic_target.lua` (alternativ Lua 5.3+). Der Aufruf benötigt nur den Checkout und einen Lua-Interpreter. Er liest den interpolierten Produktionsausdruck aus `GameBridge.Wo121.cs:932` und setzt feste Testwerte ein. Die lokale Engine-Auskunft und der Versand sind Doubles.

**Erwartung auf Basis 45275c21:** Der gültige Körper (EID 17) erhält genau einen Aufruf. Ein gleichnamiger Ersatz (18), ein neuer Körper nach Weltwechsel (wieder 17) und eine neue Lease am selben Körper (17) erhalten ebenfalls je einen. In diesen drei Fällen sind null zulässig. Exit 1 mit allen vier Ergebniszeilen reproduziert den Defekt. Fehlt die Positivkontrolle oder hat sich die ausgewertete Quellstelle geändert, den Lauf als inkompatibel prüfen.

**Messgrenze:** Die Fixture setzt den Zielzustand unmittelbar vor dem Lua-Aufruf. Welt und Lease sind lokale Kontrollwerte der Fixture. Der aktuelle Produktionsausdruck fragt beide nicht ab. Die Messung zählt Nachrichten am kosmetischen Schreibpunkt. Agent-Dispatch, Engine-Animation, Schaden und hostbestätigter Tod benötigen eigene Nachweise.

**Nächste Prüfung:** Für einen einzelnen regulären Treffer die lokal akzeptierte Körperbindung samt Lade- und Leasegeneration erfassen. Am bereits aufgelösten Empfänger unmittelbar vor dem Senden denselben Vorgang zuordnen. Ohne belastbare Zuordnung bleibt H07e offen. Abnahmematrix für einen späteren Fix: 1 / 0 / 0 / 0.
