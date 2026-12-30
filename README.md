# nsgHomeControl

Jalousien, Rollläden und Klimaanlage an einer Stelle bedienen. Eine App für MatOS: sieht aus und verhält sich wie die Mat-Apps
(MatUi, MatPlatform), Anmeldung über MatIdentity.

## Was es kann

- **Übersicht** mit Wetter und amtlichen Warnungen, darunter die Geräte nach Räumen. Sie werden dort direkt bedient und zeigen laufend, was sie tun.
  Die Reihenfolge der Räume legst du beim Ort fest.
- **TaHoma (Somfy)**: hoch, Stopp, runter, jede Höhe, Lamellen und die my-Position. Fenster, Türen und Tore bleiben absichtlich außen vor.
- **Toshiba-Klimaanlagen**: ein und aus, Betriebsart, Zieltemperatur, Lüfter, Luftrichtung, Raum- und Außentemperatur.
- **Demo-System** zum Ausprobieren, ohne dass sich zu Hause etwas bewegt.
- **Alle Jalousien hoch** mit einem Knopf, zum Beispiel vor einem Sturm. Er fährt auch ausgeblendete Jalousien, aber keine Rollläden.
- **Szenen**: mehrere Geräte auf einen Klick, zum Beispiel „Filmabend“. Mehr dazu unten.
- **Regeln**: Windschutz, Sonne und Hitze, Nacht, Klimaanlage oder eigene. Mehr dazu unten.
- **Verlauf**: was wann warum passiert ist und ob es bestätigt wurde, auch Bedienung am Wandschalter. Einträge werden nach 90 Tagen gelöscht (einstellbar).
- **Zwei Rollen**: Administratoren richten ein, Benutzer bedienen und sehen den Verlauf ohne Namen.
- **In MatOS**: Kacheln für Jalousien, Böen, aktiven Schutz und Raumtemperatur, dazu „Alle Jalousien hoch“ und die Pause der Automatik, ohne
  nsgHomeControl zu öffnen.

## Höhe und my-Position

- Nicht jeder Motor meldet, wo er steht. Dann zeigt die Übersicht die zuletzt gesendete Stellung als „**Vermutlich** 50 % unten“. Wird das Gerät
  danach am Wandschalter bewegt, stimmt sie nicht mehr. Der Windschutz verlässt sich nicht darauf: Er fährt die Jalousie auf jeden Fall hoch.
- Nach einem Stopp auf halber Strecke ist die Höhe eines solchen Motors unbekannt, bis er das nächste Mal eine Höhe anfährt.
- Werden die Lamellen verstellt, während die Jalousie noch fährt, fährt sie weiter und dreht die Lamellen am Ziel.
- Was bei den Lamellen 0 % und 100 % heißt, bestimmt der Motor. Am Wandschalter „Smoove UNO io“ ist 100 % außen geschlossen und 0 % das Ende des
  eingelernten Drehwinkels. Je nach Jalousie stehen die Lamellen dort waagerecht oder sind nach innen geschlossen, dann liegt waagerecht dazwischen.
- Kommt von TaHoma keine Rückmeldung zu einem Befehl, fragt nsgHomeControl selbst nach. Spätestens nach zwei Minuten steht im Verlauf „Unklar“.
- Die Taste **my** fährt die Stellung an, die sich der Motor gemerkt hat. Neu festlegen können sie Administratoren auf der Seite des Geräts.
- Dort stehen unter „Rohdaten“ auch die unveränderten Werte des Herstellers. Das Protokoll des Containers zeigt sie mit Uhrzeit.

## Gruppen und Szenen

- Eine **Gruppe** fasst Geräte zusammen, auch aus verschiedenen Systemen, zum Beispiel „Ostseite“ (unter „Geräte“). Regeln und Szenen wählen
  sie wie ein einzelnes Gerät. Ändert sich die Gruppe, gilt das überall sofort.
- Eine **Szene** steht als Knopf in der Übersicht. Administratoren richten sie ein, starten darf sie jeder im Haushalt.
- In einer Szene gilt die genauere Angabe: ein einzelnes Gerät vor seiner Gruppe, eine Gruppe vor „Alle Außenjalousien“.
- Eine Szene zählt wie Bedienung von Hand, die Komfortregeln pausieren danach. Gesperrte Geräte bleiben stehen, und bei aktivem Windschutz fährt
  nichts herunter. Der Rest der Szene läuft trotzdem, und die Übersicht sagt, was nicht ging. Nachgeholt wird es nicht.
