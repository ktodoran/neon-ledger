import { useId, useState } from 'react';
import { cancel, giveBack, runSettlement, settle } from '../actions.js';
import { formatDay, todayUtc } from '../lib/dates.js';
import { newKey } from '../lib/keys.js';
import { formatMoney } from '../lib/money.js';
import { describePayment, describeRun, nameOf, outcomeOf, succeeded } from '../outcome.js';
import { Outcome } from './Outcome.jsx';
import { Panel } from './Panel.jsx';

// What the console sends when a payment is returned: the ACH code for
// insufficient funds, the most common reason a debit comes back.
const RETURN_REASON = 'R01';

const STATUS = {
  pending: { tone: 'held', label: () => 'Pending' },
  settled: { tone: 'good', label: () => 'Settled' },
  canceled: { tone: 'quiet', label: () => 'Canceled' },
  returned: { tone: 'warn', label: (payment) => `Returned · ${payment.returnReason}` },
};

export function StatusChip({ payment }) {
  const { tone, label } = STATUS[payment.status];
  return (
    <span className={`chip chip-${tone}`}>
      <span className="dot" aria-hidden="true" />
      {label(payment)}
    </span>
  );
}

/** For a pending payment, when a settlement run will take it. */
function Due({ payment }) {
  if (payment.status !== 'pending') return null;
  return (
    <span className="due">
      {payment.effectiveDate > todayUtc() ? `Due ${formatDay(payment.effectiveDate)}` : 'Due now'}
    </span>
  );
}

export function Payments({ store, accounts, payments, busy, act }) {
  const asOfId = useId();
  const [outcome, setOutcome] = useState(null);
  const [asOf, setAsOf] = useState(todayUtc());

  async function settleDue() {
    const result = await act(() => store.run(runSettlement(asOf === '' ? todayUtc() : asOf)));
    const after = store.getSnapshot().accounts;
    setOutcome(succeeded(result) ? describeRun(result.body, after) : outcomeOf(result, after, ''));
  }

  async function send(request) {
    const result = await act(() => store.run(request));
    const after = store.getSnapshot().accounts;
    const described = succeeded(result) ? describePayment(result.body, after) : {};
    setOutcome(outcomeOf(result, after, described.message, described.tone));
  }

  function actionsFor(payment) {
    const about = payment.description;
    if (payment.status === 'pending') {
      return (
        <>
          <button
            type="button"
            className="btn btn-outline btn-small"
            disabled={busy}
            aria-label={`Settle now: ${about}`}
            onClick={() => send(settle(payment.id, newKey('settle')))}
          >
            Settle
          </button>
          <button
            type="button"
            className="btn btn-quiet btn-small"
            disabled={busy}
            aria-label={`Cancel ${about}`}
            onClick={() => send(cancel(payment.id, newKey('cancel')))}
          >
            Cancel
          </button>
        </>
      );
    }
    if (payment.status === 'settled' && payment.rail === 'ach') {
      return (
        <button
          type="button"
          className="btn btn-outline btn-small"
          disabled={busy}
          aria-label={`Return ${about} as ${RETURN_REASON}`}
          onClick={() => send(giveBack(payment.id, RETURN_REASON, newKey('return')))}
        >
          Return
        </button>
      );
    }
    return <span className="final">Final</span>;
  }

  return (
    <Panel
      title="Payments"
      note="A payment only moves forward: pending, then settled or canceled. A settled ACH payment can come back."
      className="payments"
    >
      <form
        className="settlement-run"
        onSubmit={(event) => {
          event.preventDefault();
          void settleDue();
        }}
      >
        <p>
          A settlement run settles every pending payment whose effective date has come, in one
          transaction per receiving account.
        </p>
        <div className="settlement-run-controls">
          <div className="field">
            <label htmlFor={asOfId}>Effective on or before (UTC)</label>
            <input
              id={asOfId}
              type="date"
              value={asOf}
              onChange={(event) => setAsOf(event.target.value)}
            />
          </div>
          <button type="submit" className="btn btn-outline" disabled={busy}>
            Run settlement
          </button>
        </div>
      </form>
      {payments.length === 0 ? (
        <p className="empty">No payments yet. Create one above, or take the tour.</p>
      ) : (
        <div className="table-wrap">
          <table className="payments-table">
            <thead>
              <tr>
                <th scope="col">Payment</th>
                <th scope="col" className="num">
                  Amount
                </th>
                <th scope="col">Status</th>
                <th scope="col">Next</th>
              </tr>
            </thead>
            <tbody>
              {payments.map((payment) => (
                <tr key={payment.id}>
                  <th scope="row">
                    <span className="payment-name">{payment.description}</span>
                    <span className="payment-route">
                      {payment.rail === 'ach' ? 'ACH' : 'Instant'} ·{' '}
                      {nameOf(accounts, payment.sourceAccountId)} to{' '}
                      {nameOf(accounts, payment.destinationAccountId)}
                    </span>
                  </th>
                  <td data-label="Amount" className="num amount">
                    {formatMoney(payment.amount, payment.currency)}
                  </td>
                  <td data-label="Status">
                    <StatusChip payment={payment} />
                    <Due payment={payment} />
                  </td>
                  <td data-label="Next">
                    <div className="row row-tight">{actionsFor(payment)}</div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      <Outcome outcome={outcome} />
    </Panel>
  );
}
