// Load test for the sample API, run against two instances behind nginx (docker compose up).
//
//   k6 run load/k6-rate-limit.js
//   k6 run -e BASE_URL=http://localhost:8080 -e KEYS=20 -e RATE=400 load/k6-rate-limit.js
//
// KEYS clients, each an API key, send RATE requests per second between them, round robin across both instances.
// With the sample's limit (10/s per key, burst 20), each key may sustain 10/s. The thresholds check the limiter
// from outside: the share of 200s must match what the limit allows, wherever each request landed.
import http from 'k6/http';
import exec from 'k6/execution';
import { check } from 'k6';
import { Counter } from 'k6/metrics';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:8080';
const KEYS = parseInt(__ENV.KEYS || '20', 10);
const RATE = parseInt(__ENV.RATE || '400', 10);       // requests/s in total: 20/s per key, twice the limit
const LIMIT_PER_KEY = 10;                             // must match RateLimit:PermitLimit
const DURATION_S = 60;

const allowed = new Counter('allowed');
const limited = new Counter('limited');

export const options = {
  scenarios: {
    clients: {
      executor: 'constant-arrival-rate',
      rate: RATE,
      timeUnit: '1s',
      duration: `${DURATION_S}s`,
      preAllocatedVUs: 50,
      maxVUs: 200,
    },
  },
  thresholds: {
    // Nothing but 200 and 429: a 5xx would mean the limiter broke the API.
    'checks{check:status is 200 or 429}': ['rate==1'],
    // Each key may get its limit for the run plus one burst. Allow 5% either way for start-up and timing:
    // more would mean the limit leaks, fewer that the limiter rejects requests it should allow.
    allowed: [
      `count<=${Math.ceil(KEYS * (LIMIT_PER_KEY * DURATION_S + 20) * 1.05)}`,
      `count>=${Math.floor(KEYS * (LIMIT_PER_KEY * DURATION_S + 20) * 0.95)}`,
    ],
    'http_req_duration{expected_response:true}': ['p(99)<50'],
  },
};

export default function () {
  // The test-wide iteration number, not __ITER, which counts per virtual user and would bunch requests on some keys.
  const key = `k6-key-${exec.scenario.iterationInTest % KEYS}`;
  const res = http.get(`${BASE_URL}/quote`, { headers: { 'X-Api-Key': key } });
  check(res, {
    'status is 200 or 429': (r) => r.status === 200 || r.status === 429,
    '429 has Retry-After': (r) => r.status !== 429 || r.headers['Retry-After'] !== undefined,
  });
  if (res.status === 200) allowed.add(1);
  if (res.status === 429) limited.add(1);
}
