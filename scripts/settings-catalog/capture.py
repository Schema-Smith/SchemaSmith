#!/usr/bin/env python3
# Copyright (c) SchemaSmith Contributors. Licensed under the SSCL v2.0.
"""
Captures the settings catalog (Schema/Settings/Catalog/*.json) from the engines themselves.

Each supported major of each engine is started (or, for SQL Server 2008 R2 to 2016, reached on the local instances at
127.0.0.1:14330-14333), asked for its own description of its settings, and stopped. Nothing is written by hand except
the SQL Server database options, which no catalog describes; their domains are the table in SQL_SERVER_OPTIONS below.

  python scripts/settings-catalog/capture.py                    # every engine, every version
  python scripts/settings-catalog/capture.py --only mysql:26    # recapture some, keep the rest of the file

What is read, per engine:
  PostgreSQL  pg_settings: vartype, unit, min_val, max_val, enumvals; context 'postmaster' needs a restart.
              Server Parameter: every setting not 'internal'. Database Parameter: the 'user' and 'superuser' ones.
  MySQL       performance_schema.variables_info MIN_VALUE/MAX_VALUE (8.0+); variables_metadata DATA_TYPE where the
              server has it. A variable is read-only (needs a restart) when SET GLOBAL to its own value is refused
              as read only, which is tried on the throwaway server. Database Option: the character sets and collations.
  MariaDB     information_schema.SYSTEM_VARIABLES: VARIABLE_TYPE, NUMERIC_MIN/MAX_VALUE, ENUM_VALUE_LIST, READ_ONLY.
  SQL Server  sys.configurations: minimum, maximum; is_dynamic 0 needs a restart. sys.database_scoped_configurations
              names (no domain is published). Database options: SQL_SERVER_OPTIONS, each kept where sys.databases has
              its column.
"""
import argparse
import json
import pathlib
import subprocess
import sys
import time

ROOT = pathlib.Path(__file__).resolve().parents[2]
OUT = ROOT / "Schema" / "Settings" / "Catalog"
PASSWORD = "aCa2d805-41E5@40c4!98e7#92F93zzxo176"
OLD_SQL_PASSWORD = "SchemaSmith!Old2026"

VERSIONS = {
    "postgresql": ["12", "13", "14", "15", "16", "17", "18", "19"],
    "mysql": ["5.7", "8.0", "8.4", "9.7", "26"],
    "mariadb": ["10.2", "10.3", "10.4", "10.5", "10.6", "11.4", "11.8", "12.3", "13.0", "13.1"],
    # 10-13 are the local instances, 14-17 containers.
    "sqlserver": ["10", "11", "12", "13", "14", "15", "16", "17"],
}
SQL_SERVER_IMAGES = {"14": "2017-latest", "15": "2019-latest", "16": "2022-latest", "17": "2025-latest"}
SQL_SERVER_LOCAL_PORTS = {"10": 14330, "11": 14331, "12": 14332, "13": 14333}

