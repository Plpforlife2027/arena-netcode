#!/usr/bin/env bash
# Starts the game as it runs online (compose.online.yaml) and checks it from
# outside: HTTPS, what is reachable, the rate limit, and a real match.
# Used by GitHub Actions; needs the .NET SDK and a .env file with
# ARENA_DOMAIN=localhost, for which Caddy makes its own test certificate.
set -euo pipefail

# If it fails, show the last lines on the run's summary page in GitHub.
log=$(mktemp)
exec > >(tee "$log") 2>&1
explain() {
  code=$?
  [[ $code == 0 ]] && return
  sleep 1 # Let tee write the last lines.
  echo "::error title=online-test failed (exit $code)::$(tail -n 15 "$log" | tr -d '\r' | sed 's/%/%25/g' | awk '{ printf "%s%%0A", $0 }')"
}
trap explain EXIT

online() { docker compose -f compose.yaml -f compose.online.yaml "$@"; }
site=https://localhost
status() { curl -s -o /dev/null -w "%{http_code}" "$@" || true; }
expect() { # expect WHAT WANTED GOT
  echo "$1: $3"
  [[ $3 == "$2" ]] || { echo "::error title=online-test::$1: expected $2, got $3"; exit 1; }
}

online up --build --detach --wait --wait-timeout 180

echo "== trust Caddy's test certificate, so every check below also checks HTTPS"
for _ in $(seq 20); do online cp proxy:/data/caddy/pki/authorities/local/root.crt /tmp/arena-test.crt && break; sleep 1; done
sudo cp /tmp/arena-test.crt /usr/local/share/ca-certificates/arena-test.crt
sudo update-ca-certificates > /dev/null

echo "== the web part"
expect "http is sent to https" 308 "$(status http://localhost/)"
curl -fsS $site/ | grep -q "<title>Arena stats</title>"
curl -fsS -D - -o /dev/null $site/ | tr -d '\r' | grep -iE "^(strict-transport-security|content-security-policy|x-content-type-options):"
expect "leaderboard" 200 "$(status $site/api/leaderboard)"
script=$(curl -fsS $site/ | grep -oE '/assets/[^"]+\.js' | head -1)
curl -fsS "$site$script" | grep -q "http://localhost:5080" && { echo "::error title=online-test::the site still asks localhost:5080"; exit 1; }

echo "== what outsiders can't reach"
expect "web service, not through the proxy" 000 "$(status http://localhost:5080/health)"
expect "stats site, not through the proxy" 000 "$(status http://localhost:5173/)"
expect "sending match results" 404 "$(status -X POST $site/api/matches)"
expect "posing as a game server" 404 "$(status -X POST $site/api/servers/heartbeat)"
expect "a huge request" 413 "$(head -c 200000 /dev/zero | status -H "Content-Type: application/json" --data-binary @- $site/api/sessions)"

echo "== bots play real matches through HTTPS"
dotnet run -c Release --project src/Arena.LoadTest -- online --api $site/api --players 8

echo "== memory after two matches, against the limits"
online stats --no-stream --format "table {{.Name}}\t{{.MemUsage}}\t{{.MemPerc}}" | tee /tmp/memory.txt
while IFS= read -r line; do echo "::notice title=memory::$line"; done < /tmp/memory.txt
for c in $(online ps -q); do expect "$(docker inspect -f '{{.Name}} ran out of memory' "$c")" false "$(docker inspect -f '{{.State.OOMKilled}}' "$c")"; done

echo "== the rate limit counts each visitor, and can't be fooled"
for i in $(seq 40); do
  last=$(status -H "X-Forwarded-For: 203.0.113.$i" -H "Content-Type: application/json" \
    -d "{\"username\":\"nobody_$i\",\"password\":\"wrong password\"}" $site/api/sessions)
done
expect "40th log-in within a minute, claiming a new address each time" 429 "$last"
other=$(docker run --rm --network arena_default curlimages/curl:latest -sk -o /dev/null -w "%{http_code}" --connect-to localhost:443:proxy:443 \
  -H "Content-Type: application/json" -d '{"username":"nobody","password":"wrong password"}' $site/api/sessions)
expect "another visitor at the same moment" 401 "$other"

echo "All good."
