// One script of requests, run against any ledger.
//
// It is how the simulation is held to the real thing: scripts/parity.js runs it
// against both and compares what came back, step by step. It only touches
// accounts it opens. It does run settlement, which settles whatever is due in the
// whole ledger; only the batches for its own accounts are recorded and compared.

const amountOf = (dollars) => Math.round(dollars * 100);

const DAY = 24 * 60 * 60 * 1000;

/** `today` is the ledger's date, "2026-11-28", so both runs of the script date things alike. */
export async function runScript(ledger, { tag, today = new Date().toISOString().slice(0, 10) }) {
  const day = (offset) =>
    new Date(Date.parse(`${today}T00:00:00Z`) + offset * DAY).toISOString().slice(0, 10);
  const steps = [];
  const record = async (name, request) => {
    const result = await request;
    steps.push({
      name,
      status: result.status,
      replayed: result.replayed === true,
      body: result.body,
    });
    return result;
  };
  const key = (name) => `${tag}-${name}`;
  const start = (await ledger.events()).body.nextCursor;

  await record(
    'an account with nothing right about it is refused',
    ledger.openAccount({ name: ' ', currency: 'usd' }),
  );
  const open = async (name, normalBalance, allowNegative) =>
    (
      await record(
        `open ${name}`,
        ledger.openAccount({ name, currency: 'USD', normalBalance, allowNegative }),
      )
    ).body.id;
  const settlement = await open('Settlement', 'debit', true);
  const jordan = await open('Jordan', 'credit', false);
  const riley = await open('Riley', 'credit', false);
  const euros = (
    await record(
      'open an account in another currency',
      ledger.openAccount({ name: 'Euros', currency: 'EUR', normalBalance: 'credit' }),
    )
  ).body.id;

  const move = (from, to, dollars, description = 'Movement') => ({
    description,
    entries: [
      { accountId: from, direction: 'debit', amount: amountOf(dollars) },
      { accountId: to, direction: 'credit', amount: amountOf(dollars) },
    ],
  });
  const deposit = move(settlement, jordan, 250, 'Paycheck');

  await record('deposit', ledger.postTransaction(deposit, key('deposit')));
  await record('the same deposit again', ledger.postTransaction(deposit, key('deposit')));
  await record(
    'the same key with a different request',
    ledger.postTransaction(move(settlement, jordan, 1), key('deposit')),
  );
  await record('a write with no key', ledger.postTransaction(deposit, ''));
  await record(
    'debits and credits a cent apart',
    ledger.postTransaction(
      {
        description: 'Off by one cent',
        entries: [
          { accountId: settlement, direction: 'debit', amount: 1000 },
          { accountId: jordan, direction: 'credit', amount: 999 },
        ],
      },
      key('unbalanced'),
    ),
  );
  await record(
    'a transaction with one entry, no description and a zero amount',
    ledger.postTransaction(
      { description: '', entries: [{ accountId: jordan, direction: 'debit', amount: 0 }] },
      key('malformed'),
    ),
  );
  await record(
    'an account that does not exist',
    ledger.postTransaction(
      move(settlement, '00000000-0000-7000-8000-000000000000', 5),
      key('nobody'),
    ),
  );
  await record(
    'two currencies in one transaction',
    ledger.postTransaction(move(jordan, euros, 5), key('currencies')),
  );
  const overdraft = move(jordan, settlement, 999, 'Too much');
  await record('more than the balance', ledger.postTransaction(overdraft, key('overdraft')));
  await record('the refused request again', ledger.postTransaction(overdraft, key('overdraft')));

  const bill = {
    rail: 'ach',
    sourceAccountId: jordan,
    destinationAccountId: settlement,
    amount: amountOf(120),
    description: 'Electric bill',
  };
  await record(
    'a payment to the account it comes from, by no rail, for nothing',
    ledger.createPayment(
      {
        sourceAccountId: jordan,
        destinationAccountId: jordan,
        amount: 0,
        description: '',
      },
      key('bad-payment'),
    ),
  );
  const payment = (await record('an ACH payment', ledger.createPayment(bill, key('bill')))).body;
  await record('the same payment again', ledger.createPayment(bill, key('bill')));
  await record(
    'spending held money in a transaction',
    ledger.postTransaction(move(jordan, settlement, 200, 'Withdrawal'), key('spend-held')),
  );
  await record(
    'spending held money in a second payment',
    ledger.createPayment({ ...bill, amount: amountOf(200) }, key('second-bill')),
  );
  await record(
    'return a payment that has not settled',
    ledger.returnPayment(payment.id, 'R01', key('early-return')),
  );
  await record('settle', ledger.settlePayment(payment.id, key('settle')));
  await record('settle with the same key', ledger.settlePayment(payment.id, key('settle')));
  await record('settle with a new key', ledger.settlePayment(payment.id, key('settle-twice')));
  await record('cancel after settling', ledger.cancelPayment(payment.id, key('late-cancel')));
  await record('return with no reason', ledger.returnPayment(payment.id, ' ', key('no-reason')));
  await record('return', ledger.returnPayment(payment.id, 'R01', key('return')));
  await record('return twice', ledger.returnPayment(payment.id, 'R01', key('return-twice')));

  const second = (
    await record(
      'a second ACH payment',
      ledger.createPayment(
        { ...bill, description: 'Water bill', amount: amountOf(40) },
        key('water'),
      ),
    )
  ).body;
  await record('cancel', ledger.cancelPayment(second.id, key('cancel')));
  await record('settle after canceling', ledger.settlePayment(second.id, key('settle-canceled')));

  const instant = (
    await record(
      'an instant payment',
      ledger.createPayment(
        {
          rail: 'instant',
          sourceAccountId: jordan,
          destinationAccountId: riley,
          amount: amountOf(40),
          description: 'Dinner split',
        },
        key('dinner'),
      ),
    )
  ).body;
  await record(
    'return an instant payment',
    ledger.returnPayment(instant.id, 'R01', key('return-instant')),
  );
  await record(
    'an instant payment for more than is available',
    ledger.createPayment(
      {
        rail: 'instant',
        sourceAccountId: riley,
        destinationAccountId: jordan,
        amount: amountOf(500),
        description: 'Too generous',
      },
      key('too-generous'),
    ),
  );
  await record(
    'a payment that does not exist',
    ledger.settlePayment('00000000-0000-7000-8000-000000000000', key('nothing')),
  );

  // Effective dates and settlement runs.
  const mine = new Set([settlement, jordan, riley, euros]);
  const run = async (name, asOf) => {
    const result = await ledger.runSettlement(asOf);
    const batches = result.body.batches.filter((batch) => mine.has(batch.destinationAccountId));
    steps.push({
      name,
      status: result.status,
      replayed: false,
      body: {
        asOf: result.body.asOf,
        paymentsSettled: batches.reduce((sum, batch) => sum + batch.payments, 0),
        batches,
        failed: result.body.failed.filter((failure) => mine.has(failure.destinationAccountId)),
      },
    });
  };
  const ach = (from, to, dollars, description, effectiveDate) => ({
    rail: 'ach',
    sourceAccountId: from,
    destinationAccountId: to,
    amount: amountOf(dollars),
    description,
    ...(effectiveDate === undefined ? {} : { effectiveDate }),
  });

  await record(
    'an instant payment with an effective date',
    ledger.createPayment(
      {
        rail: 'instant',
        sourceAccountId: jordan,
        destinationAccountId: riley,
        amount: amountOf(1),
        description: 'Dated instant',
        effectiveDate: day(1),
      },
      key('dated-instant'),
    ),
  );
  const gas = (
    await record(
      'a payment due today',
      ledger.createPayment(ach(jordan, settlement, 30, 'Gas bill'), key('gas')),
    )
  ).body;
  await record(
    'another to the same account, from someone else',
    ledger.createPayment(ach(riley, settlement, 10, 'Phone bill', day(0)), key('phone')),
  );
  await record(
    'a payment dated in the past',
    ledger.createPayment(ach(jordan, settlement, 5, 'Overdue bill', day(-3)), key('overdue')),
  );
  await record(
    'a payment to a different account',
    ledger.createPayment(ach(jordan, riley, 5, 'Gift'), key('gift')),
  );
  await record(
    'a payment dated ahead',
    ledger.createPayment(ach(jordan, settlement, 50, 'Rent', day(10)), key('rent')),
  );
  await run('a settlement run', null);
  await run('a second run straight after', null);
  await run('a run for a later date', day(10));
  await record(
    'settle by hand a payment a run already settled',
    ledger.settlePayment(gas.id, key('settle-gas')),
  );
  await record(
    'return one payment out of a batch',
    ledger.returnPayment(gas.id, 'R01', key('return-gas')),
  );

  const accounts = (await ledger.listAccounts()).body.filter((account) => mine.has(account.id));
  const events = (await ledger.events(start)).body.items;
  const books = (await ledger.integrity()).body;

  return { steps, accounts, events, books };
}
