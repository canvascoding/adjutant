# Persönlicher ChatGPT-Zugang und lokales Sicherheitsaudit

Stand 18. Dezember 2026 · Phase 4a bis 4d · synthetische Konten

**Für Staging vorbereitet. Die Standardkonfiguration bleibt privat.** Das neue HTTP-Profil wird ausdrücklich eingeschaltet. Ein fehlender Schalter lässt die bisherigen Funktionen einschließlich API-Schlüsseln, Ersteinrichtung und Schreibwerkzeugen aktiv. Der stdio-Server bleibt unverändert. Kein paralleler Zugriff per stdio auf dieselben Daten. Vor dem Öffnen einer Route die wirksame Konfiguration und den HTTP-Zugriff prüfen.

## Staging ohne Google

ChatGPT verwendet OAuth mit diesem Server. Für die Anmeldung wird ein eigener Zugangscode verwendet. Das spätere IMAP- und SMTP-Passwort bleibt davon unabhängig. Die anfängliche Testdatenquelle ist eine lokale JSON-Demo mit einer Testmail und leerem Kalender. Die Adresse `owner@staging.invalid` bezeichnet intern den Besitzer. Sie empfängt keine Nachrichten.

Im Staging-Profil die drei Google-Variablen aus dem folgenden Beispiel weglassen. Genau eine interne Adresse als `AllowedEmails__0` konfigurieren und `ADJUTANT_PublicProfile__LocalCodeSha256` als Runtime-Secret setzen. Erforderlich ist der SHA-256-Hexdigest über den ASCII-Text eines zufälligen 64-stelligen Hexcodes in Kleinbuchstaben ohne Zeilenumbruch. Den Code mit einem kryptografischen Zufallsgenerator aus 32 Bytes erzeugen. Keine selbst ausgedachten Passwörter verwenden. Der Code gehört ausschließlich in die Anmeldemaske am eigenen HTTPS-Host. Er wird weder als MCP-Schlüssel noch als Admin-Token akzeptiert. Die öffentliche Anmeldesitzung läuft nach zehn Minuten ab. Zur Sperrung den Digest durch den eines frisch generierten Codes ersetzen und den Container neu bereitstellen. Alte lokale Sitzungen und OAuth-Tokens passen dann nicht mehr zur Kennung.

## Alternative mit Google

Eine Instanz mit eigenem leerem Volume unter `/app/data`, internem Port 8080 und ohne Host-Port. Beispielwerte mit spitzen Klammern ersetzen. Geheimnisse ausschließlich in der geschützten Laufzeitkonfiguration hinterlegen.

```text
ASPNETCORE_ENVIRONMENT=Production
ADJUTANT_CONFIG=/app/data
ADJUTANT_PublicProfile__Enabled=true
ADJUTANT_PublicProfile__Proxy=<feste Socket-IP des öffentlichen Traefik-Proxys>
ADJUTANT_PublicProfile__AllowAttachmentExport=false
ADJUTANT_Adjutant__ExternalBaseUrl=https://mail-mcp-staging.coolify.canvas.holdings
ADJUTANT_Adjutant__Mcp__RequireApiKey=true
ADJUTANT_Adjutant__Mcp__EnableOAuth=true
ADJUTANT_AdminAuth__AllowTokenLogin=false
ADJUTANT_AdminAuth__AllowedEmails__0=<eine vollständige Adresse>
ADJUTANT_AdminAuth__Providers__google__Authority=https://accounts.google.com
ADJUTANT_AdminAuth__Providers__google__ClientId=<OIDC-Webclient>
ADJUTANT_AdminAuth__Providers__google__ClientSecret=<Runtime-Secret>
```

