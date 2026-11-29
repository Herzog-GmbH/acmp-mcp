// AcmpDb: read-only Zugriff auf die ACMP-SQL-DB fuer kuratierte Report-Tools.
// Nur parametrisierte SELECTs gegen unbedenkliche Tabellen (keine Secret-/Key-Tabellen).
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

class AcmpDb
{
    readonly string _cs;
    public AcmpDb(string connectionString) { _cs = connectionString; }
    public bool Enabled { get { return !string.IsNullOrEmpty(_cs); } }

    JArray Query(string sql, params SqlParameter[] pars) { return Run(false, sql, pars); }

    // Fuer eigene Tools (db-tools.local.json): in einer Transaktion, die danach immer zurueckgerollt wird.
    // Was die Pruefung uebersieht und der Login doch schreiben duerfte, bleibt so ohne Wirkung.
    JArray QueryRolledBack(string sql, params SqlParameter[] pars) { return Run(true, sql, pars); }

    JArray Run(bool rollback, string sql, SqlParameter[] pars)
    {
        var arr = new JArray();
        using (var c = new SqlConnection(_cs))
        {
            c.Open();
            SqlTransaction tx = rollback ? c.BeginTransaction() : null;
            try
            {
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = sql; cmd.CommandTimeout = 30; cmd.Transaction = tx;
                    if (pars != null && pars.Length > 0) cmd.Parameters.AddRange(pars);
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            var o = new JObject();
                            for (int i = 0; i < r.FieldCount; i++)
                            {
                                object v = r.GetValue(i);
                                o[r.GetName(i)] = (v == null || v is DBNull) ? (JToken)JValue.CreateNull() : new JValue(v.ToString());
                            }
                            arr.Add(o);
                        }
                    }
                }
            }
            finally
            {
                if (tx != null) { try { tx.Rollback(); } catch { } tx.Dispose(); }
            }
        }
        return arr;
    }

    // Akzeptiert ClientId-GUID ODER Computername; gibt die ClientId-GUID als String zurueck (oder null).
    public string ResolveClient(string client)
    {
        if (string.IsNullOrEmpty(client)) return null;
        Guid g;
        if (Guid.TryParse(client.Trim('{', '}'), out g)) return g.ToString();
        var arr = Query("SELECT TOP 1 CLIENTID FROM CLT_CLIENTS_TABLE WHERE COMPUTERNAME=@n AND IsRetired=0",
                        new SqlParameter("@n", client));
        if (arr.Count > 0) return (string)arr[0]["CLIENTID"];
        return null;
    }

    // Reverse: ClientId-GUID -> Computername (oder null). Fuer lesbare Freigabe-Beschreibungen.
    public string ClientName(string guid)
    {
        if (string.IsNullOrEmpty(guid)) return null;
        Guid g;
        if (!Guid.TryParse(guid.Trim('{', '}'), out g)) return null;
        var arr = Query("SELECT TOP 1 COMPUTERNAME FROM CLT_CLIENTS_TABLE WHERE CLIENTID=@id", new SqlParameter("@id", g));
        if (arr.Count > 0) return (string)arr[0]["COMPUTERNAME"];
        return null;
    }

    // Reverse: ClientId-GUID -> letzter angemeldeter Benutzer (oder null).
    public string LastUser(string guid)
    {
        if (string.IsNullOrEmpty(guid)) return null;
        Guid g;
        if (!Guid.TryParse(guid.Trim('{', '}'), out g)) return null;
        var arr = Query("SELECT TOP 1 LASTLOGGEDONUSER FROM CLT_OPERATINGSYSTEM WHERE CLIENTID=@id", new SqlParameter("@id", g));
        if (arr.Count > 0 && arr[0]["LASTLOGGEDONUSER"] != null && arr[0]["LASTLOGGEDONUSER"].Type != JTokenType.Null)
        {
            string u = (string)arr[0]["LASTLOGGEDONUSER"];
            return string.IsNullOrEmpty(u) ? null : u;
        }
        return null;
    }

    public JArray OutdatedSoftware(string clientGuid)
    {
        if (clientGuid != null)
            return Query(
                "SELECT cat.Name AS Software, msw.VersionString AS Installiert, latest.DisplayVersion AS Verfuegbar " +
                "FROM CLT_SW_ManagedSoftware msw JOIN SYS_ManagedSoftware_Catalog cat ON cat.Id=msw.SoftwareId " +
                "OUTER APPLY (SELECT TOP 1 v.VersionId, v.DisplayVersion FROM SYS_ManagedSoftware_Versions v " +
                "  WHERE v.SoftwareId=msw.SoftwareId ORDER BY v.Version DESC, v.Revision DESC) latest " +
                "WHERE msw.ClientId=@cid AND msw.VersionId<>latest.VersionId ORDER BY cat.Name",
                new SqlParameter("@cid", new Guid(clientGuid)));
        return Query(
            "SELECT cat.Name AS Software, COUNT(*) AS VeralteteClients " +
            "FROM CLT_SW_ManagedSoftware msw JOIN SYS_ManagedSoftware_Catalog cat ON cat.Id=msw.SoftwareId " +
            "OUTER APPLY (SELECT TOP 1 v.VersionId FROM SYS_ManagedSoftware_Versions v " +
            "  WHERE v.SoftwareId=msw.SoftwareId ORDER BY v.Version DESC, v.Revision DESC) latest " +
            "WHERE msw.VersionId<>latest.VersionId GROUP BY cat.Name ORDER BY COUNT(*) DESC");
    }

    public JArray MissingUpdates(string clientGuid)
    {
        return Query(
            "SELECT loc.Name AS Update_Titel, u.Severity, u.KBId " +
            "FROM CLT_Wum_NotInstalledUpdates niu JOIN Sys_Wum_Updates u ON u.Id=niu.UpdateId " +
            "LEFT JOIN SYS_Wum_Updates_Localization loc ON loc.Id=niu.UpdateId " +
            "WHERE niu.ClientId=@cid AND u.IsSuperseded=0 AND u.IsDeclined=0 AND u.IsExpired=0 " +
            "ORDER BY u.Severity DESC, loc.Name",
            new SqlParameter("@cid", new Guid(clientGuid)));
    }

    // Eine Zeile je Client und Software, hoechstens 'top' Zeilen.
    public JArray SoftwareSearch(string name, int top)
    {
        return Query(
            "SELECT TOP (@top) cl.COMPUTERNAME AS Client, cl.COMPUTERDOMAIN AS Domaene, sw.NAME AS Software, sw.VERSION AS Version " +
            "FROM CLT_SW_SETUP css JOIN SYS_SW_SETUP sw ON sw.SWSETUPID=css.SWSETUPID " +
            "JOIN CLT_CLIENTS_TABLE cl ON cl.CLIENTID=css.CLIENTID " +
            "WHERE sw.NAME LIKE @n AND cl.IsRetired=0 ORDER BY sw.NAME, cl.COMPUTERNAME",
            new SqlParameter("@n", "%" + name + "%"), new SqlParameter("@top", top));
    }

    // Eine Zeile je Software-Name: Anzahl Clients, Versionen mit Anzahl und alle Rechnernamen in einer Zeile.
    // nvarchar(max) im STRING_AGG, sonst bricht SQL Server bei mehr als 8000 Bytes ab (ab ca. 600 Rechnernamen).
    public JArray SoftwareSearchSummary(string name, int top)
    {
        return Query(
            "WITH t AS (SELECT DISTINCT sw.NAME AS Software, ISNULL(NULLIF(sw.VERSION, ''), '(ohne)') AS Version, cl.CLIENTID, cl.COMPUTERNAME " +
            "  FROM CLT_SW_SETUP css JOIN SYS_SW_SETUP sw ON sw.SWSETUPID=css.SWSETUPID " +
            "  JOIN CLT_CLIENTS_TABLE cl ON cl.CLIENTID=css.CLIENTID " +
            "  WHERE sw.NAME LIKE @n AND cl.IsRetired=0), " +
            "s AS (SELECT Software, COUNT(DISTINCT CLIENTID) AS Anzahl FROM t GROUP BY Software), " +
            "v AS (SELECT Software, Version, COUNT(DISTINCT CLIENTID) AS n FROM t GROUP BY Software, Version), " +
            "c AS (SELECT DISTINCT Software, COMPUTERNAME FROM t) " +
            "SELECT TOP (@top) s.Software, s.Anzahl AS Clients_Anzahl, vv.Versionen, cc.Clients " +
            "FROM s " +
            "CROSS APPLY (SELECT STRING_AGG(CAST(v.Version + ' (' + CAST(v.n AS varchar(10)) + ')' AS nvarchar(max)), ', ') " +
            "  WITHIN GROUP (ORDER BY v.n DESC, v.Version) AS Versionen FROM v WHERE v.Software = s.Software) vv " +
            "CROSS APPLY (SELECT STRING_AGG(CAST(c.COMPUTERNAME AS nvarchar(max)), ', ') " +
            "  WITHIN GROUP (ORDER BY c.COMPUTERNAME) AS Clients FROM c WHERE c.Software = s.Software) cc " +
            "ORDER BY s.Software",
            new SqlParameter("@n", "%" + name + "%"), new SqlParameter("@top", top));
    }

    // Eigene DB-Tools (db-tools.local.json) duerfen nur lesen. Drei Schichten: Der Report-Login hat ohnehin nur db_datareader;
    // diese Pruefung lehnt beim Laden alles ab, was nach Schreiben aussieht (faengt z.B. eine falsch gesetzte Verbindung mit dem
    // Schreib-Login des CC-Writers ab); und RunTool fuehrt eigene Tools in einer Transaktion aus, die immer zurueckgerollt wird.
    // Rueckgabe: null = in Ordnung, sonst der Grund.
    static readonly string[] ForbiddenSqlWords = {
        "INSERT", "UPDATE", "DELETE", "MERGE", "EXEC", "EXECUTE", "DROP", "ALTER", "CREATE", "GRANT", "REVOKE", "DENY",
        "TRUNCATE", "BACKUP", "RESTORE", "DBCC", "SHUTDOWN", "KILL", "USE", "BULK", "OPENROWSET", "OPENQUERY", "OPENDATASOURCE",
        "INTO", "WRITETEXT", "UPDATETEXT", "COMMIT", "ROLLBACK", "SAVE" };
    public static string CheckReadOnlySql(string sql)
    {
        if (string.IsNullOrEmpty(sql) || sql.Trim().Length == 0) return "sql fehlt";
        // Zeichenketten, Zeilenkommentare und Namen in [..] bzw. ".." (mit Escape ]] bzw. "") entfernen, damit z.B.
        // LIKE '%Windows Update%' oder [Update] nicht als UPDATE zaehlt. Block-Kommentare /* */ sind nicht erlaubt:
        // SQL Server verschachtelt sie, eine Regex nicht - so liesse sich ein Befehl verstecken.
        bool block = false;
        string s = System.Text.RegularExpressions.Regex.Replace(sql, @"'(?:[^']|'')*'|--[^\r\n]*|/\*|\[(?:[^\]]|\]\])*\]|""(?:[^""]|"""")*""",
            m => { if (m.Value == "/*") { block = true; return " "; } return m.Value.StartsWith("--") ? " " : " x "; });
        if (block) return "Block-Kommentare /* */ sind nicht erlaubt (-- geht)";
        s = s.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(s, @"^(SELECT|WITH)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "muss mit SELECT oder WITH beginnen";
        if (s.TrimEnd(';', ' ', '\t', '\r', '\n').IndexOf(';') >= 0) return "nur eine Anweisung erlaubt (kein ';' in der Mitte)";
        foreach (string w in ForbiddenSqlWords)
            if (System.Text.RegularExpressions.Regex.IsMatch(s, @"\b" + w + @"\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return "enthaelt " + w + " (nur lesende Abfragen erlaubt)";
        return null;
    }

    // Generisch: fuehrt ein per JSON definiertes Report-Tool aus (parametrisiert).
    // def: { sql, args:[{name, required, kind(client|int|string), default?}] }; kind=client wird Computername->GUID aufgeloest.
    public JArray RunTool(JObject def, JObject args)
    {
        string sql = (string)def["sql"];
        var pars = new List<SqlParameter>();
        JArray argDefs = def["args"] as JArray;
        if (argDefs != null)
            foreach (JObject ad in argDefs)
            {
                string an = (string)ad["name"];
                string kind = (string)ad["kind"];
                bool req = ad["required"] != null && (bool)ad["required"];
                string def0 = ad["default"] != null ? (string)ad["default"] : null;
                JToken tok = args != null ? args[an] : null;
                bool has = tok != null && tok.Type != JTokenType.Null && !(tok.Type == JTokenType.String && string.IsNullOrEmpty((string)tok));
                if (kind == "client")
                {
                    object val = DBNull.Value;
                    if (has) { string g = ResolveClient((string)tok); if (g == null) throw new Exception("Client nicht gefunden: " + (string)tok); val = new Guid(g); }
                    else if (req) throw new Exception("Parameter '" + an + "' fehlt.");
                    pars.Add(new SqlParameter("@" + an, val));
                }
                else if (kind == "int")
                {
                    int iv;
                    if (has && int.TryParse(tok.ToString(), out iv)) pars.Add(new SqlParameter("@" + an, iv));
                    else if (def0 != null && int.TryParse(def0, out iv)) pars.Add(new SqlParameter("@" + an, iv));
                    else if (req) throw new Exception("Parameter '" + an + "' (Zahl) fehlt.");
                    // typisiert, sonst kommt NULL als nvarchar an und z.B. "-@days" scheitert ("nvarchar ist fuer den minus-Operator ungueltig")
                    else pars.Add(new SqlParameter("@" + an, System.Data.SqlDbType.Int) { Value = DBNull.Value });
                }
                else
                {
                    if (has) pars.Add(new SqlParameter("@" + an, (string)tok));
                    else if (def0 != null) pars.Add(new SqlParameter("@" + an, def0));
                    else if (req) throw new Exception("Parameter '" + an + "' fehlt.");
                    else pars.Add(new SqlParameter("@" + an, DBNull.Value));
                }
            }
        bool own = def["_local"] != null && def["_local"].Type == JTokenType.Boolean && (bool)def["_local"];
        return own ? QueryRolledBack(sql, pars.ToArray()) : Query(sql, pars.ToArray());
    }
}
