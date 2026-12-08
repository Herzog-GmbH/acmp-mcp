// AcmpMswRing.cs - Verteilungsring einer Managed-Software-Version setzen (acmp_msw_ring, 08.12.2026), partial AcmpJobs.
// Gleiche Machart wie die anderen MSW-Schreib-Tools: dryRun, Sicherung jobs-backups\ (Art "mswring"), Aktivitaetsprotokoll und Notbremse
// im Server, Ruecknahme mit acmp_job_restore.
//
// Wie ACMP das macht (Untersuchung 08.12.2026, ACMP 6.10, DB und Server-Module):
//  - HERUNTERLADEN macht nur der ACMP-Server: Server-Job "Managed Software Versionsdownload" (TManagedSoftwarePackageDownloadJobAction,
//    geplant, bei uns taeglich zur selben Zeit wie das Katalog-Update). Er laedt, was VW_ManagedSoftware_PackageDownloadInfo nennt
//    (neueste Version je abonniertem Paket, die noch nicht geladen ist), legt die Dateien ab und ruft ap_ManagedSoftware_UpdateTestRingItemState:
//    erst dann gibt es die Zeile in SYS_TestRings (Id = RevisionId, ItemKind 59, TestRing 0, TransitionMode 1, ItemState 1/2).
//    Die Console stoesst den Download ueber ihr eigenes Server-Protokoll an (EnqueueServerJob in Aagon.JobManagement.Commands); das ist
//    nicht die Public API - der MCP kann den Download deshalb NICHT ausloesen, nur zeigen, ob die Version in der Warteschlange steht
//    und wann der Server-Job zuletzt lief.
//  - FREIGEBEN = Verteilungsring der Version in SYS_TestRings (0 nicht freigegeben, 1/2 Testring, 255 freigegeben). Ein Job mit Ring r
//    verteilt die hoechste Version mit TestRing >= r (af_ManagedSoftware_GetHighestReleasedVersion, VW_CLT_SW_ManagedSoftware
//    .ReleasedUpdateAvailable) - die Wirkung ist sofort da, ohne weiteren Server-Lauf. Die Ring-Konfiguration (SYS_Config ->
//    ManagedSoftwareConfig/TestRingCollections) schiebt Versionen mit TransitionMode 1 nach der Verweildauer automatisch weiter
//    (bei uns "Default": alle Ringe automatisch, Verweildauer 0 -> freigegeben direkt nach dem Download, belegt an TeamViewer 15.84.6:
//    Download fertig 07:38:58, Ring 255 um 07:39:04).
//  - Das Tool schreibt wie "Verteilungsring wechseln" bei Windows-Updates (Mitschnitt 23.10.2026, AcmpWumRings.cs): nur TestRing,
//    TransitionMode und LastChangeDate; ItemState und CollectionName bleiben. Fuer MSW gibt es noch keinen eigenen Console-Mitschnitt
//    (Server-Module: Aagon.ManagedSoftware.Version.TestRingMoveDecorator / ItemSaver.TestRingMappingDecorator, gleiche Tabelle).
// Rechte: SELECT und UPDATE(TestRing, TransitionMode, LastChangeDate) auf SYS_TestRings (grant-msw-writer.sql Abschnitt 4).
// net48 / C# 5: keine string-Interpolation, keine expression-bodied member, kein ?.
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using Newtonsoft.Json.Linq;

partial class AcmpJobs
{
    public const string MswRingCols = "CollectionName,Id,ItemKind,ItemState,LastChangeDate,TestRing,TransitionMode";
    public static readonly string[] MswRingActions = { "release", "testring", "withdraw", "hold", "resume" };

    // ---------- ohne DB (offline getestet in MswRingTest.cs) ----------