- In dieser Alternative ist Google der einzige Anmeldeanbieter. MFA beim Anbieter aktivieren. Exakte Rücksprungadresse des Webclients ist die externe Basis-URL plus `/admin/auth/signin/google`. Die Anmeldung verlangt eine verifizierte E-Mail und eine Benutzerkennung. Änderungen an Anmeldekonfiguration, Origin und Profil erfordern einen Neustart. Die Sperrung eines Benutzers wird bei der Tokenprüfung berücksichtigt.
- Die optionale Variable `ADJUTANT_PublicProfile__AdminProxy` bezeichnet eine **andere, feste** Socket-IP eines nur privat erreichbaren Gateways, etwa über Tailscale. Ohne diese Variable bleibt die Verwaltung gesperrt. Im Google-Modus gelten derselbe Hostname und HTTPS auf beiden Wegen. Die private Konsole verlangt weiterhin eine Anmeldung. Keine IP aus dem öffentlichen Pool als privaten Peer eintragen. Das Netz isolieren und Adresswiederverwendung verhindern. Ein zweiter Router im selben Traefik-Prozess reicht nicht.
- Für die lokale Anmeldung zusätzlich zu einem separaten AdminProxy die Variable `ADJUTANT_PublicProfile__AdminOrigin` setzen, z. B. `https://host.example.ts.net:8443`. Tailscale Serve per HTTPS auf einen ausschließlich an Loopback veröffentlichten Docker-Port leiten. Kein Funnel. Als AdminProxy den tatsächlich am Container sichtbaren Gateway-Peer eintragen. Der private Zugang prüft auch den Tailscale-Clientbereich und die Browser-Origin. Der persönliche Code eröffnet hier eine separate 30-Minuten-Sitzung für die eigenen Konten. Der öffentliche Host blockiert die Konsole weiterhin.
- Bei der ersten Einrichtung im persistenten `appsettings.json` unter `Adjutant.Providers` einen aktiven IMAP-Eintrag mit passenden `AllowedHosts` anlegen. `["*"]` erlaubt freie Hostwahl unter den Netzwerkschutzregeln. Auch Demokonten unter `Adjutant.Accounts` ablegen. Keine Kontoindizes über Umgebungsvariablen überschreiben. Nach dem Hinzufügen in ChatGPT erneut verbinden und die gewünschten Konten freigeben.
- Beide Gateways müssen eingehende Weiterleitungsheader bereinigen und den letzten Hop korrekt setzen. Automatische ASP.NET-Weiterleitung ausgeschaltet lassen. Der Server akzeptiert genau einen Hop. Nur lokale Healthchecks direkt zum Container. Außerhalb des Profils gelten nun die Standardvertrauensregeln von ASP.NET für Proxies.
- [Traefik-Testkonfiguration](../tests/local/edge.yml) als Referenz für Limits und abgeschaltete Router-Accesslogs verwenden. Keine Zugangsdaten, Querys, Einmallinks, Referer oder Request-Bodies an Protokollierung und Monitoring übertragen. Auch Redirects, Fehler und nicht zugeordnete Anfragen am echten Gateway prüfen. HTTP vor der App abfangen. Öffentliche und private Router separat kontrollieren.
- Die Anwendung begrenzt Requests auf 1 MiB, 32 parallele Anfragen, 1.200 Anfragen pro Minute insgesamt und 300 pro IP. Davon höchstens 240 MCP-Aufrufe, 60 OAuth-Anfragen und zehn Anmeldeanfragen je IP und Minute. Die Legacy-Uploadroute hat zusätzlich eine Größenprüfung vor dem Kopieren. Der temporäre Dateispeicher nimmt höchstens 1.024 Einträge auf.

## OAuth und Berechtigungen

