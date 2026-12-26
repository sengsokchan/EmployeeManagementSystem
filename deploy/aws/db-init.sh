#!/bin/bash
# Creates HrLocal with the schema, the demo accounts and sample data.
# If HrLocal already exists it is left exactly as it is.
set -euo pipefail
export SQLCMDPASSWORD="$SA_PASSWORD"
sql() { /opt/mssql-tools18/bin/sqlcmd -S sqlserver -U sa -C -I -b "$@"; }

state=$(sql -h -1 -W -Q "SET NOCOUNT ON; SELECT CASE WHEN DB_ID('HrLocal') IS NULL THEN 'missing' ELSE 'exists' END" | tr -d '\r\n ')
if [ "$state" = exists ]; then
    echo "HrLocal already exists: nothing to do."
    exit 0
fi

# Build under a temporary name and rename at the end, so a failure halfway never looks like a finished database.
build="HrLocal_build_$(date +%s)"
sql -Q "CREATE DATABASE $build"
sql -d "$build" -i /init/schema.sql
sql -d "$build" -i /init/seed.sql
sql -d "$build" -i /init/demo-staff2.sql

# The generated script refuses to run outside a database called HrLocal; this copy targets the temporary name.
sed "s/DB_NAME() <> 'HrLocal'/DB_NAME() <> '$build'/" /init/sample-data.sql > /tmp/sample-data.sql
sql -d "$build" -i /tmp/sample-data.sql > /tmp/sample-data.log || { tail -n 20 /tmp/sample-data.log; exit 1; }
tail -n 1 /tmp/sample-data.log

sql -Q "ALTER DATABASE $build MODIFY NAME = HrLocal"
echo "HrLocal created."
