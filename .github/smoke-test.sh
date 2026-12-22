#!/usr/bin/env bash
# Checks the containers started by `docker compose up` work together.
# Used by GitHub Actions; needs the .NET SDK and a .env file.
set -euo pipefail
api=http://localhost:5080
set -a; source .env; set +a

echo "== the stats site is served, and may read the web service"
curl -fsS http://localhost:5173/ | grep -q "<title>Arena stats</title>"
curl -fsS -D - -o /dev/null -H "Origin: http://localhost:5173" $api/leaderboard | grep -i "access-control-allow-origin: http://localhost:5173"

echo "== four players sign up"
for i in 1 2 3 4; do
  curl -fsS -o /dev/null -H "Content-Type: application/json" -d "{\"username\":\"bench_$i\",\"password\":\"test password $i\"}" $api/accounts
done

echo "== both game servers check in"
for _ in $(seq 30); do
  servers=$(curl -fsS $api/servers)
  [[ $servers == *Arena-1* && $servers == *Arena-2* ]] && break
  sleep 1
done
echo "$servers"
[[ $servers == *Arena-1* && $servers == *Arena-2* ]]

echo "== bots play real matches: sign up, get matched, shoot each other, results stored"
dotnet run -c Release --project src/Arena.LoadTest -- online --api $api --players 8

echo "== the matchmaker sends the players to a game server, which holds their seats"
dotnet run -c Release --project src/Arena.Bench -- matchmaking --api $api --players 4 --rounds 1

echo "== results are stored"
dotnet run -c Release --project src/Arena.Bench -- reports --api $api --players 4 --seconds 1 --concurrency 1
before=$(curl -fsS "$api/leaderboard")
[[ $before == *bench_1* ]]

echo "== nothing is lost when every container is replaced"
docker compose down
docker compose up --detach --wait --wait-timeout 120
[[ $(curl -fsS "$api/leaderboard") == "$before" ]]

echo "== a game server asked to stop finishes cleanly"
docker compose stop arena-1
docker compose logs arena-1 | grep "Server stopped after"

echo "All good."
