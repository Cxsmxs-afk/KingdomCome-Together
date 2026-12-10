# Lokaler WO173-Trefferbeleg

Aus dem Checkout mit Python 3 und einem C++17-Compiler ausführen:

    python3 tools/rig/hit-receipt-replay/run.py

Der Replay verwendet Ausschnitte aus dem WO173-Hold-Einstieg, dessen Warteschlangenverarbeitung, dem WO165-Prozessoraufruf und der Ergebnis-Klassifizierung sowie die produktive Prüfung der NPC-Bindung. Die Engine ist ein Double. Die Fixture ergänzt den Testauftrag um seinen bei Annahme erfassten Körperbeleg. Beim Einreihen entsteht keine Quittung. Nur ein bestätigtes Hit-Ergebnis am passenden Ziel kann eine ausstellbare lokale Einmal-ID erzeugen. Der Schreibausgang ist ein Zähler. Die Uhr, Ablaufgrenze und Gegenstellenfähigkeit sind Fixture-Eingaben.

Für die Integration fehlt die durchgängige Übertragung: Der heutige Held-Eintrag speichert die Requestbytes ohne Körperbeleg. Op 28 speichert und liefert 33 Ergebnisbytes; sein Hold-Identifier wird bereits beim Einreihen vergeben. Die beiden IDs dürfen nicht gleichgesetzt werden. Eine spätere verhandelte Version müsste den Beleg auf Main am Originalauftrag erfassen, nach einem tatsächlich passenden Prozessortreffer an genau das direkte oder gepollte Ergebnis hängen und beim Finish einmalig gegen die noch gültige Bindung und Sitzung einlösen. Für eine erfolgreiche alte oder unbelegte Antwort gibt es keine Freigabe durch diesen Prototyp. Die bestehende Lua-Ablehnung bleibt bestehen.
