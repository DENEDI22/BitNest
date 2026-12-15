# BitNest – Selfhosted Cloud auf Raspberry Pi

Eine kleine Selfhosted-Cloud, die Dateien zuverlässig und sicher speichert, zugänglich macht und teilt.

---

## Aktueller Stand: v0.0.4 Sammlungen + getrennter Sharing-Dienst ✓

Alle geplanten Features für diesen Milestone sind implementiert.

---

## Implementierte Features

### Datei-Verwaltung (MVP)
- Unveränderte Speicherung vollständiger Dateien auf der Festplatte
- BLAKE3-adressierte Ablage und dateibasierte Deduplizierung
- PostgreSQL für Metadaten, Eigentümerschaft, Zugriffsrechte und Referenzen auf gespeicherte Dateien
- REST-API Endpoints:
  - `GET /Storage/{page}` – Liste aller Dateien mit Metadaten (paginiert)
  - `GET /Storage/download/{id}` – Datei herunterladen
  - `POST /Storage` – Datei hochladen
  - `DELETE /Storage/{id}` – Datei löschen
- Vanilla JavaScript Frontend mit Upload, Download und paginierter Dateiliste

### Sammlungen (Collections)
- Flache Gruppierung von Dateien statt Ordnern und Tags: eine Datei kann in mehreren Sammlungen liegen, ohne kopiert zu werden
- Der Ersteller vergibt pro Benutzer drei unabhängige Rechte: Ansehen & Herunterladen, Hinzufügen, Entfernen
- Die Startseite „Unsorted“ zeigt eigene Dateien, die in keiner für den Benutzer zugänglichen Sammlung liegen
- Dateien per Drag & Drop in eine Sammlung legen oder aus ihr herausnehmen
- Ein roter Punkt markiert Sammlungen, in die seit dem letzten Öffnen neue Dateien gekommen sind (im Browser gespeichert)
- Hochladen direkt in eine Sammlung; Upload-Slots können empfangene Dateien in Sammlungen ablegen
- Öffentliche Links aus einer Sammlung heraus: Upload-Link direkt in die Sammlung, Download-Link für ihre aktuellen Dateien (Momentaufnahme)
- Warnung vor dem Löschen von Dateien, die andere über Sammlungen oder Share-Links erreichen
- Spezifikation, Umsetzungsentscheidungen und API: [docs/collections.md](docs/collections.md)

### Authentifizierung & Sessions (Phase 6)
- Benutzer-Registrierung, Login und Logout
- JWT Access Token + Refresh Token Rotation
- Automatische Auth-Gate beim Seitenstart im Frontend

### Benutzerverwaltung & Zugriffskontrolle (Phase 7)
- Admin-Bereich: Benutzer auflisten, deaktivieren, neu anlegen
- Dateimetadaten werden nur für eigene oder über Sammlungen freigegebene Dateien zurückgegeben
- Download und Delete lehnen Zugriff für nicht autorisierte Benutzer ab

### Sharepoint – Ablaufende Download-Links (Phase 8)
- Authentifizierte Benutzer können temporäre Sharepoint-Links für ausgewählte Dateien erstellen
- Links haben ein konfigurierbares Ablaufdatum
- Öffentlicher Download nur über gültige, nicht abgelaufene Links
- Verwaltungsübersicht aktiver Links im Frontend

### Sharepoint – Dropbox-Upload (Phase 9)
- Öffentliche Benutzer können Dateien über gültige Sharepoint-Links hochladen (Dropbox-Stil)
- Upload-Slots mit Kapazitätsgrenze (atomare Durchsetzung im Backend)
- Uploads werden dem Link-Besitzer zugeordnet
- Eigene öffentliche Upload-Seite (`upload.html`)

---

## Deployment

The private application and public sharing service deploy as separate containers
with separate object volumes, listeners and frontend images. They share one
PostgreSQL container as two databases with separate roles. See
[Private/Public Split](docs/sharing-deployment.md) for setup, upgrade behavior,
revocation/import semantics and operational limitations. Configure `.env.example`
values before running Compose; only the public frontend may be Internet-facing.

- **Dockerized Setup:**
   - Separate private API and public sharing containers
   - One PostgreSQL container with logically separated private and sharing databases
   - Separate private and public frontend containers (Nginx)
  - Docker Volumes für persistente Daten
- **Automatisiertes Deployment:**
  - GitHub Actions CI/CD Pipeline
  - Multi-Platform Support (linux/amd64, linux/arm64)
  - Push aller vier Images zu Docker Hub, getaggt mit der Version (z. B. `v0.0.4`) und `latest`
  - Deploy über `docker-compose up -d`

---

## Tech Stack

- Backend: ASP.NET Core (`net10.0`), EF Core, Npgsql
- Frontend: Statisches HTML/CSS/JS
- Datenbank: PostgreSQL
- Deployment: Docker Compose, GitHub Actions

## Tests

The test suite requires the .NET 10 SDK, ASP.NET Core 10 runtime, and Node.js 18+ on `PATH`.
Frontend behavior tests execute the production JavaScript with controlled HTTP responses
and a small DOM test double; they do not replace browser or layout tests.

```sh
dotnet test BitNest.Tests/BitNest.Tests.csproj
```

Set `BITNEST_TEST_POSTGRES` to a disposable PostgreSQL server to include the new
sharing transaction/workflow tests. See the deployment guide for details.
