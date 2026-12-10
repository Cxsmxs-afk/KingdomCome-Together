# Privates Launcher-Staging für die H07a-Kontaktmessung

**Ziel:** ein geprüftes ZIP für zwei getrennte Wegwerf-Testinstallationen, Host und Gast. Gameplay-Quelle ist der öffentlich gepinnte Diagnosecommit `1a687a5`, erwarteter Quellbaum `1852eaa00b009ffbde47454b85412c0141a4d9a9` (privater Commit `ab2bbb5d`). Im sauberen Buildcheckout zuerst `git rev-parse HEAD` und `git rev-parse "HEAD^{tree}"` prüfen. Den korrigierten Packer als einziges Buildskript an seinem regulären Ort verwenden. Die bestehende Zwei-PC-Messkarte beschreibt die späteren Beobachtungen.

**Voraussetzung:** Ein frischer, ausschließlich für diesen Lauf bereitgestellter Windows-Publish-Ordner mit dem vollständigen Launcher-Payload einschließlich Laufzeitdateien. Launcher, Client, Server, Protocol-Assembly und native DLL müssen dieselbe ursprüngliche BUILD_ID tragen. Die vier gemeldeten Einzelbuilds (DLL, Agent, Relay, LogPack) allein ergeben diesen Ordner noch nicht. Für den Launcher verwendet tools/Publish-Release.ps1 das FolderProfile von KCDMP_launcher/KCDMP_launcher.csproj. Das Publish-Skript erstellt sein Ausgabeziel neu und ruft für den nativen Build Windows PowerShell auf. Bei fehlendem Launcher, SDK/Windows-Desktop-Toolchain oder blockierter Skriptausführung das Staging an dieser Stelle anhalten. Vorhandene Richtlinien gelten weiter.

**Staging in pwsh**, aus dem Diagnosecheckout, mit dem zum Binärbuild gehörenden unveränderten BUILD_ID-File. Das Beispiel setzt einen ausschließlich aus Buildoutputs gefüllten Ordner und einen neuen ZIP-Namen voraus. In den Payload gehören keine Profile, Einstellungen eines Spielers, Logs oder Saves.

~~~powershell
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path './release/KCDMP').Path
$zip = Join-Path (Split-Path $app) 'H07a-1a687a5-private.zip'
if (Test-Path -LiteralPath $zip) { throw 'Neuen privaten ZIP-Namen wählen' }
$id = (Get-Content -LiteralPath ./BUILD_ID -Raw).Trim()
if ($id -cnotmatch '^1a687a5[0-9a-f]{0,33}-[0-9]{10}$') { throw 'BUILD_ID des Originalbuilds prüfen' }
if (Get-ChildItem $app -Recurse -Force -File -Filter '*.whs') { throw 'Save im Payload' }

pwsh -NoProfile -File ./tools/Build-And-Install-Mod.ps1 -NoInstall
if ($LASTEXITCODE) { throw 'PAK-Bau fehlgeschlagen' }
$mod = Join-Path $app 'mod/kdcmp'
New-Item -ItemType Directory -Force -Path (Join-Path $mod 'Data') | Out-Null
Copy-Item ./kdcmp/mod.manifest $mod -Force
Copy-Item ./kdcmp/Data/kdcmp.pak (Join-Path $mod 'Data') -Force
& ./tools/New-InstallManifest.ps1 -AppDir $app -OutFile (Join-Path $app 'install-manifest.txt') -ModFiles @{
    'mod.manifest' = (Resolve-Path ./kdcmp/mod.manifest).Path
    'Data/kdcmp.pak' = (Resolve-Path ./kdcmp/Data/kdcmp.pak).Path
}
& ./tools/Package-DropIn.ps1 -ReleaseDir $app -OutZip $zip
& ./tools/Verify-DropIn.ps1 -ZipPath $zip -Agent (Join-Path $app 'KcdMpClient.exe') -BuildId $id -ExpectMissingStartSaves
Get-FileHash -LiteralPath $zip -Algorithm SHA256
~~~

Das Manifest wird nach dem letzten PAK-Bau erstellt. Der Verifier prüft beide PAK-Kopien, das Startup-Lua, die Manifest-Hashes und die eingebetteten Build-IDs. Mit -ExpectMissingStartSaves muss jedes .whs im fertigen ZIP zur Ablehnung führen; die Meldung über fehlende H21-Startstände ist bei diesem reinen Codepaket erwartet.

**Übergabe:** Ein ZIP und dessen SHA-256 privat für beide Testplätze vormerken. Am Host- und Gastplatz später vor Verwendung den Hash vergleichen und den Zielpfad jeweils auf den isolierten Testspiegel prüfen. Auch ein vorhandenes loses Startup-Lua im Spiegel muss bytegleich zum PAK-Eintrag sein. Das Staging endet beim geprüften ZIP; Launcherstart, Entpacken in eine Installation, Netzwerk- oder Firewallkonfiguration gehören nicht zu diesem Schritt.
