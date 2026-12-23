#start sql agent
/opt/mssql/bin/mssql-conf set sqlagent.enabled true

# The container lives exactly as long as SQL Server: a server that shuts down must
# not leave a running container behind, and docker stop must reach the server.
/opt/mssql/bin/sqlservr &
server=$!
trap 'kill -TERM "$server" 2>/dev/null' TERM INT
./setup.sh &
wait "$server"
status=$?
# A signal ends the first wait early; the server is still shutting down then.
while kill -0 "$server" 2>/dev/null; do
  wait "$server"
  status=$?
done
exit "$status"