    // Ziel aus Aktion und bisherigem Stand: (Ring, TransitionMode). auto: nur bei testring (null = Standard manuell)
    public static int[] MswRingTarget(string action, int ring, int mode, int testRing, bool? auto)
    {
        switch (action)
        {
            case "release": return new[] { RingAll, 1 };
            case "testring":
                if (testRing != 1 && testRing != 2) throw new Exception("ring muss bei action=testring 1 oder 2 sein.");
                return new[] { testRing, auto.HasValue && auto.Value ? 1 : 0 };
            case "withdraw": return new[] { 0, 0 };
            case "hold": return new[] { ring, 0 };
            case "resume": return new[] { ring, 1 };
        }
        throw new Exception("action: release (freigeben, Ring 255), testring (Testring 1 oder 2, mit ring), withdraw (Freigabe zuruecknehmen, Ring 0, angehalten), " +
            "hold (Uebergang anhalten) oder resume (Uebergang wieder automatisch).");
    }

    public static string MswRingAction(string s)
    {
        string a = (s ?? "").Trim().ToLowerInvariant();
        if (a == "freigeben" || a == "now" || a == "255") return "release";
        if (a == "test" || a == "testring1" || a == "testring2") return "testring";
        if (a == "zuruecknehmen" || a == "unrelease") return "withdraw";
        if (a == "anhalten") return "hold";
        if (a == "weiter" || a == "auto") return "resume";
        return a;
    }

    public static string MswRingStateText(int ring, int mode)
    {
        return RingText(ring) + ", Uebergang " + (mode == 1 ? "automatisch" : "angehalten");
    }

    // Version im Paket finden: genaue DisplayVersion, "latest"/leer = neueste, sonst eindeutiger Anfang ("15.84.7" -> "15.84.7.0")
    static MswVersion FindVersion(MswPkg p, string arg)
    {
        if (p.Versions.Count == 0) throw new Exception(p.Name + " hat noch keine Version im Katalog.");
        string v = (arg ?? "").Trim();
        if (v.Length == 0 || v.Equals("latest", StringComparison.OrdinalIgnoreCase) || v.Equals("neueste", StringComparison.OrdinalIgnoreCase)) return p.Versions[0];
        var hits = new List<MswVersion>();
        foreach (MswVersion x in p.Versions) if (string.Equals(x.Display, v, StringComparison.OrdinalIgnoreCase)) hits.Add(x);
        if (hits.Count == 0) foreach (MswVersion x in p.Versions) if (x.Display.StartsWith(v + ".", StringComparison.OrdinalIgnoreCase)) hits.Add(x);
        if (hits.Count == 0)
        {
            var names = new List<string>();
            for (int i = 0; i < p.Versions.Count && i < 8; i++) names.Add(p.Versions[i].Display);
            throw new Exception("Version '" + v + "' gibt es bei " + p.Name + " nicht. Neueste: " + string.Join(", ", names.ToArray()) + ".");
        }
        if (hits.Count > 1)
        {
            // gleiche Anzeige, mehrere Revisionen: die hoechste Revision (Versions ist absteigend sortiert)
            bool same = true; foreach (MswVersion x in hits) if (x.Display != hits[0].Display) same = false;
            if (!same) throw new Exception("Version '" + v + "' ist nicht eindeutig - bitte genau angeben.");
        }
        return hits[0];
    }

