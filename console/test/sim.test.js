import { describe, expect, it } from 'vitest';
import { createSimulatedLedger } from '../src/ledger/sim.js';
import { readFeed } from '../src/ledger/view.js';
import { balanceOf, deposit, openBooks, withdrawal } from './helpers.js';

describe('posting', () => {
  it('moves money between two accounts and reports the balance after each entry', async () => {
    const books = await openBooks();
    const { status, body } = await books.ledger.postTransaction(
      deposit(books, books.jordan, 25000),
      'k1',
    );

    expect(status).toBe(201);
    expect(
      body.entries.map((entry) => [entry.direction, entry.amount, entry.balanceAfter]),
    ).toEqual([
      ['debit', 25000, 25000],
      ['credit', 25000, 25000],
    ]);
    expect(await balanceOf(books.ledger, books.jordan)).toEqual({
      balance: 25000,
      held: 0,
      available: 25000,
    });
  });

  it('refuses entries that do not balance, by one cent', async () => {
    const books = await openBooks();
    const request = deposit(books, books.jordan, 10000);
    request.entries[1].amount = 9999;

    const { status, body } = await books.ledger.postTransaction(request, 'k1');

    expect(status).toBe(400);
    expect(body.code).toBe('validation_failed');
    expect(body.errors.entries[0]).toBe('Debits (10000) must equal credits (9999).');
    expect((await books.ledger.events()).body.items).toHaveLength(0);
  });

  it('refuses to overdraw an account that may not go negative, and lets one that may', async () => {
    const books = await openBooks();
    await books.ledger.postTransaction(deposit(books, books.jordan, 25000), 'k1');

    const refused = await books.ledger.postTransaction(
      withdrawal(books, books.jordan, 99900),
      'k2',
    );

    expect([refused.status, refused.body.code]).toEqual([422, 'insufficient_funds']);
    expect((await balanceOf(books.ledger, books.jordan)).balance).toBe(25000);
    // The settlement account went to 25000 on its debit side with nothing behind it.
    expect((await balanceOf(books.ledger, books.settlement)).balance).toBe(25000);
  });

  it('refuses an account that does not exist, and a request with no key', async () => {
    const books = await openBooks();
    const unknown = await books.ledger.postTransaction(deposit(books, 'nobody', 100), 'k1');
    const keyless = await books.ledger.postTransaction(deposit(books, books.jordan, 100), '');

    expect([unknown.status, unknown.body.code]).toEqual([422, 'account_not_found']);
    expect([keyless.status, keyless.body.code]).toEqual([400, 'idempotency_key_required']);
  });
});

describe('idempotency', () => {
  it('acts once for a key, and says the second response is a replay', async () => {
    const books = await openBooks();
    const request = deposit(books, books.jordan, 25000);

    const first = await books.ledger.postTransaction(request, 'deposit-0001');
    const second = await books.ledger.postTransaction(request, 'deposit-0001');

    expect(first.replayed).toBeUndefined();
    expect(second.replayed).toBe(true);
    expect(second.body).toEqual(first.body);
    expect((await balanceOf(books.ledger, books.jordan)).balance).toBe(25000);
  });

  it('replays a refusal too', async () => {
    const books = await openBooks();
    const request = withdrawal(books, books.jordan, 500);

    await books.ledger.postTransaction(request, 'k1');
    await books.ledger.postTransaction(deposit(books, books.jordan, 25000), 'k2');
    const again = await books.ledger.postTransaction(request, 'k1');

    // Jordan could afford it now, but this key already has its answer.
    expect([again.status, again.body.code, again.replayed]).toEqual([
      422,
      'insufficient_funds',
      true,
    ]);
  });

  it('refuses a key that comes back with a different request', async () => {
    const books = await openBooks();
    await books.ledger.postTransaction(deposit(books, books.jordan, 25000), 'k1');
    const other = await books.ledger.postTransaction(deposit(books, books.jordan, 100), 'k1');

    expect([other.status, other.body.code]).toEqual([422, 'idempotency_key_reused']);
  });
});

