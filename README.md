# Dc_bot – v0.8 (Workspace-Dashboard)

Ein eigener C#-Discord-Bot für Reaction Roles (.NET 8, Discord.Net).
Die Verwaltung erfolgt über das Web-Dashboard oder Discord-Slash-Befehle; die Hosting-Konsole dient für Start, Stopp, Neustart und Logs.

## Einrichtung

1. Im [Discord Developer Portal](https://discord.com/developers/applications) deine Anwendung öffnen.
2. Unter **Bot → Privileged Gateway Intents** den **Server Members Intent** aktivieren. Presence Intent und Message Content Intent sind nicht nötig.
3. Den Bot per Guild Install mit den Scopes **bot** und **applications.commands** einladen.
4. Rechte: Rollen verwalten, Kanäle ansehen, Nachrichten senden, Nachrichtenverlauf lesen, Reaktionen hinzufügen, Links einbetten (für die Rollenzähler). Für fremde Server-Emojis ggf. externe Emojis verwenden. Administrator ist für den Bot nicht nötig.
5. Die Bot-Rolle in der Rollenliste über die zu vergebenden Kit-Rollen verschieben. Gib ausschließlich ungefährliche, öffentlich wählbare Rollen frei, auch hinsichtlich kanalspezifischer Rechte.
6. Den Token ausschließlich in den Variablen des aktiven Hosters hinterlegen (`DISCORD_TOKEN`), niemals im Repository.

### Neon / PostgreSQL (dauerhafter Speicher)

Die Tabelle `public.reaction_roles` wird mit [database/001_reaction_roles.sql](database/001_reaction_roles.sql) erstellt. Nutze eine direkte Verbindung für das Ausführen der Migration. Discord-IDs werden als Strings gespeichert; eindeutige Constraints verhindern doppelte Zuordnungen.

1. Im Neon-Projekt **Dc-Bot** den Branch **production** und die Datenbank **neondb** auswählen. Das Tabellenschema muss bereits existieren.
2. Unter **Connect** die gepoolte PostgreSQL-Verbindungszeichenfolge kopieren. Der Bot akzeptiert sowohl `postgresql://...` als auch die .NET-Verbindungszeichenfolge. Nutze TLS.
3. In Railway im Bot-Dienst unter **Variables** eine geheime Variable namens `DATABASE_URL` anlegen. Den Wert niemals auf GitHub veröffentlichen oder in den Chat kopieren.
4. Die bisherige JSON-Konfiguration vor einem Redeploy sichern: `/rr-list` ausführen und die Nachrichtenlinks, Emojis und Rollen notieren. Falls möglich, die Datei `reaction-roles.json` aus dem laufenden Container exportieren. Die alte JSON-Datei wird beim Wechsel nicht automatisch importiert; sie muss bei Bedarf vorab in die SQL-Tabelle übernommen werden.
5. Die Neon-Version deployen. Die Logs müssen `PostgreSQL-Verbindung erfolgreich.` und `Datenspeicher: PostgreSQL / Neon` anzeigen.
6. Einrichten mit `/rr-add`; anschließend Neustart und `/rr-list` testen.

Ohne `DATABASE_URL` verwendet der Bot weiterhin lokal JSON. Ist `DATABASE_URL` gesetzt und fehlerhaft, startet er absichtlich nicht, statt stillschweigend einen leeren JSON-Speicher zu verwenden. Die Zuordnungen werden beim Start geladen und bei Änderungen sofort gespeichert. Externe Dashboard-Änderungen werden in dieser Version noch nicht live eingelesen (ein Neustart lädt den aktuellen Stand). Es wird nur eine laufende Bot-Instanz unterstützt.

### Railway (empfohlen)

1. Stoppe den Bot auf anderen Hostern, damit nicht zwei Instanzen denselben Token verwenden.
2. Erstelle auf [Railway](https://railway.com/new) ein Projekt über **Deploy from GitHub repo** und wähle `Freddy-hubgit/Dc_bot` (Branch `main`).
3. Railway soll das Dockerfile im Repository erkennen. Build- und Startbefehl leer lassen. Der Webserver lauscht auf `PORT` (Standard 8080); ein optionaler HTTP-Healthcheck ist `/healthz`.
4. Im Dienst unter **Variables** die Variable `DISCORD_TOKEN` mit dem Discord-Bot-Token anlegen. Nicht an GitHub übertragen.
5. Deployen und in den Logs auf `Online als ...` und die Registrierung der Slash-Befehle achten.
6. In Discord `/ping` testen.

Das Dockerfile nutzt .NET 8 zum Build und die ASP.NET-Core-Runtime zum Start; NuGet wird beim laufenden Bot nicht benötigt. Standardmäßig läuft der Bot ohne Root-Rechte.

**Bei Verwendung des JSON-Speichers:** Ohne Volume sind die Daten im Container nicht dauerhaft. Für die JSON-Zuordnungen ein Railway-Volume auf `/app/data` einbinden, bevor du dauerhaft Reaction Roles konfigurierst. Falls Railway dem Container den Schreibzugriff auf das Volume verweigert, unterstützt Railway laut eigener Dokumentation `RAILWAY_RUN_UID=0` als Umgebungsvariable; damit läuft der Prozess allerdings mit Root-Rechten im Container. Prüfe danach, dass die Zuordnungen einen Neustart überstehen. Bei gesetzter DATABASE_URL speichert der Bot stattdessen in PostgreSQL.

Der kostenlose Tarif deckt nur eine begrenzte Menge an Ressourcen ab. Kontrolliere den Verbrauch im Usage-Bereich. Wenn das Guthaben aufgebraucht ist, kann der Bot bis zum nächsten Abrechnungszeitraum stoppen.

## Web-Dashboard einrichten

Bot und Webserver laufen im selben Railway-Dienst. Es ist kein zusätzlicher Hosting-Dienst oder eine weitere Datenbank nötig. Die bisherige Bot-Konfiguration bleibt bestehen.

1. In Railway den Dienst `Dc_bot` öffnen, unter **Settings → Networking → Public Networking** auf **Generate Domain** klicken. Zielport: `8080`, falls keine andere `PORT`-Variable gesetzt ist.
2. Die HTTPS-Adresse des Dienstes kopieren, z. B. `https://dein-bot.up.railway.app` (nicht die GitHub-URL).
3. Im [Discord Developer Portal](https://discord.com/developers/applications) die bestehende Bot-Anwendung öffnen. Unter **OAuth2 → Redirects** die exakte Adresse `https://dein-bot.up.railway.app/auth/callback` mit deiner eigenen Domain hinzufügen und speichern.
4. Im Railway-Dienst unter **Variables** ergänzen:

   | Variable | Wert |
   |---|---|
   | `PORT` | `8080` (falls Railway einen anderen Port vorgibt, diesen verwenden) |
   | `DASHBOARD_URL` | HTTPS-Adresse ohne Pfad |
   | `DISCORD_CLIENT_ID` | Application ID / Client ID der Bot-Anwendung |
   | `DISCORD_CLIENT_SECRET` | Client Secret aus Discord OAuth2 – geheim! |

   Der Client Secret ist nicht der Bot-Token. `DISCORD_TOKEN` und `DATABASE_URL` bleiben unverändert. Zugangsdaten ausschließlich in Railway hinterlegen, nie in GitHub oder im Chat.

5. Deployment starten, Domain öffnen und **Mit Discord anmelden** auswählen. Ausschließlich Administratoren der verbundenen Discord-Server sehen ihre Server und dürfen Änderungen durchführen.

Die Serverübersicht unterscheidet die Gesamtmitglieder in normale Nutzerkonten und von Discord als Bot gekennzeichnete Konten. Bei unvollständiger Mitgliederliste werden die Teilzahlen zunächst als unbekannt angezeigt; nach dem Laden kannst du die Anzeige aktualisieren. Die Rollenzähler selbst zählen weiterhin alle Rolleninhaber. Im Dashboard kannst du Button- und Reaction-Rollennachrichten mit bis zu 20 verschiedenen Rolle-Emoji-Paaren auf einmal erstellen, Text bearbeiten, Zuordnungen hinzufügen oder entfernen und die Zähler abfragen. Sprach- und Stage-Kanäle werden in der Kanalauswahl ausgeblendet. Die Nachrichtenliste befindet sich links auf der gepunkteten Arbeitsfläche neben dem Editor (auf kleinen Bildschirmen darüber) und lässt sich nach Kanal, Rolle oder Modus durchsuchen. Das Discord-Profilbild wird bei der Anmeldung geladen; falls das Bild nicht verfügbar ist, erscheint der Anfangsbuchstabe. Die Animationen respektieren die Einstellung für reduzierte Bewegung. CSS und JavaScript erhalten automatisch inhaltsbasierte Versions-URLs; das Dashboard setzt Cache-Control auf no-store, damit nach Deployments keine alten Frontend-Dateien mit neuem HTML vermischt werden. Beim Erstellen zeigt eine Live-Vorschau Nachrichtentext und Auswahlmöglichkeiten ohne erfundene Rollenzähler. Wenn einzelne Zuordnungen beim Erstellen fehlschlagen, bleiben die erfolgreich gespeicherten Zuordnungen bestehen und die fehlenden werden in der Nachrichtenansicht angezeigt. Die Steuerung nutzt direkt die Bot-Funktionen; es sind keine externen Neon-Schreibzugriffe oder Neustarts für Rollenänderungen nötig. Eine entfernte Zuordnung entfernt nicht die bereits vergebenen Rollen. Bestehende Nachrichten werden nicht automatisch gelöscht. Die Discord-Zähler werden weiterhin automatisch aktualisiert; im Dashboard lädt **Aktualisieren** die aktuellen Werte.

Die Discord-Anmeldung nutzt OAuth2 mit `identify`, einem kurzlebigen State und sicheren HttpOnly-Sitzungscookies. OAuth- und Bot-Tokens werden niemals an die Browser-Oberfläche übergeben. Adminrechte werden für jede API-Anfrage erneut bei Discord geprüft; Änderungen sind zusätzlich gegen CSRF geschützt. Nach einem Neustart ist eine erneute Anmeldung erforderlich. Ohne gültige OAuth-Konfiguration erscheint nur die Einrichtungsansicht, und die Anmelde-/Adminfunktionen bleiben deaktiviert.

### FadeHost (Alternative)

| Einstellung | Wert |
|---|---|
| Repository | `https://github.com/Freddy-hubgit/Dc_bot.git` |
| Branch | `main` |
| Language | C# / .NET |
| Build command | `dotnet build DiscordBot.csproj -c Release` |
| Start command | `dotnet bin/Release/net8.0/DiscordBot.dll` |

Optional: Setze `BOT_DATA_DIR` auf ein persistentes, beschreibbares Verzeichnis, falls FadeHost einen persistenten Speicher bereitstellt. Ohne Variable verwendet der Bot `data/` im Arbeitsverzeichnis. Die Datei `reaction-roles.json` enthält nur Zuordnungen und wird bei jeder Änderung geschrieben. Bei einem Deployment, das den Arbeitsordner löscht, können sie verlorengehen; deshalb vorher die Persistenz mit einem Neustart testen und ggf. sichern.

### Lokal

Voraussetzung: .NET 8 SDK. In PowerShell:

    $env:DISCORD_TOKEN = "<dein Token>" # Nur lokal setzen, nie ins Repository übernehmen.
    dotnet build -c Release
    dotnet run --project DiscordBot.csproj

## Befehle

Alle `rr-*`- und `br-*`-Befehle dürfen nur Serveradministratoren in Textkanälen verwenden.

| Befehl | Funktion |
|---|---|
| `/ping` | Verfügbarkeit prüfen |
| `/rr-create text:<Text>` | Eine eigene Rollennachricht erstellen und deren ID erhalten |
| `/rr-add nachrichten-id:<ID> emoji:<Emoji> rolle:<Rolle>` | Emoji hinzufügen und mit Rolle verknüpfen |
| `/rr-list seite:<optional>` | Alle Zuordnungen anzeigen |
| `/rr-refresh` | Automatische Rollenzähler neu berechnen |
| `/rr-remove nachrichten-id:<ID> emoji:<Emoji>` | Die Zuordnung deaktivieren |

Beispiel: `/rr-create text:Wähle deine Kits!` in den Rollenkanal eingeben, die ausgegebene ID kopieren, dann `/rr-add` mit der ID, ⚔️ und der Sword-Rolle ausführen. Für weitere Rollen wiederholen. Die Befehle `rr-add` und `rr-remove` werden im Kanal der Rollennachricht ausgeführt.

## Button Roles

- `/br-create text:<Text>`: neue Nachricht erstellen.
- `/br-add nachrichten-id:<ID> emoji:<Emoji> rolle:<Rolle>`: öffentlichen Button mit Live-Zähler hinzufügen.
- `/br-remove nachrichten-id:<ID> emoji:<Emoji>`: Zuordnung entfernen.
- `/rr-list` listet beide Modi; `/rr-refresh` aktualisiert beide.

Button-Nachrichten zeigen die tatsächlichen Rolleninhaber direkt im Button (einschließlich Bots). Ein Klick schaltet die aktuelle Rolle um. "Meine Rollen verwalten" öffnet eine nur für den anklickenden Nutzer sichtbare Übersicht. Grün mit ✓ bedeutet ausgewählt; grau mit ○ bedeutet nicht ausgewählt. Ein Klick in der privaten Übersicht aktualisiert diese sofort, und der öffentliche Zähler folgt nach wenigen Sekunden. Die private Übersicht ist eine Momentaufnahme: bei Änderungen durch andere Wege erneut öffnen.

Je Nachricht sind bis zu 20 Button-Rollen zulässig. Klassische Reaction Roles bleiben unverändert nutzbar. Nutze eine neue Nachricht ohne vorhandene Reaktionen für Buttons; eine Rolle darf weiterhin nur einmal je Server zugeordnet werden. Um eine klassische Rolle umzuziehen, entferne ihre alte Zuordnung mit `/rr-remove` (bestehende Rollen bleiben erhalten) und füge sie mit `/br-add` auf einer neuen Nachricht hinzu. Die alten Reaktionen verändern diese Rolle nun nicht mehr.

Die Modi werden dauerhaft in der vorhandenen Datenbank gespeichert; eine zusätzliche Migration oder Hosting-Variable ist nicht erforderlich.

## Automatische Rollenzähler

Auf jeder eingerichteten klassischen Reaction-Role-Nachricht ergänzt der Bot ein Embed mit den tatsächlichen Rolleninhabern. Der ursprüngliche Text und die Reaction Roles bleiben erhalten. Die Zahlen zählen alle Mitglieder mit der entsprechenden Rolle (einschließlich Bots), unabhängig von Emoji-Reaktionen, Discord-Onboarding oder manueller Vergabe. Die nativen Discord-Reaktionszähler bleiben unverändert.

Der Bot lädt bei Bedarf alle Servermitglieder über den Server Members Intent. Änderungen lösen eine nach wenigen Sekunden gebündelte Aktualisierung aus. Beim Start wird die Liste neu berechnet. Ist die Mitgliederliste unvollständig, zeigt der Bot zunächst einen Hinweis statt einer falschen Zahl. Es werden keine Benutzerlisten in Neon gespeichert. Bei fehlenden Embed-Rechten oder Problemen können Administratoren nach der Korrektur `/rr-refresh` ausführen.

## Grenzen dieser Version

- Neue Reaktionen auf eigenen Bot-Nachrichten vergeben Rollen, das Entfernen der Reaktion entfernt sie.
- Jede Zielrolle ist pro Server einmal zuordenbar; mehrere Nachrichten mit unterschiedlichen Rollen sind möglich.
- Benutzerdefinierte und Unicode-Emojis werden unterstützt. Bei benutzerdefinierten Emojis kann auch das Format `<:name:id>` / `<a:name:id>` genutzt werden.
- `/rr-remove` ändert die Zuordnung, nicht bereits vergebene Rollen oder bestehende Reaktionen.
- Offline verpasste Reaktionen, bereits bestehende Reaktionen und das massenhafte Löschen von Reaktionen werden nicht automatisch nachträglich als Rollenvergabe synchronisiert. Die Rollenzähler dagegen werden beim Start anhand der tatsächlichen Rolleninhaber neu berechnet.
- Normale Discord-Reaktionszähler sind keine Rollenzähler und können nicht entsprechend verändert werden.
- Carl-bot und den eigenen Bot nicht gleichzeitig dieselben Rollen verwalten lassen. Zum Testen zuerst eine separate Nachricht und unkritische Testrolle nutzen.

## Weiterentwicklung

- Eigenes Web-Dashboard mit Discord-OAuth2-Anmeldung, serverseitiger Berechtigungsprüfung und einer Schnittstelle zum Bot. Der Bot-Token darf niemals im Browser ankommen.
- Die Zuordnungen sind in `ReactionRoleStore.cs`, die Rollengeschäftslogik in `ReactionRoleService.cs`, die Discord-Verwaltung in `DiscordCommands.cs` die Rollenzähler in `RoleCounterService.cs` und der Start in `Program.cs` gekapselt.