ON_OFF = ["ON", "OFF"]
# Name -> (sys.databases column, type, allowed words, minimum, maximum). The column decides the versions it exists in.
SQL_SERVER_OPTIONS = {
    "COMPATIBILITY_LEVEL": ("compatibility_level", "integer", None, None, None),
    "RECOVERY": ("recovery_model_desc", "enum", ["FULL", "BULK_LOGGED", "SIMPLE"], None, None),
    "READ_COMMITTED_SNAPSHOT": ("is_read_committed_snapshot_on", "enum", ON_OFF, None, None),
    "ALLOW_SNAPSHOT_ISOLATION": ("snapshot_isolation_state_desc", "enum", ON_OFF, None, None),
    "AUTO_CLOSE": ("is_auto_close_on", "enum", ON_OFF, None, None),
    "AUTO_SHRINK": ("is_auto_shrink_on", "enum", ON_OFF, None, None),
    "AUTO_CREATE_STATISTICS": ("is_auto_create_stats_on", "enum", ON_OFF, None, None),
    "AUTO_UPDATE_STATISTICS": ("is_auto_update_stats_on", "enum", ON_OFF, None, None),
    "AUTO_UPDATE_STATISTICS_ASYNC": ("is_auto_update_stats_async_on", "enum", ON_OFF, None, None),
    "PAGE_VERIFY": ("page_verify_option_desc", "enum", ["CHECKSUM", "TORN_PAGE_DETECTION", "NONE"], None, None),
    "TRUSTWORTHY": ("is_trustworthy_on", "enum", ON_OFF, None, None),
    "PARAMETERIZATION": ("is_parameterization_forced", "enum", ["SIMPLE", "FORCED"], None, None),
    "TARGET_RECOVERY_TIME": ("target_recovery_time_in_seconds", "integer", None, "0", "2147483647"),
    "DELAYED_DURABILITY": ("delayed_durability_desc", "enum", ["DISABLED", "ALLOWED", "FORCED"], None, None),
    "ANSI_NULLS": ("is_ansi_nulls_on", "enum", ON_OFF, None, None),
    "ANSI_PADDING": ("is_ansi_padding_on", "enum", ON_OFF, None, None),
    "ANSI_WARNINGS": ("is_ansi_warnings_on", "enum", ON_OFF, None, None),
    "ARITHABORT": ("is_arithabort_on", "enum", ON_OFF, None, None),
    "CONCAT_NULL_YIELDS_NULL": ("is_concat_null_yields_null_on", "enum", ON_OFF, None, None),
    "QUOTED_IDENTIFIER": ("is_quoted_identifier_on", "enum", ON_OFF, None, None),
    "NUMERIC_ROUNDABORT": ("is_numeric_roundabort_on", "enum", ON_OFF, None, None),
    "ACCELERATED_DATABASE_RECOVERY": ("is_accelerated_database_recovery_on", "enum", ON_OFF, None, None),
}
# The compatibility levels each major accepts.
SQL_SERVER_COMPAT = {"10": "80,90,100", "11": "90,100,110", "12": "100,110,120", "13": "100,110,120,130",
                     "14": "100,110,120,130,140", "15": "100,110,120,130,140,150",
                     "16": "100,110,120,130,140,150,160", "17": "100,110,120,130,140,150,160,170"}