- Der **Aussperrschutz** eines Geräts gilt nur für Regeln. Eine Szene fährt es auch herunter.

## Regeln

Jede Regel verlangt einen Zustand, und die höchste Stufe gewinnt:

| Stufe | Verhalten |
|---|---|
| 1. Gesperrt | nichts bewegt sich, auch nicht bei Wind; endet von selbst (am Gerät einzustellen) |
| 2. Schutz | fährt ganz hoch und geht vor Bedienung von Hand |
| 3. Hand | nach Bedienung in der App, durch eine Szene oder am Wandschalter pausieren die Komfortregeln 4 Stunden (einstellbar) |
| 4. Komfort | Sonne, Hitze, Nacht, Klimaanlage |
| 5. Grundzustand | Jalousien oben, Rollläden oben oder wie vor der Regel, Klimaanlage aus oder wie vor der Regel |

- Neue Regeln **beobachten** nur: Sie schreiben in den Verlauf, was sie getan hätten, bis du sie auf „Aktiv“ stellst.
- Der **Rückblick** rechnet eine Regel mit dem Wetter der letzten Wochen oder des letzten Sommers durch, auch bevor sie gespeichert ist. Frühere
  amtliche Warnungen kennt er nicht.
- Jedes Gerät erklärt in der Übersicht, warum es steht, wo es steht.
- Ohne aktiven Windschutz und ohne frische Wetterdaten fährt keine Jalousie von selbst herunter. Fehlen die Wetterdaten eine Stunde lang, fährt
  der Schutz hoch.
- **Nachrichten** in MatOS und per Mail kommen, wenn der Schutz auslöst, ein Gerät nicht reagiert oder ein System länger nicht erreichbar ist.
  Auf Wunsch meldet sich auch eine einzelne Regel, wenn sie beginnt.

### Klimaanlage

- **Erst beschatten, dann kühlen**: kühlt, wenn es im Raum zu warm bleibt. Will eine Regel dort gerade eine Jalousie oder einen Rollladen
  herunterfahren, wartet sie darauf. Darf nichts herunter, zum Beispiel wegen Wind, kühlt sie auch ohne Schatten.
- **Klima vergessen**: Nachricht, wenn die Klimaanlage ungewöhnlich lange läuft. Auf Wunsch schaltet die Regel sie aus.
- **Eigene**: zum Beispiel vorheizen, wenn es im Raum zu kühl ist.
- Beschattung und Klimaanlage gehören zusammen, wenn beide Geräte **im selben Raum** eingetragen sind.
- Die Raumtemperatur misst die Klimaanlage. Ihr Fühler sitzt meist unter der Decke, dort ist es etwas wärmer. Auch Regeln für Jalousien
  und Rollläden im selben Raum können sie verwenden.
- Einen Rückblick gibt es für die Klimaanlage nicht, weil frühere Raumtemperaturen fehlen. Lass die Regel stattdessen einige Tage beobachten.

**Grenze:** Ohne Windsensor kennt nsgHomeControl nur Messwerte der nächsten Station, Vorhersage und Warnungen. Eine plötzliche Böe an deiner Fassade
erkennt es nicht, und ohne Internet kann es nichts bewegen.

## Einstellungen

| Variable | Bedeutung |
|---|---|
| `NSGHOMECONTROL_DATA_DIR` | Datenordner (im Container `/data`): Datenbank, verschlüsselte Zugangsdaten, Schlüssel |
| `NSGHOMECONTROL_ADMIN_PASSWORD` | Passwort des lokalen Administrators `admin` (MatOS erzeugt es); ohne: kein lokaler Zugang außer in der Entwicklung (`admin`/`admin`) |
| `MAT_API_KEY` | Schlüssel für `/api/*` (MatOS setzt ihn) |
| `MATIDENTITY_AUTHORITY` | Adresse von MatIdentity: Anmeldung über MatIdentity |
| `MATIDENTITY_CLIENT_ID` | Client in MatIdentity (Standard: `nsghomecontrol`) |
| `MATIDENTITY_CLIENT_SECRET` | sein Geheimnis |
| `MATIDENTITY_INTERNAL_URL` | wo nsgHomeControl MatIdentity im Docker-Netz erreicht |
| `MATOS_NOTIFY_URL`, `MATOS_NOTIFY_TOKEN` | Benachrichtigungen in MatOS (MatOS setzt sie) |
| `MATSMTP_*` | Nachrichten per Mail über MatSMTP |
| `MAT_FRAME_ANCESTORS` | wer nsgHomeControl in einem Rahmen zeigen darf (MatOS) |

