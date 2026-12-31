// Read-path load test for the LootBase API.
//
// Only endpoints that are served from Postgres/Redis/in-memory caches - never
// anything that calls Steam (inventory refresh, login) or forces a Skinport
// fetch, so a run can't get the server's IP or the Steam token blocked.
//
// Env: BASE_URL (default http://backend-lb:5188), VUS (default 50),
//      DURATION (default 60s)
import http from 'k6/http';
import { check, fail } from 'k6';

const BASE_URL = __ENV.BASE_URL || 'http://backend-lb:5188';

export const options = {
  scenarios: {
    // Closed model without think time: every VU fires its next request as
    // soon as the last one returns, so throughput (http_reqs/s) shows what
    // the instances can actually serve and latency shows how they queue
    read_paths: {
      executor: 'constant-vus',
      vus: Number(__ENV.VUS || 50),
      duration: __ENV.DURATION || '60s',
    },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    // Always-true thresholds: they only make k6 export per-endpoint latency
    'http_req_duration{name:leaderboard}': ['max>=0'],
    'http_req_duration{name:player}': ['max>=0'],
    'http_req_duration{name:player-items}': ['max>=0'],
    'http_req_duration{name:player-filters}': ['max>=0'],
    'http_req_duration{name:item-details}': ['max>=0'],
    'http_req_duration{name:price-history}': ['max>=0'],
  },
  summaryTrendStats: ['avg', 'med', 'p(95)', 'p(99)', 'max'],
};

const SORTS = ['value-desc', 'value-asc', 'quantity-desc', 'name-asc', 'prediction-up'];

function getJson(path) {
  const res = http.get(`${BASE_URL}${path}`, { tags: { name: 'setup' } });
  if (res.status !== 200) {
    fail(`setup: GET ${path} returned ${res.status}`);
  }
  return res.json();
}

// Runs once: collect real IDs, item names and filter values to request
export function setup() {
  const leaderboard = getJson('/api/leaderboard?limit=100');
  const steamIds = leaderboard.map((entry) => entry.steamId64).filter(Boolean);
  if (steamIds.length === 0) {
    fail('setup: leaderboard is empty - sync at least one inventory first');
  }

  const itemNames = new Set();
  const filters = {};
  for (const steamId of steamIds.slice(0, 10)) {
    const items = getJson(`/api/players/${steamId}/items?pageSize=100`);
    // Unpriced items (medals, coins, ...) aren't on Skinport - their detail
    // page is a legit 404 and would only blur the error rate
    items.items
      .filter((item) => item.unitPrice > 0)
      .forEach((item) => itemNames.add(item.marketHashName));
    filters[steamId] = getJson(`/api/players/${steamId}/items/filters`);
  }

  return { steamIds, itemNames: [...itemNames], filters };
}

function pick(list) {
  return list[Math.floor(Math.random() * list.length)];
}

function get(path, name) {
  const res = http.get(`${BASE_URL}${path}`, { tags: { name } });
  check(res, { [`${name} 200`]: (r) => r.status === 200 });
}

function inventoryQuery(filters) {
  const params = [`page=${1 + Math.floor(Math.random() * 3)}`, `sort=${pick(SORTS)}`];
  // Roughly how people use the filter bar: mostly unfiltered, sometimes one filter
  const roll = Math.random();
  if (roll < 0.2 && filters.types.length) params.push(`type=${encodeURIComponent(pick(filters.types))}`);
  else if (roll < 0.3 && filters.exteriors.length) params.push(`exterior=${encodeURIComponent(pick(filters.exteriors))}`);
  else if (roll < 0.4 && filters.rarities.length) params.push(`rarity=${encodeURIComponent(pick(filters.rarities))}`);
  else if (roll < 0.5) params.push(`q=${pick(['case', 'ak', 'm4', 'sticker', 'knife'])}`);
  return params.join('&');
}

// Weights roughly follow a page visit: profile page loads summary, items and
// filters; item detail pages load details and history
export default function (data) {
  const steamId = pick(data.steamIds);
  const item = encodeURIComponent(pick(data.itemNames));
  const roll = Math.random();

  if (roll < 0.15) get('/api/leaderboard', 'leaderboard');
  else if (roll < 0.30) get(`/api/players/${steamId}`, 'player');
  else if (roll < 0.60) get(`/api/players/${steamId}/items?${inventoryQuery(data.filters[steamId] || { types: [], exteriors: [], rarities: [] })}`, 'player-items');
  else if (roll < 0.70) get(`/api/players/${steamId}/items/filters`, 'player-filters');
  else if (roll < 0.85) get(`/api/items/details/${item}`, 'item-details');
  else get(`/api/pricing/history/${item}`, 'price-history');
}
