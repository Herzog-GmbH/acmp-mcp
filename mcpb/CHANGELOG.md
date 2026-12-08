# Änderungen der Claude-Desktop-Erweiterung

Gilt nur für die Erweiterung (`acmp-mcp-<version>.mcpb`), also die Verbindung von Claude Desktop zum ACMP-MCP-Server. Änderungen am Server selbst zeigt dessen Seite `/changelog`.

## 1.4.0 – 2026-12-08

- Nur die Version: Server-Stand vom 08.12.2026 (181 Tools) mit `acmp_msw_ring` (Verteilungsring einer Managed-Software-Version setzen: freigeben, Testring, zurücknehmen, anhalten, fortsetzen) und dem Download-Stand in `acmp_msw_package`. Außerdem ermittelt der Server den ACMP-Servernamen für eigene Anmeldungen selbst. Brücke und Beschreibung sind unverändert; die neuen Funktionen kommen vom Server.

## 1.3.0 – 2026-11-29

- Nur die Version: Server-Stand vom 29.11.2026 (180 Tools) mit `acmp_software_search` mit `limit` und Zusammenfassung je Software, eigenen DB-Tools in `db-tools.local.json` und den Teilschritten der Job-Läufe (`acmp_job_subitems`). Brücke und Beschreibung sind unverändert; die neuen Funktionen kommen vom Server.

## 1.2.0 – 2026-10-26

- Beschreibung und Beispiel-Tools für den Server-Stand vom 26.10.2026 (179 Tools, u. a. Managed Software, Fehler-Stopp der Windows-Updates, Container-Filter, Schritt-Protokoll). Die Brücke selbst ist unverändert; die neuen Tools holt sie wie bisher vom Server.

## 1.1.0 – 2026-10-22

- Beschreibung für Server-Version 2: keine Vier-Augen-Freigabe mehr, stattdessen Aktivitätsprotokoll und Notbremse. `acmp_approval_status` steht nicht mehr in der Tool-Liste. Die Brücke selbst ist unverändert.

## 1.0.0 – 2026-10-18

- Erste Fassung: `acmp-mcp-1.0.0.mcpb` aus dem GitHub-Release per Doppelklick in Claude Desktop installieren, Server-Adresse und API-Key in den Einstellungen der Erweiterung eintragen.
- Brücke `server/index.js` ohne Abhängigkeiten: leitet jede Nachricht per HTTP POST mit dem API-Key an den Server weiter, versteht JSON- und SSE-Antworten.
- Klare Meldungen im Chat, wenn Adresse oder Key fehlen, der Key abgelehnt wird (401) oder der Server nicht erreichbar ist.
- Optional: Stammzertifikat (PEM) für HTTPS über einen eigenen TLS-Proxy mit interner Zertifizierungsstelle.