describe('payments', () => {
  async function funded() {
    const books = await openBooks();
    await books.ledger.postTransaction(deposit(books, books.jordan, 25000), 'fund');
    const bill = {
      rail: 'ach',
      sourceAccountId: books.jordan,
      destinationAccountId: books.settlement,
      amount: 12000,
      description: 'Electric bill',
    };
    return { ...books, bill };
  }

  it('holds the money for a pending payment without moving it', async () => {
    const books = await funded();
    const { status, body } = await books.ledger.createPayment(books.bill, 'bill-1');

    expect([status, body.status]).toEqual([201, 'pending']);
    expect(await balanceOf(books.ledger, books.jordan)).toEqual({
      balance: 25000,
      held: 12000,
      available: 13000,
    });
  });

  it('refuses to spend held money, in a transaction or in a second payment', async () => {
    const books = await funded();
    await books.ledger.createPayment(books.bill, 'bill-1');

    const spend = await books.ledger.postTransaction(withdrawal(books, books.jordan, 20000), 'w');
    const second = await books.ledger.createPayment({ ...books.bill, amount: 20000 }, 'bill-2');

    expect(spend.body.code).toBe('insufficient_funds');
    expect(second.body.code).toBe('insufficient_funds');
  });

  it('settles a pending payment, then returns it with a transaction of its own', async () => {
    const books = await funded();
    const { body: payment } = await books.ledger.createPayment(books.bill, 'bill-1');

    const settled = await books.ledger.settlePayment(payment.id, 'settle');
    expect([settled.status, settled.body.status]).toEqual([200, 'settled']);
    expect(await balanceOf(books.ledger, books.jordan)).toEqual({
      balance: 13000,
      held: 0,
      available: 13000,
    });

    const returned = await books.ledger.returnPayment(payment.id, 'R01', 'return');
    expect([returned.body.status, returned.body.returnReason]).toEqual(['returned', 'R01']);
    expect((await balanceOf(books.ledger, books.jordan)).balance).toBe(25000);

    const feed = (await books.ledger.events()).body.items;
    expect(feed.map((event) => event.type)).toEqual([
      'transaction.posted',
      'payment.created',
      'transaction.posted',
      'payment.settled',
      'transaction.posted',
      'payment.returned',
    ]);
    // Not a reversal of the settlement, which may carry other payments.
    const moved = feed[4].data;
    expect(moved.id).toBe(returned.body.returnTransactionId);
    expect([moved.description, moved.reversesTransactionId]).toEqual([
      'Return of Electric bill',
      null,
    ]);
    expect(
      moved.entries.map((entry) => [entry.accountId, entry.direction, entry.paymentId]),
    ).toEqual([
      [books.settlement, 'debit', payment.id],
      [books.jordan, 'credit', payment.id],
    ]);
  });

  it('cancels a pending payment and gives the held money back', async () => {
    const books = await funded();
    const { body: payment } = await books.ledger.createPayment(books.bill, 'bill-1');

    const canceled = await books.ledger.cancelPayment(payment.id, 'cancel');

    expect(canceled.body.status).toBe('canceled');
    expect((await balanceOf(books.ledger, books.jordan)).held).toBe(0);
  });

  it('only moves a payment forward', async () => {
    const books = await funded();
    const { body: payment } = await books.ledger.createPayment(books.bill, 'bill-1');
    await books.ledger.cancelPayment(payment.id, 'cancel');

    const settle = await books.ledger.settlePayment(payment.id, 'settle');
    const back = await books.ledger.returnPayment(payment.id, 'R01', 'return');
    const missing = await books.ledger.settlePayment('nothing', 'settle-2');

    expect([settle.status, settle.body.code]).toEqual([409, 'invalid_payment_state']);
    expect([back.status, back.body.code]).toEqual([409, 'invalid_payment_state']);
    expect([missing.status, missing.body.code]).toEqual([404, 'payment_not_found']);
  });

  it('settles an instant payment at once, and treats it as final', async () => {
    const books = await funded();
    const { body: payment } = await books.ledger.createPayment(
      { ...books.bill, rail: 'instant', destinationAccountId: books.riley, amount: 4000 },
      'p2p',
    );

    expect(payment.status).toBe('settled');
    expect((await balanceOf(books.ledger, books.riley)).balance).toBe(4000);
    const back = await books.ledger.returnPayment(payment.id, 'R01', 'return');
    expect(back.body.detail).toContain('instant payments are final');
  });
});