    // ---------- Download-Stand (nur lesen) ----------
    // Steht die Version in der Download-Warteschlange, wann lief der Server-Job "Managed Software Versionsdownload" zuletzt?
    JObject MswDownloadState(SqlConnection c, MswPkg p, MswVersion v)
    {
        var o = new JObject();
        var q = Cmd(c, "SELECT COUNT(*) FROM VW_ManagedSoftware_PackageDownloadInfo WHERE RevisionId = @r");
        q.Parameters.AddWithValue("@r", G(v.RevisionId));
        bool queued = Convert.ToInt32(q.ExecuteScalar()) > 0;
        o["inWarteschlange"] = queued;
        var j = Cmd(c, "SELECT TOP 1 e.StartDate, e.EndDate, e.Result FROM SYS_ServerJobs_Executions e WHERE e.JobId = (SELECT TOP 1 e2.JobId FROM SYS_ServerJobs_Executions e2 " +
            "JOIN SYS_ServerJobs_ExecutionLogs l ON l.ExecId = e2.ExecId WHERE l.Message LIKE 'Starting Managed Software Package Download%' ORDER BY l.TimeStamp DESC) ORDER BY e.StartDate DESC");
        using (var r = j.ExecuteReader())
            if (r.Read() && !r.IsDBNull(0))
            {
                DateTime st = DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc).ToLocalTime();   // SYS_ServerJobs_Executions: UTC
                o["letzterDownloadLauf"] = st.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                o["naechsterLaufEtwa"] = st.AddDays(1).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " (wenn der Server-Job taeglich geplant ist)";
            }
        o["text"] = queued
            ? v.Display + " steht in der Download-Warteschlange. Der ACMP-Server laedt sie beim naechsten Lauf des Server-Jobs 'Managed Software Versionsdownload'" +
              (o["naechsterLaufEtwa"] != null ? " (etwa " + (string)o["naechsterLaufEtwa"] + ")" : "") + "; danach greift die Ring-Konfiguration (bei Verweildauer 0 sofort freigegeben)."
            : v.Display + " ist nicht heruntergeladen und steht nicht in der Download-Warteschlange (geladen wird nur die neueste Version je abonniertem Paket" +
              (p.Subscribed ? "" : "; das Paket ist nicht abonniert") + ").";
        o["sofort"] = "Sofort laden geht nur in der Console: Job-Monitor -> Server-Jobs -> 'Managed Software Versionsdownload' ausfuehren (der MCP kann Server-Jobs nicht starten).";
        return o;
    }

    // ---------- Planen ----------
    JObject PlanMswRing(JObject a)
    {
        string action = MswRingAction(StrArg(a, "action"));
        if (Array.IndexOf(MswRingActions, action) < 0) MswRingTarget(action, 0, 0, 0, null);   // wirft mit Erklaerung
        bool force = BoolArg(a, "force", false);
        bool? auto = a["auto"] == null || a["auto"].Type == JTokenType.Null ? (bool?)null : BoolArg(a, "auto", false);
        if (auto.HasValue && action != "testring") throw new Exception("auto gibt es nur bei action=testring (release = automatisch, withdraw/hold = angehalten).");
        int testRing = action == "testring" ? IntArg(a, "ring", 0) : 0;
        using (var c = new SqlConnection(_readCs))
        {
            c.Open();
            MswPkg p = LoadPkg(c, ResolvePkg(c, StrArg(a, "package")), false);
            MswVersion v = FindVersion(p, StrArg(a, "version"));
            if (!p.Subscribed) throw new Exception(p.Name + " ist nicht abonniert - erst acmp_msw_subscribe; danach laedt der ACMP-Server die neueste Version.");
            if (v.Ring < 0)
            {
                JObject dl = MswDownloadState(c, p, v);
                throw new Exception(p.Name + " " + v.Display + " ist noch nicht heruntergeladen (keine Zeile in SYS_TestRings) - es gibt noch keinen Ring zu setzen. " +
                    (string)dl["text"] + " " + (string)dl["sofort"] + (dl["letzterDownloadLauf"] != null ? " Letzter Lauf: " + (string)dl["letzterDownloadLauf"] + "." : ""));
            }
            if (v.Declined) throw new Exception(p.Name + " " + v.Display + " ist abgelehnt (SYS_TestRings_DeclineInfo) - in der Console zuruecknehmen, dann Ring setzen.");
            int[] tgt = MswRingTarget(action, v.Ring, v.Transition, testRing, auto);
            if (tgt[0] == v.Ring && tgt[1] == v.Transition) throw new Exception("Nichts zu tun: " + p.Name + " " + v.Display + " steht schon auf " + MswRingStateText(v.Ring, v.Transition) + ".");
            bool raises = tgt[0] > 0;   // Version ist danach fuer Jobs sichtbar (welche NEU, zaehlt reach unten)
            if ((action == "release" || action == "testring") && v.ItemState != 2)
            {
                if (v.ItemState == 0) throw new Exception(p.Name + " " + v.Display + " ist nicht heruntergeladen (Ring-Zeile ohne Dateien, laedt der ACMP-Server nur fuer die neueste Version) - die Agents faenden das Paket nicht. Nichts geplant.");
                if (!force) throw new Exception(p.Name + " " + v.Display + " wird noch auf die Datei-Repositories verteilt (" + ItemStateText(v.ItemState) + ") - erst danach freigeben oder force=true. Nichts geplant.");
            }

            var lines = new List<string>();
            MswVersion rel = p.ReleasedFor(RingAll);
            MswVersion latest = p.Latest;
            if (latest != null && latest.RevisionId != v.RevisionId) lines.Add("Hinweis: nicht die neueste Version (neueste: " + latest.Display + ", " + RingText(latest.Ring) + ").");
            if (action == "release" && rel != null && (rel.Version > v.Version || (rel.Version == v.Version && rel.Revision > v.Revision)))
                lines.Add("Hinweis: " + rel.Display + " ist schon freigegeben und neuer - die Freigabe dieser Version aendert fuer Jobs nichts.");
            if (action == "withdraw" && rel != null && rel.RevisionId == v.RevisionId)
            {
                MswVersion prev = null;
                foreach (MswVersion x in p.Versions) if (x.RevisionId != v.RevisionId && !x.Declined && x.Ring >= RingAll) { prev = x; break; }
                lines.Add("Danach ist " + (prev != null ? prev.Display + " die freigegebene Version (Jobs verteilen dann sie; Clients mit " + v.Display + " gelten als neuer, ACMP stuft nicht automatisch zurueck)"
                    : "KEINE Version mehr freigegeben (Jobs mit Freigabering tun nichts)") + ".");
            }
            if (action == "testring" && tgt[1] == 1) lines.Add("ACHTUNG: auto=true - die Ring-Konfiguration schiebt die Version nach ihrer Verweildauer weiter (bei Verweildauer 0 beim naechsten stuendlichen Lauf freigegeben).");
            if (action == "resume") lines.Add("Die Ring-Konfiguration schiebt die Version nach ihrer Verweildauer weiter (bei Verweildauer 0 beim naechsten stuendlichen Lauf bis zur Freigabe).");

            // Wer bekommt die Version danach? Dauerauftraege des Pakets mit ihrem Ring, Clients mit Update
            var jobs = new JArray(); int reach = 0;
            var jq = Cmd(c, "SELECT j.Name, s.Path, (SELECT TOP 1 l.TestRing FROM SYS_Jobs_Logs l WHERE l.JobId = j.Id), " +
                "CASE WHEN j.Conditions.exist('//Enabled[text()=\"true\"]') = 1 THEN 1 ELSE 0 END, " +
                "(SELECT COUNT(*) FROM CLT_CONTAINER_ITEMS ci JOIN CLT_CLIENTS_TABLE cl ON cl.CLIENTID = ci.LinkID AND cl.IsRetired = 0 WHERE ci.CONTAINERID = j.ContainerId) " +
                "FROM SYS_Jobs j LEFT JOIN CLT_CONTAINER_STRUCTURE s ON s.ContainerID = j.ContainerId WHERE j.JobKind = " + MswKind + " AND j.IsManualJob = 0 AND j.ContentId = @sw ORDER BY s.Path");
            jq.Parameters.AddWithValue("@sw", G(p.Id));
            using (var r = jq.ExecuteReader())
                while (r.Read())
                {
                    int jr = Int(r, 2); bool on = Int(r, 3) == 1; int members = Int(r, 4);
                    bool before = v.Ring > 0 && v.Ring >= jr, after = tgt[0] > 0 && tgt[0] >= jr;
                    var jo = new JObject(); jo["job"] = Str(r, 0); jo["container"] = Str(r, 1); jo["ring"] = jr < 0 ? null : RingText(jr); jo["aktiv"] = on; jo["mitglieder"] = members;
                    jo["siehtVersion"] = after ? (before ? "weiterhin" : "NEU") : (before ? "nicht mehr" : "nein");
                    jobs.Add(jo);
                    if (on && after && !before) reach += members;
                }
            var uq = Cmd(c, "SELECT COUNT(*) FROM CLT_SW_ManagedSoftware x JOIN CLT_CLIENTS_TABLE cl ON cl.CLIENTID = x.ClientId AND cl.IsRetired = 0 " +
                "WHERE x.SoftwareId = @sw AND x.DeploymentOption = 1 AND (x.VersionId IS NULL OR x.VersionId <> @v)");
            uq.Parameters.AddWithValue("@sw", G(p.Id)); uq.Parameters.AddWithValue("@v", G(v.VersionId));
            int older = Convert.ToInt32(uq.ExecuteScalar());

            var plan = new JObject();
            plan["action"] = action; plan["packageId"] = p.Id; plan["name"] = p.Name; plan["version"] = v.Display;
            plan["revisionId"] = v.RevisionId; plan["jobId"] = v.RevisionId;
            plan["ring"] = v.Ring; plan["mode"] = v.Transition; plan["itemState"] = v.ItemState;
            plan["newRing"] = tgt[0]; plan["newMode"] = tgt[1];
            var pv = new JArray();
            string what = action == "release" ? "FREIGEBEN (Ring 255)" : action == "testring" ? "in TESTRING " + tgt[0] + " setzen" : action == "withdraw" ? "Freigabe ZURUECKNEHMEN (Ring 0)"
                        : action == "hold" ? "Uebergang ANHALTEN" : "Uebergang wieder AUTOMATISCH";
            pv.Add(p.Name + " " + v.Display + " " + what + ": " + MswRingStateText(v.Ring, v.Transition) + " -> " + MswRingStateText(tgt[0], tgt[1]) + ". Download: " + ItemStateText(v.ItemState) + ".");
            pv.Add("Schreibt wie 'Verteilungsring wechseln' in der Console nur SYS_TestRings (TestRing, TransitionMode" + (tgt[0] != v.Ring ? ", LastChangeDate = jetzt" : "") + "), eine Zeile, Sicherung vorher. Wirkt sofort fuer alle Jobs des Pakets.");
            foreach (string l in lines) pv.Add(l);
            if (jobs.Count == 0) pv.Add("Kein Dauerauftrag fuer das Paket - verteilt wird nur ueber Kiosk, Testauftraege oder neue Jobs.");
            else
            {
                pv.Add("Dauerauftraege des Pakets (ein Job mit Ring r verteilt die hoechste Version mit Ring >= r):");
                foreach (JObject jo in jobs)
                    pv.Add("   " + jo["container"] + " '" + jo["job"] + "' (" + ((string)jo["ring"] ?? "?") + ", " + ((bool)jo["aktiv"] ? "aktiv" : "AUS") + ", " + jo["mitglieder"] + " Mitglieder): sieht die Version " + jo["siehtVersion"]);
                if (raises && reach > 0) pv.Add("ACHTUNG: Aktive Jobs verteilen die Version danach bei ihrer naechsten Startbedingung an bis zu " + reach + " Mitglieder - das ist ein Rollout. Vorher das OK des Menschen.");
            }
            pv.Add("Clients mit aelterer, aktualisierbarer Version des Pakets (laut Inventar): " + older + ".");
            pv.Add("Zurueck: acmp_job_restore mit der Sicherung (setzt Ring und Uebergang zurueck), solange niemand den Ring inzwischen geaendert hat. Clients, die die Version schon installiert haben, behalten sie.");
            plan["vorschau"] = pv;
            plan["jobs"] = jobs;
            return plan;
        }
    }

    // ---------- Schreiben ----------
    JObject ExecMswRing(JObject plan, string requester)
    {
        string rid = (string)plan["revisionId"];
        int ring0 = (int)plan["ring"], mode0 = (int)plan["mode"], ring1 = (int)plan["newRing"], mode1 = (int)plan["newMode"];
        double now = DateTime.Now.ToOADate();
        string bf;
        using (var wc = new SqlConnection(_writeCs))
        {
            wc.Open();
            using (SqlTransaction tx = wc.BeginTransaction())
            {
                var q = TxCmd(wc, tx, "SELECT TestRing, TransitionMode, LastChangeDate, ItemState FROM SYS_TestRings WITH (UPDLOCK, HOLDLOCK) WHERE Id = @id AND ItemKind = " + MswKind);
                q.Parameters.AddWithValue("@id", G(rid));
                var b = new JObject();
                using (var r = q.ExecuteReader())
                {
                    if (!r.Read()) throw new Exception("Ring-Zeile von " + plan["name"] + " " + plan["version"] + " fehlt - nichts geschrieben.");
                    int ring = Convert.ToInt32(r.GetValue(0)), mode = Convert.ToInt32(r.GetValue(1));
                    if (ring != ring0 || mode != mode0)
                        throw new Exception(plan["name"] + " " + plan["version"] + " wurde seit der Planung geaendert (jetzt " + MswRingStateText(ring, mode) + ") - nichts geschrieben, bitte erneut aufrufen.");
                    var before = new JObject(); before["testRing"] = ring; before["transitionMode"] = mode; before["lastChangeDate"] = r.GetDouble(2); before["itemState"] = Convert.ToInt32(r.GetValue(3));
                    b["vorher"] = before;
                }
                var after = new JObject(); after["testRing"] = ring1; after["transitionMode"] = mode1; after["lastChangeDate"] = ring1 != ring0 ? now : (double)b["vorher"]["lastChangeDate"];
                b["kind"] = "mswring"; b["tool"] = "acmp_msw_ring"; b["von"] = requester; b["zeit"] = DateTime.Now.ToString("s"); b["jobId"] = rid;
                b["action"] = plan["action"]; b["packageId"] = plan["packageId"]; b["name"] = plan["name"]; b["version"] = plan["version"];
                b["target"] = (string)plan["name"] + " " + (string)plan["version"]; b["nachher"] = after;
                bf = Path.GetFileName(SaveBackup(b, "mswring", rid));
                var u = TxCmd(wc, tx, ring1 != ring0
                    ? "UPDATE SYS_TestRings SET TestRing = @r1, TransitionMode = @m1, LastChangeDate = @now WHERE Id = @id AND ItemKind = " + MswKind + " AND TestRing = @r0 AND TransitionMode = @m0"
                    : "UPDATE SYS_TestRings SET TransitionMode = @m1 WHERE Id = @id AND ItemKind = " + MswKind + " AND TestRing = @r0 AND TransitionMode = @m0");
                u.Parameters.AddWithValue("@id", G(rid)); u.Parameters.AddWithValue("@r0", ring0); u.Parameters.AddWithValue("@m0", (byte)mode0);
                u.Parameters.AddWithValue("@r1", ring1); u.Parameters.AddWithValue("@m1", (byte)mode1);
                if (ring1 != ring0) u.Parameters.AddWithValue("@now", now);
                if (u.ExecuteNonQuery() != 1) throw new Exception("UPDATE hat nicht genau eine Zeile geaendert - zurueckgerollt, nichts geschrieben.");
                tx.Commit();
            }
        }
        string check = MswRingCheck(rid, ring1, mode1);
        _log("acmp_msw_ring (" + plan["action"] + ") von " + requester + ": " + plan["name"] + " " + plan["version"] + " " + MswRingStateText(ring0, mode0) + " -> " + MswRingStateText(ring1, mode1) +
             ", Sicherung " + bf + (check == "ok" ? "" : ", KONTROLLE WEICHT AB: " + check));
        var res = new JObject();
        res["ok"] = check == "ok";
        res["aktion"] = MswRingStateText(ring1, mode1);
        res["paket"] = plan["name"]; res["version"] = plan["version"]; res["vorher"] = MswRingStateText(ring0, mode0);
        res["kontrolle"] = check;
        res["sicherung"] = bf;
        res["hinweis"] = "Wirkt sofort fuer die Jobs des Pakets (Stand: acmp_msw_package). Agents holen die Version bei der naechsten Startbedingung ihres Jobs.";
        res["zurueck"] = "acmp_job_restore backup=" + bf;
        return res;
    }

    string MswRingCheck(string rid, int ring, int mode)
    {
        using (var rc = new SqlConnection(_readCs))
        {
            rc.Open();
            var q = Cmd(rc, "SELECT TestRing, TransitionMode FROM SYS_TestRings WHERE Id = @id AND ItemKind = " + MswKind);
            q.Parameters.AddWithValue("@id", G(rid));
            using (var r = q.ExecuteReader())
            {
                if (!r.Read()) return "Zeile fehlt";
                int rr = Convert.ToInt32(r.GetValue(0)), mm = Convert.ToInt32(r.GetValue(1));
                return rr == ring && mm == mode ? "ok" : "steht auf " + MswRingStateText(rr, mm);
            }
        }
    }

    // ---------- Ruecknahme (acmp_job_restore) ----------
    JObject PlanRestoreMswRing(JObject b, string name)
    {
        string rid = (string)b["jobId"];
        JObject before = b["vorher"] as JObject, after = b["nachher"] as JObject;
        if (rid == null || before == null || after == null) throw new Exception("Sicherung " + name + " ist unvollstaendig (vorher/nachher fehlen).");
        int ring, mode; double lc;
        using (var c = new SqlConnection(_readCs))
        {
            c.Open();
            var q = Cmd(c, "SELECT TestRing, TransitionMode, LastChangeDate FROM SYS_TestRings WHERE Id = @id AND ItemKind = " + MswKind);
            q.Parameters.AddWithValue("@id", G(rid));
            using (var r = q.ExecuteReader())
            {
                if (!r.Read()) throw new Exception("Ring-Zeile von " + b["target"] + " gibt es nicht mehr - nichts zurueckzusetzen.");
                ring = Convert.ToInt32(r.GetValue(0)); mode = Convert.ToInt32(r.GetValue(1)); lc = r.GetDouble(2);
            }
        }
        if (ring != (int)after["testRing"] || mode != (int)after["transitionMode"])
            throw new Exception(b["target"] + " steht inzwischen auf " + MswRingStateText(ring, mode) + " (nach dem Tool: " + MswRingStateText((int)after["testRing"], (int)after["transitionMode"]) +
                ") - jemand hat den Ring geaendert, Sicherung nicht mehr anwendbar. Mit acmp_msw_ring neu setzen.");
        var plan = new JObject();
        plan["action"] = "restore_mswring"; plan["backup"] = name; plan["kind"] = "mswring"; plan["jobId"] = rid; plan["revisionId"] = rid;
        plan["name"] = b["name"]; plan["version"] = b["version"];
        plan["ring"] = ring; plan["mode"] = mode; plan["lastChange"] = lc;
        plan["newRing"] = before["testRing"]; plan["newMode"] = before["transitionMode"]; plan["newLastChange"] = before["lastChangeDate"];
        var pv = new JArray();
        pv.Add("Ring ZURUECKSETZEN aus " + name + ": " + b["target"] + " " + MswRingStateText(ring, mode) + " -> " + MswRingStateText((int)before["testRing"], (int)before["transitionMode"]) +
               " (LastChangeDate wie vorher). Wirkt sofort fuer die Jobs des Pakets.");
        plan["vorschau"] = pv;
        return plan;
    }

    JObject ExecRestoreMswRing(JObject plan, string requester)
    {
        string rid = (string)plan["revisionId"];
        int ring0 = (int)plan["ring"], mode0 = (int)plan["mode"], ring1 = (int)plan["newRing"], mode1 = (int)plan["newMode"];
        using (var wc = new SqlConnection(_writeCs))
        {
            wc.Open();
            using (SqlTransaction tx = wc.BeginTransaction())
            {
                var u = TxCmd(wc, tx, "UPDATE SYS_TestRings SET TestRing = @r1, TransitionMode = @m1, LastChangeDate = @lc WHERE Id = @id AND ItemKind = " + MswKind + " AND TestRing = @r0 AND TransitionMode = @m0");
                u.Parameters.AddWithValue("@id", G(rid)); u.Parameters.AddWithValue("@r0", ring0); u.Parameters.AddWithValue("@m0", (byte)mode0);
                u.Parameters.AddWithValue("@r1", ring1); u.Parameters.AddWithValue("@m1", (byte)mode1); u.Parameters.AddWithValue("@lc", (double)plan["newLastChange"]);
                if (u.ExecuteNonQuery() != 1) throw new Exception("UPDATE hat nicht genau eine Zeile geaendert (Ring inzwischen geaendert?) - zurueckgerollt, nichts geschrieben.");
                tx.Commit();
            }
        }
        string check = MswRingCheck(rid, ring1, mode1);
        _log("acmp_job_restore (mswring) von " + requester + ": " + plan["name"] + " " + plan["version"] + " -> " + MswRingStateText(ring1, mode1) + " aus " + plan["backup"]);
        var res = new JObject();
        res["ok"] = check == "ok"; res["aktion"] = "Ring zurueckgesetzt"; res["paket"] = plan["name"]; res["version"] = plan["version"];
        res["jetzt"] = MswRingStateText(ring1, mode1); res["kontrolle"] = check; res["sicherung"] = plan["backup"];
        return res;
    }

    // ---------- Vorpruefung ----------
    internal bool MswRingPreflight(SqlConnection rc, SqlConnection wc, JArray checks)
    {
        string cols = Scalar(rc, "SELECT STUFF((SELECT ',' + COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'SYS_TestRings' ORDER BY COLUMN_NAME FOR XML PATH('')), 1, 1, '')");
        string trg = Scalar(rc, "SELECT STUFF((SELECT ',' + t.name FROM sys.triggers t WHERE t.parent_id = OBJECT_ID('dbo.SYS_TestRings') FOR XML PATH('')), 1, 1, '')");
        bool colsOk = cols == MswRingCols, trgOk = string.IsNullOrEmpty(trg);
        bool sel = HasPerm(wc, "dbo.SYS_TestRings", "SELECT", null);
        bool upd = HasPerm(wc, "dbo.SYS_TestRings", "UPDATE", "TestRing") && HasPerm(wc, "dbo.SYS_TestRings", "UPDATE", "TransitionMode") && HasPerm(wc, "dbo.SYS_TestRings", "UPDATE", "LastChangeDate");
        bool ok = colsOk && trgOk && sel && upd;
        Add(checks, "MSW-Verteilungsring", ok ? "ok" : "warn", ok ? "SYS_TestRings wie am 08.12.2026, ohne Trigger; SELECT und UPDATE(TestRing, TransitionMode, LastChangeDate) vorhanden"
            : (colsOk ? "" : "Spalten abweichend (" + (cols ?? "keine") + "); ") + (trgOk ? "" : "unbekannte Trigger (" + trg + "); ") +
              (sel && upd ? "" : "Rechte fehlen (SELECT/UPDATE(TestRing, TransitionMode, LastChangeDate) auf SYS_TestRings, grant-msw-writer.sql Abschnitt 4); ") + "acmp_msw_ring gesperrt");
        return ok;
    }
}
