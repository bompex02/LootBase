"""Prints the comparison table for one loadtest/run.sh results directory.

usage: python3 loadtest/report.py loadtest/results/<run> [cpus-per-backend]
"""
import collections
import json
import pathlib
import re
import sys

ENDPOINTS = ['leaderboard', 'player', 'player-items', 'player-filters', 'item-details', 'price-history']


def average_cpu(results_dir, n):
    # Per sample (one docker stats call) sum the replicas, then average the samples
    per_sample = collections.defaultdict(collections.Counter)
    path = results_dir / f'cpu-{n}.txt'
    if not path.exists():
        return {}
    for line in path.read_text().splitlines():
        parts = line.split()
        if len(parts) != 3:
            continue
        ts, name, cpu = parts
        if not re.fullmatch(r'[\d.]+%', cpu):  # '--' while a container starts or stops
            continue
        group = 'backend' if re.search(r'-backend-\d+$', name) else name.split('-')[-1]
        per_sample[ts][group] += float(cpu.rstrip('%')) / 100
    samples = list(per_sample.values())[1:]  # the first sample may predate the run
    if not samples:
        return {}
    return {group: sum(s[group] for s in samples) / len(samples) for group in ('backend', 'postgres')}


def main():
    results_dir = pathlib.Path(sys.argv[1])
    cpus_per_backend = float(sys.argv[2]) if len(sys.argv) > 2 else 2
    runs = sorted(results_dir.glob('instances-*.json'), key=lambda p: int(p.stem.split('-')[1]))
    if not runs:
        sys.exit(f'no k6 summaries in {results_dir}')

    base = None
    print(f"\n{'inst':>4} {'req/s':>7} {'eff':>5} {'p50':>8} {'p95':>8} {'p99':>8} {'err':>6}  {'backend cpu':>14} {'postgres cpu':>12}")
    for path in runs:
        n = int(path.stem.split('-')[1])
        metrics = json.loads(path.read_text())['metrics']
        rps, duration = metrics['http_reqs']['rate'], metrics['http_req_duration']
        base = base or rps / n
        cpu = average_cpu(results_dir, n)
        backend = f"{cpu['backend']:.1f}/{n * cpus_per_backend:.0f} cores" if cpu else '-'
        postgres = f"{cpu['postgres']:.1f} cores" if cpu else '-'
        print(f"{n:>4} {rps:>7.0f} {rps / (base * n):>5.0%} {duration['med']:>6.1f}ms {duration['p(95)']:>6.1f}ms "
              f"{duration['p(99)']:>6.1f}ms {metrics['http_req_failed']['value'] * 100:>5.2f}%  {backend:>14} {postgres:>12}")

    print(f"\np95 per endpoint (ms):\n{'inst':>4} " + ' '.join(f'{e:>14}' for e in ENDPOINTS))
    for path in runs:
        metrics = json.loads(path.read_text())['metrics']
        cells = [metrics.get(f'http_req_duration{{name:{e}}}', {}).get('p(95)') for e in ENDPOINTS]
        print(f"{path.stem.split('-')[1]:>4} " + ' '.join(f'{c:>14.1f}' if c is not None else f"{'-':>14}" for c in cells))

    print("\neff = req/s relative to (first run's req/s per instance x instances); 100% = linear scaling")
    print("backend cpu at its limit = the API is the bottleneck; postgres cpu climbing instead = the DB is")
    print(f"raw k6 summaries and cpu samples: {results_dir}")


if __name__ == '__main__':
    main()