describe('settlement runs', () => {
  const NOW = new Date('2026-11-28T15:00:00Z');

  async function dated() {
    const books = await openBooks(createSimulatedLedger({ now: () => NOW }));
    await books.ledger.postTransaction(deposit(books, books.jordan, 50000), 'fund-jordan');
    await books.ledger.postTransaction(deposit(books, books.riley, 50000), 'fund-riley');
    const ach = (from, to, amount, description, effectiveDate) => ({
      rail: 'ach',
      sourceAccountId: from,
      destinationAccountId: to,
      amount,
      description,
      effectiveDate,
    });
    return { ...books, ach };
  }

  it('dates a payment the day it is made, in UTC, unless it says otherwise', async () => {
    const books = await dated();
    const today = await books.ledger.createPayment(
      books.ach(books.jordan, books.settlement, 100, 'Today'),
      'a',
    );
    const later = await books.ledger.createPayment(
      books.ach(books.jordan, books.settlement, 100, 'Later', '2026-12-05'),
      'b',
    );
    const instant = await books.ledger.createPayment(
      { ...books.ach(books.jordan, books.riley, 100, 'Now'), rail: 'instant' },
      'c',
    );

    expect(today.body.effectiveDate).toBe('2026-11-28');
    expect(later.body.effectiveDate).toBe('2026-12-05');
    expect(instant.body.effectiveDate).toBe('2026-11-28');
  });

  it('refuses a date on an instant payment', async () => {
    const books = await dated();
    const refused = await books.ledger.createPayment(
      { ...books.ach(books.jordan, books.riley, 100, 'Now', '2026-12-05'), rail: 'instant' },
      'a',
    );

    expect([refused.status, Object.keys(refused.body.errors)]).toEqual([400, ['effectiveDate']]);
  });

  it('settles what is due in one transaction per receiving account, and leaves the rest', async () => {
    const books = await dated();
    const pay = async (request, key) => (await books.ledger.createPayment(request, key)).body;
    const electric = await pay(books.ach(books.jordan, books.settlement, 12000, 'Electric'), 'a');
    const water = await pay(books.ach(books.riley, books.settlement, 4000, 'Water'), 'b');
    const gift = await pay(books.ach(books.jordan, books.riley, 500, 'Gift'), 'c');
    const rent = await pay(
      books.ach(books.jordan, books.settlement, 30000, 'Rent', '2026-12-01'),
      'd',
    );

    const { body: run } = await books.ledger.runSettlement();

    expect(run).toMatchObject({ asOf: '2026-11-28', paymentsSettled: 3, failed: [] });
    expect(
      run.batches.map((batch) => [batch.destinationAccountId, batch.payments, batch.amount]),
    ).toEqual([
      [books.settlement, 2, 16000],
      [books.riley, 1, 500],
    ]);
    const feed = (await books.ledger.events()).body.items;
    const batch = feed.find((event) => event.data.id === run.batches[0].transactionId).data;
    expect(batch.description).toBe('Settlement of 2 payments');
    expect(
      batch.entries.map((entry) => [
        entry.accountId,
        entry.direction,
        entry.amount,
        entry.paymentId,
      ]),
    ).toEqual([
      [books.jordan, 'debit', 12000, electric.id],
      [books.riley, 'debit', 4000, water.id],
      [books.settlement, 'credit', 16000, null],
    ]);
    const state = readFeed(feed).payments;
    expect(state.find((payment) => payment.id === gift.id).status).toBe('settled');
    expect(state.find((payment) => payment.id === rent.id).status).toBe('pending');
    expect(await balanceOf(books.ledger, books.jordan)).toEqual({
      balance: 37500,
      held: 30000,
      available: 7500,
    });
    expect((await books.ledger.integrity()).body.consistent).toBe(true);
  });

  it('finds nothing the second time, and takes a later payment when its date comes', async () => {
    const books = await dated();
    await books.ledger.createPayment(books.ach(books.jordan, books.settlement, 100, 'Now'), 'a');
    await books.ledger.createPayment(
      books.ach(books.jordan, books.settlement, 200, 'Later', '2026-12-01'),
      'b',
    );
    await books.ledger.runSettlement();

    const again = (await books.ledger.runSettlement()).body;
    const early = (await books.ledger.runSettlement('2026-11-30')).body;
    const onTheDay = (await books.ledger.runSettlement('2026-12-01')).body;

    expect([again.paymentsSettled, early.paymentsSettled, onTheDay.paymentsSettled]).toEqual([
      0, 0, 1,
    ]);
    expect(onTheDay.asOf).toBe('2026-12-01');
  });

  it('splits more payments than fit in one transaction into several', async () => {
    const books = await dated();
    for (let index = 0; index < 120; index += 1) {
      await books.ledger.createPayment(
        books.ach(books.jordan, books.settlement, 10, 'Small'),
        `small-${String(index)}`,
      );
    }

    const { body: run } = await books.ledger.runSettlement();

    expect(run.batches.map((batch) => batch.payments)).toEqual([99, 21]);
    expect((await balanceOf(books.ledger, books.jordan)).held).toBe(0);
  });

  it('lets one payment out of a batch come back without touching the others', async () => {
    const books = await dated();
    const { body: bounced } = await books.ledger.createPayment(
      books.ach(books.jordan, books.settlement, 1200, 'Electric'),
      'a',
    );
    await books.ledger.createPayment(books.ach(books.riley, books.settlement, 400, 'Water'), 'b');
    await books.ledger.runSettlement();

    const returned = await books.ledger.returnPayment(bounced.id, 'R01', 'return');

    expect(returned.body.status).toBe('returned');
    expect((await balanceOf(books.ledger, books.jordan)).balance).toBe(50000);
    expect((await balanceOf(books.ledger, books.riley)).balance).toBe(49600);
    expect((await books.ledger.integrity()).body.consistent).toBe(true);
  });
});

