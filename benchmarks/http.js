import http from 'k6/http';
import { check } from 'k6';

const port = Number(__ENV.PORT);
const file = __ENV.FILE;
const size = { ping: 2, 'small.bin': 1024, 'large.bin': 65536 }[file];
if (!size || !Number.isInteger(port) || port < 1024 || port > 65535) throw new Error('Invalid local fixture');
export const options = {
  discardResponseBodies: true,
  maxRedirects: 0,
  summaryTrendStats: ['avg', 'med', 'p(95)', 'p(99)', 'max'],
  thresholds: { checks: ['rate==1'], http_req_failed: ['rate==0'] },
};

export default function () {
  const res = http.get(`http://127.0.0.1:${port}/${file}`, { timeout: '3s' });
  check(res, { 'status and length': r => r.status === 200 && Number(r.headers['Content-Length']) === size });
}

export function handleSummary(data) {
  return { stdout: JSON.stringify(data.metrics) };
}
