// A webhook receiver for Neon Ledger, in Node with no dependencies.
//
//   WEBHOOK_SECRET=whsec_... node receiver.mjs [port]
//
// It does the three things a receiver has to do:
//   1. Check the signature against the bytes that arrived, before parsing them.
//   2. Refuse a request whose timestamp is old, so a captured one cannot be sent again later.
//   3. Drop a delivery it has already taken. The ledger delivers at least once, and the
//      Neon-Ledger-Delivery header is the same every time the same event is sent.
//
// It answers 2xx only once the event is dealt with. Anything else, and the ledger tries
// the same event again before it sends the next one.

import { createHmac, timingSafeEqual } from 'node:crypto';
import { createServer } from 'node:http';

const secret = process.env.WEBHOOK_SECRET;
if (!secret) {
  console.error('Set WEBHOOK_SECRET to the secret `webhooks add` printed.');
  process.exit(2);
}

const port = Number(process.argv[2] ?? 4000);
const toleranceSeconds = 5 * 60;

// Enough for an example. A real receiver keeps these where a restart does not lose them,
// usually a unique column on whatever table the event changes.
const seen = new Set();

/** Why the signature header does not vouch for the body, or null if it does. */
function whyNot(header, body, secret, nowSeconds) {
  const parts = Object.fromEntries((header ?? '').split(',').map((part) => part.split('=', 2)));
  if (!/^\d+$/.test(parts.t ?? '') || !/^[0-9a-f]{64}$/.test(parts.v1 ?? '')) {
    return 'no usable signature';
  }

  if (Math.abs(nowSeconds - Number(parts.t)) > toleranceSeconds) {
    return 'the timestamp is too old';
  }

  const expected = createHmac('sha256', secret).update(`${parts.t}.`).update(body).digest();
  return timingSafeEqual(expected, Buffer.from(parts.v1, 'hex')) ? null : 'the signature does not match';
}

const server = createServer((request, response) => {
  const chunks = [];
  request.on('data', (chunk) => chunks.push(chunk));
  request.on('end', () => {
    const body = Buffer.concat(chunks);
    const refusal =
      request.method === 'POST'
        ? whyNot(request.headers['neon-ledger-signature'], body, secret, Math.floor(Date.now() / 1000))
        : 'not a POST';
    if (refusal) {
      console.log(`refused   ${refusal}`);
      response.writeHead(400).end();
      return;
    }

    const delivery = request.headers['neon-ledger-delivery'];
    if (seen.has(delivery)) {
      console.log(`repeat    ${delivery}`);
      response.writeHead(204).end();
      return;
    }

    const event = JSON.parse(body);
    seen.add(delivery);
    console.log(`verified  ${delivery}  ${event.type}  ${event.data.id}`);
    response.writeHead(204).end();
  });
});

server.listen(port, '127.0.0.1', () => console.log(`Listening on http://localhost:${port}/`));