describe('the books', () => {
  it('stay consistent through everything above', async () => {
    const books = await openBooks();
    await books.ledger.postTransaction(deposit(books, books.jordan, 25000), 'a');
    await books.ledger.postTransaction(withdrawal(books, books.jordan, 99900), 'b');
    const { body: payment } = await books.ledger.createPayment(
      {
        rail: 'ach',
        sourceAccountId: books.jordan,
        destinationAccountId: books.settlement,
        amount: 12000,
        description: 'Electric bill',
      },
      'c',
    );
    const pending = (await books.ledger.integrity()).body;
    await books.ledger.settlePayment(payment.id, 'd');
    await books.ledger.returnPayment(payment.id, 'R01', 'e');
    const after = (await books.ledger.integrity()).body;

    expect(pending).toMatchObject({
      consistent: true,
      debitsMinusCredits: 0,
      accountsChecked: 3,
    });
    expect(after).toMatchObject({ consistent: true, mismatches: [], holdMismatches: [] });
  });

  it('give out copies, so nothing a caller does to a response changes the ledger', async () => {
    const books = await openBooks();
    const { body } = await books.ledger.postTransaction(deposit(books, books.jordan, 25000), 'a');
    body.entries[1].amount = 1;
    const accounts = (await books.ledger.listAccounts()).body;
    accounts[1].balance = 0;

    expect((await books.ledger.integrity()).body.consistent).toBe(true);
    expect((await balanceOf(books.ledger, books.jordan)).balance).toBe(25000);
  });
});