Mit MatIdentity: Rücksprung `/signin-oidc`, nach dem Abmelden `/signout-callback-oidc`, Back-Channel-Logout `/signout-backchannel`.
Die lokale Anmeldung bleibt unter `/Account/Login?local=1`.

## Was nach außen geht

- An Somfy und Toshiba: die Anmeldung mit deinen Zugangsdaten und die Befehle.
- An Open-Meteo und Bright Sky: die Lage des Ortes, auf etwa einen Kilometer gerundet. Sonst nichts, auch kein Name der App.
  Wohin deine Fenster zeigen, bleibt hier: Den Sonnenstand rechnet nsgHomeControl selbst.

Die Zugangsdaten liegen verschlüsselt im Datenordner, der Schlüssel dazu ebenfalls dort. Das schützt eine einzeln kopierte Datenbank, nicht
eine Kopie des ganzen Ordners.

## Aufbau

| Ordner | Inhalt |
|---|---|
| `src/NsgHomeControl.Connectors` | die Systeme (TaHoma, Toshiba, Demo) in gemeinsamen Begriffen, dazu die Wetterdienste; kennt die App nicht |
| `src/NsgHomeControl.Web` | die App: `Home/` hält die Verbindungen, den Zustand und die Szenen, `Rules/` die Regeln (`RuleEngine` rechnet, `RuleHost` führt aus), `Pages/` die Seiten, `Platform/` die Beschreibung für MatOS |
| `tools/NsgHomeControl.Probe` | das Testprogramm der Vorprüfung |
| `tests/NsgHomeControl.Tests` | Tests mit nachgebauten Hersteller-Clouds, ohne Internet |

Eine neue Marke ist eine neue Klasse (`IConnector`) und eine Zeile in `ConnectorTypes.cs`.

## Entwickeln

```
dotnet run --project src/NsgHomeControl.Web          # Daten in src/NsgHomeControl.Web/appdata, Anmeldung admin/admin
dotnet test NsgHomeControl.slnx
```

Warnungen sind Fehler, auch bekannte Sicherheitslücken in Paketen: Dann die gemeldete Version anheben, nicht die Meldung abschalten.

## Bauen und in MatOS installieren

GitHub Actions testet jeden Push und baut auf `main` das Image `ghcr.io/nsg75/nsghomecontrol:latest`. In MatOS:

1. `catalog/nsghomecontrol.yml` nach `/data/catalog/` im MatOS-Volume kopieren.
2. Im **Store** ganz unten bei „Add an app of your own“ auf **Read the catalog again**, dann nsgHomeControl suchen und installieren.
3. Über MatIdentity anmelden. Die erste Person wird Administrator.
4. Unter **Orte und Räume** den Ort eintragen, unter **Systeme** die Konten verbinden, unter **Geräte** Art, Raum und Himmelsrichtung prüfen.
5. Unter **Regeln** den Windschutz anlegen und einige Tage beobachten lassen, bevor er auf „Aktiv“ kommt.

## Fremder Code und Daten

| Teil | Ort | Herkunft |
|---|---|---|
| MatUi 0.12.0 | `src/NsgHomeControl.Web/wwwroot/matui/` | [Real-TTX/MatDesign](https://github.com/Real-TTX/MatDesign), mit Erlaubnis des Autors kopiert; Änderungen dort, nicht hier |
| MatPlatform 2.4.0 | `src/NsgHomeControl.Web/MatPlatform/` | ebenso |
| Schnittstelle TaHoma | `src/NsgHomeControl.Connectors/Tahoma/` | nach [python-overkiz-api](https://github.com/iMicknl/python-overkiz-api) (MIT) neu geschrieben |
| Schnittstelle Toshiba | `src/NsgHomeControl.Connectors/Toshiba/` | nach [Toshiba-AC-control](https://github.com/KaSroka/Toshiba-AC-control) (Apache 2.0) neu geschrieben |
| MQTTnet | NuGet | [dotnet/MQTTnet](https://github.com/dotnet/MQTTnet) (MIT) |
| Vorhersage | zur Laufzeit | [Open-Meteo](https://open-meteo.com/) (CC BY 4.0), Modell ICON des DWD |
| Messwerte, Warnungen | zur Laufzeit | Deutscher Wetterdienst über [Bright Sky](https://brightsky.dev/) |

Diese Teile gehören ihren Autoren und stehen unter deren Bedingungen.

## Lizenz

Der eigene Code von nsgHomeControl steht unter der [MIT-Lizenz](LICENSE). Ausgenommen sind die Teile unter „Fremder Code und Daten“.
