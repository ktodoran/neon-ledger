// The requests the console sends, each as a function of the ledger it is sent to.

/** A transaction of two entries: debit `from`, credit `to`. */
export const move =
  ({ from, to, amount, memo }, key) =>
  (ledger) =>
    ledger.postTransaction(
      {
        description: memo,
        entries: [
          { accountId: from, direction: 'debit', amount },
          { accountId: to, direction: 'credit', amount },
        ],
      },
      key,
    );

/** A payment. Only an ACH payment carries an effective date; an instant one settles now. */
export const pay =
  ({ rail, from, to, amount, memo, effectiveDate }, key) =>
  (ledger) =>
    ledger.createPayment(
      {
        rail,
        sourceAccountId: from,
        destinationAccountId: to,
        amount,
        description: memo,
        ...(rail === 'ach' && effectiveDate ? { effectiveDate } : {}),
      },
      key,
    );

/** Settles everything effective on or before `asOf`. */
export const runSettlement = (asOf) => (ledger) => ledger.runSettlement(asOf);

export const settle = (id, key) => (ledger) => ledger.settlePayment(id, key);
export const cancel = (id, key) => (ledger) => ledger.cancelPayment(id, key);
export const giveBack = (id, reason, key) => (ledger) => ledger.returnPayment(id, reason, key);