Als MCP-URL in ChatGPT die HTTPS-Basis mit abschließendem `/` eintragen. Discovery unter `/.well-known/oauth-protected-resource` und `/.well-known/oauth-authorization-server`. Scope `adjutant`, Authorization Code mit S256 und Resource der Instanz. Der Server unterstützt den öffentlichen Client mit `none`. Die [OpenAI-Dokumentation](https://developers.openai.com/plugins/build/auth) und das am Prüftag abgerufene [Clientdokument](https://chatgpt.com/oauth/client.json) führen diese Methode neben `private_key_jwt` auf. Die exakte Redirect-URI lautet `https://chatgpt.com/connector_platform_oauth_redirect`. Andere Client-IDs, verbindungsspezifische URLs und dynamische Registrierung sind im Profil gesperrt. Bei Änderungen der OpenAI-URLs zuerst erneut prüfen.

Ein öffentlicher OAuth-Client beweist seine Identität nicht durch eine Signatur. Der Schutz beruht auf exaktem Redirect, PKCE, Anmeldung, Zustimmung und Tokenprüfung. Wer ein gültiges Bearer-Token besitzt, kann es bis zum Ablauf oder Widerruf benutzen. In der privaten Konsole die **gesamte Verbindung trennen**, um alle zugehörigen Freigaben, Tokens und ausstehenden Dateilinks zu sperren. Der Widerruf eines einzelnen Tokens ist davon getrennt.

- Ausschließlich eigene, einzeln ausgewählte Konten. Keine alten gemeinsamen Konten und keine pauschale Zustimmung für später angelegte Konten. Konto-IDs nie für andere Postfächer wiederverwenden.
- Sieben Werkzeuge für Kontoübersicht, Mailabruf, Suche und Kalenderlesen. In der Standardeinstellung registriert der Server keine Schreib-, Versand-, Kontakt-, Abmelde- oder Uploadwerkzeuge. Dadurch bleiben diese auch bei direkten Aufrufen unerreichbar. Entwürfe und Versandfreigaben werden weiterhin im isolierten bisherigen Profil getestet.
- Diese sieben Werkzeuge beschreiben die Felder unter `outputSchema` und liefern das Ergebnis als Objekt unter `structuredContent`. Im öffentlichen Profil enthält `content[0].text` nur eine kurze Zusammenfassung. Clients, die diesen Text bisher als JSON geparst haben, müssen stattdessen `structuredContent` lesen. Bei `isError` den Fehler behandeln und bei `warnings` von möglicherweise unvollständigen Ergebnissen ausgehen. Nach dem Update in ChatGPT die Werkzeuge der vorhandenen Verbindung aktualisieren. Die Formate für stdio, das reguläre HTTP-Profil und Anhangexport bleiben unverändert.
- Bei reiner Lesefreigabe und aktiviertem Anhangexport kommen `get_email_attachment` und `export_attachment` hinzu. Ein Profilwechsel erfordert eine passende neue Zustimmung. Der Abruf kann Inhalte direkt im Toolresultat zurückgeben. Ein ausgegebener Link ist bis zu fünf Minuten selbst eine Zugangsberechtigung. Der erste Abruf verbraucht ihn. Eine ausdrückliche Anforderung pro Datei ist eine Anweisung an den Agenten. Es gibt keinen zusätzlichen serverseitigen Bestätigungsdialog pro Export. Für sensible Postfächer deaktiviert lassen.
- E-Mail- und Kalenderinhalte bleiben unzuverlässige Eingaben. Auch ein lesender Agent kann Informationen in eine Unterhaltung oder an andere angebundene Werkzeuge übertragen. Konten und weitere Apps entsprechend begrenzen.

## Schreibrechte in ChatGPT

Im öffentlichen Profil ist `ADJUTANT_PublicProfile__ReviewedWrites` standardmäßig aus. Zum Aktivieren sind die lokale Anmeldung und die private Tailscale-Konsole mit eigenem AdminProxy und AdminOrigin erforderlich. Bestehende Lesefreigaben bleiben beim Einschalten unverändert. In ChatGPT die App neu verbinden, die gewünschten Konten auswählen und eine Berechtigungsstufe wählen. „Nur lesen“ ist vorausgewählt. Beim Abschalten werden erweiterte Tokens abgewiesen.

- Für IMAP ein Konto mit Absender und `emailDraft` auswählen. Entwürfe, Antworten und Weiterleitungen werden sofort im Postfach gespeichert. Auch bestehende Entwürfe können geändert werden. Nach jeder Änderung die neue Entwurfs-ID verwenden.
- Die zusätzliche Zustimmung erlaubt auch Dateiimport und Anhangexport unabhängig vom Export-Schalter für Leser. Einmalige Downloadlinks wie Zugangsdaten behandeln.
### Direkt über ChatGPT

Mit `ADJUTANT_PublicProfile__ReviewedWrites=true` und zusätzlich `ADJUTANT_PublicProfile__NativeWrites=true` erscheint die dritte Auswahl „Direkt über ChatGPT senden und Termine anlegen oder ändern“. Nur eine neue ausdrückliche OAuth-Zustimmung erteilt den direkten Zugriff. Alte Lese- und Einzelfreigaben behalten ihre Grenzen, auch nach Token-Erneuerung. Beim Abschalten von NativeWrites werden direkte Tokens abgewiesen.

- `send_email` und `send_draft` versenden sofort mit dem explizit gewählten IMAP-Konto und dessen festem Absender. Voraussetzung ist `emailSend`. Für Antworten und Weiterleitungen zuerst `create_response_draft` verwenden.
- `create_event` und `update_event` schreiben sofort mit den jeweiligen CalDAV-Rechten und Versionsprüfungen. Der Anbieter kann Teilnehmer benachrichtigen. Löschwerkzeuge bleiben gesperrt.
- Der Server akzeptiert gültige direkte OAuth-Aufrufe ohne weitere Bestätigung. Er kann keinen vorherigen Klick in ChatGPT nachweisen. Wer für jede Änderung eine Rückfrage möchte, kann in ChatGPT „Allow read-only tools“ wählen, sofern verfügbar. Für eine serverseitige Prüfung den Tailscale-Modus verwenden.
- Nach dem erneuten Verbinden die Werkzeugliste in ChatGPT aktualisieren und einen neuen Chat öffnen. Im direkten Modus enthält `tools/list` 17 Werkzeuge einschließlich `send_email`, ohne `apply_calendar_change`. Zur Kontrolle nur die Liste und `list_accounts` abrufen. Eine Rechteanzeige allein bestätigt keine erfolgreiche Übernahme der Werkzeuge durch den Client.

### Einzelfreigabe über Tailscale

- Für den Versand ist zusätzlich zum passenden Absender `emailSend` erforderlich. `send_draft` liefert zunächst einen privaten Link. Über Tailscale anmelden, Empfänger, Text und Anhangsdaten prüfen und einmalig freigeben. Erst ein erneuter Aufruf mit denselben IDs versendet den unveränderten Entwurf.
- Für CalDAV im jeweiligen Konto Lesen und Schreiben erlauben. `create_event` und `update_event` liefern einen Vorschlag. Vorher und nachher vergleichen, auch die Teilnehmer prüfen. Der Anbieter kann Einladungen verschicken. Nach privater Zustimmung mit `apply_calendar_change` und derselben Review-ID speichern. Änderungen erfordern einen starken ETag. Einzelne Serienvorkommen werden nicht bearbeitet.
- Freigaben gelten höchstens fünf Minuten ab Anforderung, nur für die anfordernde Verbindung und nur einmal. Sie liegen im Arbeitsspeicher einer Instanz. Bei unklarem Ergebnis vor einem neuen Versuch den tatsächlichen Stand prüfen. Keine Löschwerkzeuge und kein direkter Versand.

## Lokale Abnahme

```sh
tests/local/run.sh
tests/local/public.sh
```

Der erste Aufruf führt die Linux-Suite und das abgeschottete Mail-Labor aus. Der zusätzliche OAuth-Test nutzt dessen synthetisches GreenMail-Postfach, ein lokal signiertes OIDC-ID-Token, das nachgebildete ChatGPT-Dokument, echte OpenIddict-Tokens und die gerenderten HTML-Formulare. Der zweite Aufruf startet ein eigenes internes Netz mit TLS, Traefik 3.8, dem Produktionscontainer und einem separaten privaten Peer. Keine Host-Ports. Bei Subnetzkollisionen jeweils ein freies /28 über `LAB_SUBNET` beziehungsweise `EDGE_SUBNET` wählen.

| Prüfung | Lokales Ergebnis |
|---|---|
| Anonymer MCP-Aufruf, gültiger statischer Schlüssel | 401, Zugriff verweigert |
| Fremder Origin mit gültigem OAuth-Token, direkter Fremdcontainer, falscher Host oder unverschlüsselte Herkunft | 403 |
| Öffentliche Admin-API, Verwaltung, Review, DCR und Blazor-Hub | 404 |
| Privates Gateway ohne Anmeldung | Konsole und Review 302, Admin-API 401 |
| Übergröße und wechselnde ungültige Tokens | 413 und 429 |
| Fremde Adresse, fehlende oder negative E-Mail-Verifizierung, ungültige Resource, Redirect oder PKCE | abgewiesen |
| Zustimmung, Ablehnung, Issuer, Refresh, Tokenwiderruf und Trennen der Verbindung | bestanden |
| Nachricht mit täuschender Handlungsanweisung, Abruf und Export | Originalbytes identisch, zweiter Zugriff und unbenutzter Link nach Trennung 404 |
| Erweiterte OAuth-Freigabe | Direkter Entwurfsaufruf mit Leserechten abgewiesen. Freigabeseiten nur privat erreichbar. Ablehnung, CSRF, Wiederholung und konkurrierende Kalenderänderung geprüft. |
| Bestehender Versandablauf | Nur lokale Mailpit-Zustellungen nach Testfreigaben, GreenMail, IMAP-TLS, SMTP-STARTTLS, HTML, zwei Absender, Antwort, Weiterleitung, Datei-Rundlauf und CalDAV bestanden |
| Protokolle | Testmarker aus Query, Pfad und Referer weder im lokalen Proxylog noch in Container- oder App-Dateilogs gefunden. Keine Schlüssel- oder Claim-Code-Ausgabe im Profil |

## Erneutes Audit

- Die geprüften Routen zeigten keinen anonymen Postfachzugriff. Vorgesehen öffentlich bleiben Anmeldung, OAuth-Metadaten, Protokollendpunkte und erforderliche statische Inhalte. Gültige Einmallinks sind die ausdrücklich vorgesehene Ausnahme zum OAuth-Header.
- Gitleaks 8.24.3 meldete im aktuellen Arbeitsstand keine Treffer. In der bisherigen Git-Historie blieben sieben Treffer in Beispieldateien und Templates. Keine produktiven Zugangsdaten bestätigt. Die Historie wurde nicht umgeschrieben.
- NuGet meldete für sechs Projekte einschließlich transitiver Pakete keine bekannten Schwachstellen. Scalar, Docker-Basisimages und aktive Actions wurden festgelegt. Der geerbte Claude-Kommentarworkflow ist deaktiviert.
- Trivy 0.69.3 mit lokalem Datenbankstand für Linux/amd64 meldete nach dem Update von perl-base 35 mittlere und fünf niedrige Paketbefunde, 23 verschiedene CVEs, keine hohen oder kritischen Treffer und keine ausgewiesene Fixversion für die übrigen Befunde. Die .NET-Erkennung warnte vor mehreren Wurzelprojekten in der deps.json. Image vor einem Release mit aktueller Datenbank erneut prüfen. Der AMD64-Container startete lokal als mcpuser und wies anonymes MCP mit 401 ab.
- Die lokale Abnahme ersetzt keinen externen Penetrationstest. Die lokalen Tests nutzten weder echte Postfächer noch eine echte ChatGPT- oder Google-Verbindung. Vor echten Daten stehen die Prüfung des realen Proxywegs inklusive Logs, die Anmeldung mit echter Weiterleitung, ein Datei-Rundlauf in ChatGPT und ein verschlüsseltes Backup mit isoliertem Restore aus. Das Volume enthält Daten und Schlüssel gemeinsam. Zugriff darauf entsprechend schützen.

## ALL-INKL-Kalender

In der privaten Konsole einen separaten DAV-Zugang mit der vollständigen HTTPS-Kalender-URL aus „Kalender teilen“ anlegen. Das Format ist `https://webmail.all-inkl.com/calendars/<Benutzer>/<Kalender>/`. Die Anbieterdefinition verwendet `Type=dav`, `preset=generic` und `AllowedHosts=["webmail.all-inkl.com"]`. Das separate Kalenderpasswort nur im Formular eingeben. Für reinen Lesezugriff CalDAV und Kalenderlesen aktivieren, CardDAV und Schreibrechte deaktivieren.

Der Client fragt die angegebene Sammlung direkt ab und verwendet für diesen Pfad ausschließlich Digest über TLS. Das lokale Docker-Labor simuliert den Host im internen Testnetz mit einem Testzertifikat. Der Test liest eine synthetische Sammlung, einen Termin und dessen Details. Für den Schreibtest legt er einen separaten Termin an, aktualisiert ihn nach Freigabe und prüft die Ablehnung einer veralteten Änderung. Bestehende ChatGPT-Freigaben werden durch ein neues Konto nicht erweitert. Beim erneuten Verbinden das gewünschte Postfach und den Kalender gemeinsam auswählen.

## Phase 6 · Mailseiten und Empfängersuche

- Bei IMAP genügt für `search_emails` ein Ordner, ein Datum, ein Kopf- oder Textfeld, `unreadOnly=true` oder ein expliziter `hasAttachments`-Filter. Alle Filter werden mit UND verknüpft. Ohne Kriterien dient `get_emails` als Posteingang.
- Beide Listen liefern kontenübergreifend standardmäßig 15, höchstens 30 Treffer und maximal 16 KiB kompaktes Ergebnis-JSON pro Seite. Das MCP-Protokoll und das Schema verursachen zusätzliche Daten. Lange Betreffzeilen können gekürzt sein. Für den nächsten Abschnitt dieselben Filter und `cursor=nextCursor` verwenden. Der Prozess hält die Trefferreihenfolge bis zu zehn Minuten im Arbeitsspeicher. Nach Neustart, Verdrängung oder Kontoänderung die Suche neu starten.
- `hasMore` und `nextCursor` führen auch bei einer leeren Seite durch die restlichen IMAP-Ordner. Ein Teilabschnitt umfasst höchstens 200 Ordner und 50.000 IMAP-Treffer je Konto. Der Server merkt sich Ordnerpfade und bei Unterbrechung im Ordner die UID-Grenze. Eine einzelne zu langsame Suche kann erneut scheitern. Dann Zeitraum oder Ordner eingrenzen. `folderOffset` bleibt für ältere Clients verfügbar. Die Sortierung gilt innerhalb eines Suchabschnitts. Bei mehreren Abschnitten kann ein neuerer Treffer später erscheinen.
- `get_email_details` unterstützt `metadata`, `preview` (bis 1.000 UTF-16-Einheiten) und `full` (Standard, bis 8.000 pro Abschnitt). Mit `mode=full` und `offset=nextOffset` weiterlesen. Bei großen Metadaten oder stark maskiertem Text greift die zusätzliche 16-KiB-Grenze. Anhänge separat abrufen. Die Anhangsliste hat einen eigenen Cursor. Für die nächste Seite `attachmentCursor=nextAttachmentCursor` mit denselben IDs und zum Beispiel `mode=metadata` verwenden. Standard sind 20 Einträge, maximal 50.
- `search_email_contacts` benötigt E-Mail-Leserechte. `resolve_contact` benötigt zusätzlich die OAuth-Kontaktfreigabe und ein lesbares Adressbuch. Die Kontoauswahl begrenzt die Mailquelle. Gespeicherte Einträge stammen aus den freigegebenen Adressbüchern. Ab 20.001 Einträgen pro CardDAV-Konto wird vor unvollständiger Abdeckung gewarnt. Bei `hasMore` und fehlendem Treffer weiterblättern. Namen und historische Adressen sind unverifizierte Hinweise. Mehrdeutige Empfänger und abweichendes Reply-To mit dem Nutzer klären.
- Phase 6h aktualisiert den Kontaktindex im HTTP-Server beim Start und danach automatisch für aktive IMAP-Konten mit Leserecht. Posteingang und Gesendet werden alle fünf Minuten abgeglichen, alle berücksichtigten Ordner alle 30 Minuten. Beim ersten Aufbau und täglich ab 02 Uhr UTC wird zusätzlich die Ordnerliste am Ende erneut geprüft. Bei jedem Abgleich werden entfernte UIDs verworfen und fehlende Kopfdatensätze in Gruppen von bis zu 300 ergänzt. Bei geänderter UIDVALIDITY wird der Ordner neu eingelesen.
- Unter `ADJUTANT_CONFIG/correspondents` liegt je Konto eine verschlüsselte `.snapshot`-Datei mit UID, Zeit, Namen, E-Mail-Adressen und Rollen je Nachricht. ASP.NET Data Protection bindet sie an Konto, Besitzer, Organisation und Verbindung. Schlüsselbund schützen. Beim vollständigen Prüflauf werden alte `.bin`-Dateien erst nach erfolgreicher Speicherung und nur bei passender Konto-, Ordner- und UID-Bindung entfernt. Andere alte Dateien können verbleiben. Der Index lässt sich bei gestopptem Dienst löschen und wird beim nächsten Start neu aufgebaut.
- Globale Suchen nutzen den letzten vollständigen Stand. Beim Erstaufbau warten sie bis zu zwölf Sekunden. Bei fehlendem, veraltetem oder fehlerhaftem Stand auf `searchComplete=false` und Warnungen achten. Eine Suche mit explizitem Ordner prüft diesen direkt. Die Kontaktberechtigungen und Mailberechtigungen werden getrennt ausgewertet.
- Im Adminbereich zeigt **Contact index** am IMAP-Konto den Fortschritt, die Anzahl eindeutiger Adressen, die Größe des aktuellen Snapshots und die letzten Abgleichzeiten in UTC. **Refresh now** fordert einen vollständigen Abgleich an. Der lokale Test `bash tests/local/run.sh --index-only` benötigt Node mit auflösbarem Modul `playwright` und Chromium und prüft auch den Adminbereich und den Neustart bei IMAP-Ausfall.
- Nach dem Update den Werkzeugkatalog in ChatGPT aktualisieren. Die neuen Werkzeuge speichern keine Kontakte und versenden keine Nachrichten.

## Phase 6i · Seiten, Index und Messungen

| Werkzeug | Standard | Obergrenze |
| --- | ---: | ---: |
| `get_emails`, `search_emails` | 15 | 30 |
| `resolve_contact`, `search_email_contacts`, `get_contacts`, `search_contacts` | 15 | 30 |
| `get_calendar_events` | 20 | 30 |
| `list_address_books`, `list_calendars` | 15 | 30 |
| `list_mail_folders` | 50 | 100 |

Alle Seiten haben ein Budget von 16 KiB für das Ergebnis vor der MCP-Verpackung. Die tatsächliche Länge steht in `returned`. Die erste Anfrage bereitet die Ergebnisse vor. Folgeseiten verwenden dieselben Filter und den undurchsichtigen Wert aus `nextCursor` als `cursor`. Nur bei fehlendem Treffer oder bei einer ausdrücklich gewünschten vollständigen Liste weiterlesen. Bei `searchComplete=false` die Warnungen beachten. `totalMatches` ist bei unvollständiger Abdeckung unbekannt. Die Obergrenze für einen einzelnen DAV-Kalenderabruf liegt bei 10.001 Terminen pro Konto. Bei einer Warnung den Zeitraum aufteilen. Sehr große Einzelobjekte oder Ergebnismengen können eine Eingrenzung erfordern.

Der Prozess hält Mailseiten und sonstige Listen jeweils bis zu zehn Minuten und maximal 128 Suchstände vor. Für jede Gruppe gilt ein Budget von 32 MiB geschätzter Nutzdaten, davon maximal 16 MiB pro Suche. Bei Verdrängung, Neustart oder geänderten Berechtigungen müssen Clients neu suchen. MAC-geschützte Cursor sind an den Suchstand gebunden. Die Zugriffsprüfung bezieht die aktuelle Identität, die freigegebenen Konten und deren Konfiguration ein.

**Betrieb.** Die Prioritätsläufe verwenden die beim letzten Vollabgleich ermittelten Posteingangs- und Gesendet-Ordner. Bei CONDSTORE prüft der Dienst UIDVALIDITY und HIGHESTMODSEQ, sofern vorhanden auch über LIST-STATUS. Ohne zuverlässigen Änderungsstand werden die sichtbaren UIDs erneut verglichen. Ein unveränderter Lauf lädt keine bereits indizierten Umschläge und schreibt keinen neuen Snapshot. Ein geänderter Stand wird als vollständige verschlüsselte Datei atomar ersetzt. Ungefilterte Kontaktsuchen verwenden eine vorberechnete Übersicht. Der Dienst liest die Namen, Adressen und Rollen aus den Umschlägen. Nachrichtentexte und Anhänge gehören nicht zum Index.

Im privaten Adminbereich zeigt **Contact index** die letzte Laufzeit, IMAP-Befehle, Protokollbytes ohne TLS-Overhead, neue Kopfzeilen und geschriebene Snapshot-Bytes. Die Statistik umfasst bis zu 24 Stunden seit Prozessstart. **Schedule** speichert Intervalle und Pause pro Verbindung. **Refresh now** fordert einen Abgleich an. **Rebuild index** erfordert eine Bestätigung und liest alle relevanten Kopfzeilen erneut. Bei einem Fehler bleibt der vorherige Stand verfügbar. Wiederholungen warten bis zu 15 Minuten.

**Lokale Abnahme.** `bash tests/local/run.sh --pages` prüft die Seitenübergänge mit 205 zusätzlichen IMAP-Ordnern, 51 Anhängen, 10.002 vCards und 5.000 Terminen. `bash tests/local/run.sh --load` verwendet 500 Ordner, bis zu 100.000 synthetische Nachrichten und 1, 10 und 25 parallele MCP-Abfragen. Beide Läufe nutzen ausschließlich das interne Docker-Netz. Jeder Lauf benötigt ein eigenes Subnetz, sofern mehrere gleichzeitig laufen. Servermessungen mit `scripts/monitor-staging.py` verwenden Linux cgroup v2 und genau ein laufendes Docker-Image. Ohne `--once` entstehen 1.441 Messpunkte im Minutenabstand. `scripts/summarize-staging.py` liest diese JSON-Zeilen von stdin. CPU-Werte für den Container beziehen sich auf einen Kern. Containerwerte umfassen den gesamten Dienst.
