#!/usr/bin/env bash
# Runs the k6 read-path test against 1, 2 and 4 backend replicas (override
# with INSTANCES="1 3 6") and prints a comparison. Needs the compose stack's
# images built once (docker compose build) and at least one synced inventory.
#
#   ./loadtest/run.sh
#   VUS=100 DURATION=2m BACKEND_CPUS=1 ./loadtest/run.sh
set -euo pipefail

cd "$(dirname "$0")/.."

INSTANCES=${INSTANCES:-"1 2 4"}
export VUS=${VUS:-50}
export DURATION=${DURATION:-60s}
export BACKEND_CPUS=${BACKEND_CPUS:-2}
WARMUP=${WARMUP:-30s}
K6_IMAGE=${K6_IMAGE:-grafana/k6:1.4.2}
RESULTS_DIR=loadtest/results/$(date +%Y%m%d-%H%M%S)
COMPOSE=(docker compose -f docker-compose.yml -f loadtest/docker-compose.loadtest.yml)

mkdir -p "$RESULTS_DIR"
NETWORK="$(basename "$PWD" | tr '[:upper:]' '[:lower:]')_default"

run_k6() {
  # :z relabels the mount for SELinux hosts (Fedora); --user so the results
  # file is written as you, not as k6's container user
  docker run --rm --network "$NETWORK" --user "$(id -u):$(id -g)" \
    -v "$PWD/loadtest:/loadtest:z" \
    -e BASE_URL=http://backend-lb:5188 -e VUS -e DURATION \
    "$K6_IMAGE" run --quiet "$@" /loadtest/k6/read-paths.js
}

wait_for_replicas() {
  local expected=$1 seen
  for _ in $(seq 1 60); do
    # nginx re-resolves the replica list every 10s; count distinct upstreams answering
    seen=$(for _ in $(seq 1 $((expected * 4))); do
      curl -s -o /dev/null -D - --max-time 2 http://localhost:5188/api/health | grep -i '^x-upstream' || true
    done | sort -u | wc -l)
    if [ "$seen" -eq "$expected" ]; then
      return 0
    fi
    sleep 2
  done
  echo "Only $seen of $expected replicas answered - aborting." >&2
  exit 1
}

for n in $INSTANCES; do
  echo "=== $n instance(s), $BACKEND_CPUS CPU each, $VUS VUs for $DURATION ==="
  "${COMPOSE[@]}" up -d --no-build --scale backend="$n" backend backend-lb >/dev/null
  wait_for_replicas "$n"

  # JIT tiering, connection pools and caches of fresh replicas are not part
  # of the measurement (15s was too short: fresh replicas skewed results)
  DURATION=$WARMUP run_k6 --no-thresholds >/dev/null 2>&1 || true

  # Sample container CPU during the run to see where the bottleneck is
  (while true; do
    docker stats --no-stream --format '{{.Name}} {{.CPUPerc}}' | sed "s/^/$(date +%s) /"
  done) > "$RESULTS_DIR/cpu-$n.txt" 2>/dev/null &
  sampler=$!

  run_k6 --summary-export "/loadtest/${RESULTS_DIR#loadtest/}/instances-$n.json" || true

  kill "$sampler" 2>/dev/null || true
  wait "$sampler" 2>/dev/null || true
done

python3 loadtest/report.py "$RESULTS_DIR" "$BACKEND_CPUS"