def run(args, stdin=None, check=True):
    r = subprocess.run(args, input=stdin, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if check and r.returncode != 0:
        raise RuntimeError(f"{' '.join(args[:4])}...: {r.stderr.strip()[:500]}")
    return r


def rows(text):
    return [line.split("\t") for line in text.splitlines() if line.strip()]


def domain(type_=None, unit=None, minimum=None, maximum=None, values=None, restart=None):
    d = {"type": type_ or None, "unit": unit or None, "min": minimum if minimum not in ("", None) else None,
         "max": maximum if maximum not in ("", None) else None, "values": values or None, "restart": restart}
    return {k: v for k, v in d.items() if v is not None}


# ---- containers ----------------------------------------------------------------------------------------------------

class Container:
    def __init__(self, name, image, env, port_inside, ready_cmd):
        self.name, self.image, self.env, self.port_inside, self.ready_cmd = name, image, env, port_inside, ready_cmd

    def __enter__(self):
        run(["docker", "rm", "-fv", self.name], check=False)
        args = ["docker", "run", "-d", "--name", self.name, "--memory", "3g", "--memory-swap", "3g"]
        for k, v in self.env.items():
            args += ["-e", f"{k}={v}"]
        run(args + [self.image])
        for _ in range(90):
            if run(["docker", "exec", self.name, "sh", "-c", self.ready_cmd], check=False).returncode == 0:
                return self
            time.sleep(2)
        raise RuntimeError(f"{self.image} never became ready")

    def __exit__(self, *exc):
        run(["docker", "rm", "-fv", self.name], check=False)

    def sh(self, command, stdin=None, check=True):
        return run(["docker", "exec", "-i", self.name, "sh", "-c", command], stdin=stdin, check=check)


# ---- PostgreSQL ----------------------------------------------------------------------------------------------------

def capture_postgresql(version):
    env = {"POSTGRES_PASSWORD": PASSWORD}
    with Container(f"catalog-pg-{version}", f"postgres:{version}", env, 5432, "pg_isready -U postgres") as c:
        time.sleep(3)
        out = c.sh("psql -U postgres -At -F \"$(printf '\\t')\" -c \"SELECT name, vartype, COALESCE(unit,''), COALESCE(min_val,''), "
                   "COALESCE(max_val,''), COALESCE(array_to_string(enumvals, '|'),''), context FROM pg_settings ORDER BY name\"").stdout
        exact = c.sh("psql -U postgres -At -c 'SHOW server_version'").stdout.split()[0]
    server, database = {}, {}
    for name, vartype, unit, mn, mx, enums, context in rows(out):
        if context == "internal":
            continue
        d = domain(vartype, unit, mn, mx, enums.split("|") if enums else None, context == "postmaster")
        server[name] = d
        if context in ("user", "superuser"):
            database[name] = d
    return {("Server", "Parameter"): server, ("Database", "Parameter"): database, DETAIL: exact}


# ---- MySQL and MariaDB ---------------------------------------------------------------------------------------------

def mysql_container(engine, version):
    client = "mariadb" if engine == "mariadb" else "mysql"
    env = {"MYSQL_ROOT_PASSWORD": PASSWORD}
    ready = (f"(command -v mariadb-admin >/dev/null && mariadb-admin ping -h 127.0.0.1 -uroot -p'{PASSWORD}') || "
             f"mysqladmin ping -h 127.0.0.1 -uroot -p'{PASSWORD}'")
    return Container(f"catalog-{engine}-{version}", f"{engine}:{version}", env, 3306, ready), client


def mysql_query(c, client, sql, check=True):
    cli = f"command -v {client} >/dev/null && echo {client} || echo mysql"
    return c.sh(f"$({cli}) -h 127.0.0.1 -uroot -p'{PASSWORD}' -N -B --force", stdin=sql, check=check)


def capture_mysql(engine, version):
    container, client = mysql_container(engine, version)
    with container as c:
        time.sleep(5)
        charsets = [r[0] for r in rows(mysql_query(c, client, "SELECT CHARACTER_SET_NAME FROM information_schema.CHARACTER_SETS ORDER BY 1;").stdout)]
        collations = [r[0] for r in rows(mysql_query(c, client, "SELECT COLLATION_NAME FROM information_schema.COLLATIONS ORDER BY 1;").stdout)]
        # MariaDB 10.10+ lists a collation shared by several character sets once, by its short name (uca1400_ai_ci); the
        # name a database declares and reports carries the set (utf8mb4_uca1400_ai_ci). Older versions have no such column.
        full = mysql_query(c, client, "SELECT FULL_COLLATION_NAME FROM information_schema.COLLATION_CHARACTER_SET_APPLICABILITY;", check=False)
        if engine == "mariadb" and full.returncode == 0:
            collations = sorted(set(collations) | {r[0] for r in rows(full.stdout)})
        exact = rows(mysql_query(c, client, "SELECT VERSION();").stdout)[0][0]
        server = {}
        if engine == "mariadb":
            out = mysql_query(c, client, "SELECT VARIABLE_NAME, VARIABLE_TYPE, COALESCE(NUMERIC_MIN_VALUE,''), COALESCE(NUMERIC_MAX_VALUE,''), "
                                         "COALESCE(ENUM_VALUE_LIST,''), READ_ONLY FROM information_schema.SYSTEM_VARIABLES "
                                         "WHERE VARIABLE_SCOPE <> 'SESSION ONLY' ORDER BY 1;").stdout
            for name, vtype, mn, mx, enums, read_only in rows(out):
                server[name.lower()] = domain(vtype.lower(), None, mn, mx, enums.split(",") if enums else None, read_only == "YES")
        else:
            names = [r[0].lower() for r in rows(mysql_query(c, client, "SHOW GLOBAL VARIABLES;").stdout)]
            ranges = {}
            out = mysql_query(c, client, "SELECT VARIABLE_NAME, COALESCE(MIN_VALUE,''), COALESCE(MAX_VALUE,'') FROM performance_schema.variables_info;", check=False)
            if out.returncode == 0:
                ranges = {r[0].lower(): (r[1], r[2]) for r in rows(out.stdout)}
            types = {}
            out = mysql_query(c, client, "SELECT VARIABLE_NAME, DATA_TYPE FROM performance_schema.variables_metadata;", check=False)
            if out.returncode == 0:
                types = {r[0].lower(): r[1].lower() for r in rows(out.stdout)}
            # Read-only: SET GLOBAL to its own value is refused as read only. Harmless on this throwaway server.
            probe = "".join(f"SET GLOBAL `{n}` = @@GLOBAL.`{n}`;\n" for n in names)
            refused = mysql_query(c, client, probe, check=False).stderr
            read_only = {n for n in names if f"'{n}' is a read only variable" in refused.lower()}
            for n in names:
                mn, mx = ranges.get(n, ("", ""))
                # variables_info reports 0/0 for a variable with no numeric range.
                if mn == "0" and mx == "0":
                    mn = mx = ""
                server[n] = domain(types.get(n), None, mn, mx, None, n in read_only)
        database = {"CHARACTER SET": domain("enum", values=charsets), "COLLATE": domain("enum", values=collations)}
    return {("Server", "Variable"): server, ("Database", "Option"): database, DETAIL: exact}


# ---- SQL Server ----------------------------------------------------------------------------------------------------

def sqlcmd(port, password, query):
    out = run(["sqlcmd", "-S", f"127.0.0.1,{port}", "-U", "sa", "-P", password, "-C", "-h", "-1", "-W", "-s", "\t", "-Q",
               "SET NOCOUNT ON; " + query]).stdout
    return rows(out)


def capture_sqlserver_at(port, password, major):
    server = {}
    for name, mn, mx, dynamic in sqlcmd(port, password, "SELECT name, CAST(minimum AS NVARCHAR(30)), CAST(maximum AS NVARCHAR(30)), "
                                                      "CAST(is_dynamic AS INT) FROM sys.configurations ORDER BY name"):
        server[name] = domain("integer", None, mn, mx, None, dynamic == "0")
    database = {}
    if int(major) >= 13:
        for (name,) in sqlcmd(port, password, "SELECT name FROM sys.database_scoped_configurations ORDER BY name"):
            database[("ScopedConfiguration", name.upper())] = domain()
    columns = {r[0] for r in sqlcmd(port, password, "SELECT name FROM sys.all_columns WHERE object_id = OBJECT_ID('sys.databases')")}
    for option, (column, type_, values, mn, mx) in SQL_SERVER_OPTIONS.items():
        if column not in columns:
            continue
        if option == "COMPATIBILITY_LEVEL":
            values = SQL_SERVER_COMPAT[major].split(",")
        database[("Option", option)] = domain(type_, None, mn, mx, values, False)
    exact = sqlcmd(port, password, "SELECT CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(30))")[0][0]
    result = {("Server", "Configuration"): server, ("Database", "ScopedConfiguration"): {}, ("Database", "Option"): {}, DETAIL: exact}
    for (kind, name), d in database.items():
        result[("Database", kind)][name] = d
    return result


def capture_sqlserver(major):
    if major in SQL_SERVER_LOCAL_PORTS:
        return capture_sqlserver_at(SQL_SERVER_LOCAL_PORTS[major], OLD_SQL_PASSWORD, major)
    image = f"mcr.microsoft.com/mssql/server:{SQL_SERVER_IMAGES[major]}"
    name = f"catalog-mssql-{major}"
    run(["docker", "rm", "-fv", name], check=False)
    # SQL Server 2019 can size itself from the host, not the cap, and be killed for it: its own limit stays under the cap.
    run(["docker", "run", "-d", "--name", name, "--memory", "4g", "--memory-swap", "4g", "-e", "MSSQL_MEMORY_LIMIT_MB=3072", "-e", "ACCEPT_EULA=Y",
         "-e", f"MSSQL_SA_PASSWORD={PASSWORD}", "-p", "14399:1433", image])
    try:
        for _ in range(90):
            if run(["sqlcmd", "-S", "127.0.0.1,14399", "-U", "sa", "-P", PASSWORD, "-C", "-Q", "SELECT 1"], check=False).returncode == 0:
                break
            time.sleep(2)
        return capture_sqlserver_at(14399, PASSWORD, major)
    finally:
        run(["docker", "rm", "-fv", name], check=False)


# ---- merge ---------------------------------------------------------------------------------------------------------

# The exact server a version was captured from, so a live check compares only like with like.
DETAIL = "_exact"
ENGINE_NAMES = {"postgresql": "PostgreSQL", "mysql": "MySQL", "mariadb": "MariaDB", "sqlserver": "SqlServer"}


def capture(engine, version):
    if engine == "postgresql":
        return capture_postgresql(version)
    if engine in ("mysql", "mariadb"):
        return capture_mysql(engine, version)
    return capture_sqlserver(version)


def load(engine):
    path = OUT / f"{engine}.json"
    if not path.exists():
        return {}
    data = json.loads(path.read_text(encoding="utf-8"))
    per_version = {v: {DETAIL: exact} for v, exact in data.get("exact", {}).items()}
    for kind in data["kinds"]:
        for s in kind["settings"]:
            for d in s["domains"]:
                body = {k: v for k, v in d.items() if k != "versions"}
                for v in d["versions"]:
                    per_version.setdefault(v, {}).setdefault((kind["scope"], kind["kind"]), {})[s["name"]] = body
    return per_version


def write(engine, per_version):
    versions = [v for v in VERSIONS[engine] if v in per_version]
    kinds = sorted({k for v in versions for k in per_version[v] if k != DETAIL})
    out_kinds = []
    for scope, kind in kinds:
        names = sorted({n for v in versions for n in per_version[v].get((scope, kind), {})}, key=str.lower)
        settings = []
        for n in names:
            groups = []
            for v in versions:
                d = per_version[v].get((scope, kind), {}).get(n)
                if d is None:
                    continue
                if groups and groups[-1][1] == d:
                    groups[-1][0].append(v)
                else:
                    groups.append(([v], d))
            settings.append({"name": n, "domains": [dict({"versions": g[0]}, **g[1]) for g in groups]})
        out_kinds.append({"scope": scope, "kind": kind, "settings": settings})
    OUT.mkdir(parents=True, exist_ok=True)
    doc = {"engine": ENGINE_NAMES[engine], "versions": versions,
           "exact": {v: per_version[v][DETAIL] for v in versions if DETAIL in per_version[v]}, "kinds": out_kinds}
    (OUT / f"{engine}.json").write_text(json.dumps(doc, indent=1, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--only", help="engine:version,... to recapture; the other versions in the file are kept")
    args = parser.parse_args()
    wanted = {}
    if args.only:
        for item in args.only.split(","):
            engine, version = item.split(":")
            wanted.setdefault(engine, []).append(version)
    else:
        wanted = {e: list(v) for e, v in VERSIONS.items()}
    for engine, versions in wanted.items():
        per_version = load(engine)
        for version in versions:
            print(f"{engine} {version} ...", flush=True)
            per_version[version] = capture(engine, version)
            counts = ", ".join(f"{k[0]} {k[1]} {len(v)}" for k, v in sorted((k, v) for k, v in per_version[version].items() if k != DETAIL))
            counts += f" ({per_version[version][DETAIL]})"
            print(f"  {counts}", flush=True)
        write(engine, per_version)
    return 0


if __name__ == "__main__":
    sys.exit(main())
