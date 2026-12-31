# Load test

k6 test of the API's read paths (leaderboard, player profile, inventory list
with filters, item details, price history) against 1, 2 and 4 backend
replicas behind the nginx load balancer.

It never calls anything that reaches Steam (inventory refresh, login) - a
load test there would get the server's IP or the Steam token blocked.

## Run

```sh
docker compose build            # once, the runner uses the built images
./loadtest/run.sh
```

Needs at least one synced inventory in the DB. Options (env vars):

| Variable | Default | |
| --- | --- | --- |
| `INSTANCES` | `1 2 4` | replica counts to measure |
| `VUS` | `50` | concurrent virtual users, no think time |
| `DURATION` | `60s` | measured run per replica count |
| `WARMUP` | `30s` | unmeasured run first (JIT, pools, caches) |
| `BACKEND_CPUS` | `2` | CPU limit per replica |

Each replica gets a fixed CPU budget (`docker-compose.loadtest.yml`), so more
replicas means more CPU, as on separate hosts. Results land in
`loadtest/results/<timestamp>/`; `python3 loadtest/report.py <dir>` prints the
table again.

## Reading the result

- **eff**: req/s compared to linear scaling from the first run.
- **backend cpu** at its limit means the API is the bottleneck, and more
  replicas help.
- **postgres cpu** climbing with req/s means the DB will be the next limit.
- Everything shares one machine: once backends + Postgres + k6 use most of
  its cores, higher replica counts measure the host, not the app. With a
  fixed `VUS`, the load generator can also become the limit (backend CPU
  below its limit at the highest replica count) - raise `VUS` then.
