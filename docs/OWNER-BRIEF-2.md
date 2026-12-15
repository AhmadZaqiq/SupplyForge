# Owner Brief 2 — two decisions, in plain language

*Written 2026-12-15. No technical background needed. Numbers are worked
through slowly. Words in bold are explained where they first appear.*

**The one-sentence version:** the system can now bill a customer and record
their payment, but it cannot yet cancel part of a bill (a "credit note"),
and most of Finance cannot be reached through the web address (HTTP) that
other programs use to talk to it. This brief asks you to decide both.

---

## Part 1 — Credit notes (FIN-025): cancelling part of a bill

**What is a credit note?** Sometimes we bill a customer 1,000, then agree
they should pay less — damaged goods, a returned item, a goodwill discount.
We do not edit the original bill (bills must stay exactly as issued). Instead
we add a second document, a **credit note**, that says "reduce what they owe
by 200". Three decisions are needed about how it behaves.

**Words:** the **open balance** is what the customer still owes on one bill.
**Exposure** is the total the customer owes us across all unpaid bills —
it is what we check before letting them order on credit.

### Example A — partly paid bill, then a credit note

- Bill issued: **1,000**. The customer owes 1,000 (open balance 1,000, exposure +1,000).
- Customer pays **600**, and we match that payment to this bill. Now: open balance **400**, exposure **400** for this bill. The bill's status label is "Partly paid".

Now we issue a credit note of **200** (say one item came back damaged).

**Decision 1 — what happens to the open balance?**
Open balance becomes 400 − 200 = **200**. Nobody disagrees with this part;
it is the whole point of a credit note. *No real choice here.*

**Decision 2 — what happens to the bill's status label ("Partly paid")?**

- **Option A (recommended): leave the label alone.** "Partly paid" describes
  cash received (600 of 1,000). The credit note is a separate fact, shown
  next to it. *Risk of choosing wrong:* none really — this is the honest label.
- **Option B: recalculate the label from the open balance.** If a later
  credit note wiped the balance to 0, the bill would flip to "Paid" even
  though only 600 cash ever arrived. *Risk:* the word "Paid" stops meaning
  "the money arrived". Reports and audits get confusing, and reversing a
  credit note would need the label to move backwards, which our rules forbid.

**Decision 3 — what happens to exposure (what the customer owes us overall)?**

- **Option A (recommended): reduce exposure by 200** (400 → 200 for this bill).
  The customer genuinely owes less, so their credit headroom comes back.
  *Risk if we don't:* the customer stays blocked from new orders as if they
  still owed 400. Annoying, and staff will ask for manual overrides.
- **Option B: leave exposure unchanged.** *Risk:* double-counting — the same
  200 sits in exposure even though we forgave it. The only benefit is paper
  simplicity, and it buys wrong numbers.

### Example B — fully paid bill, then a credit note

Same bill of **1,000**, but the customer already paid all **1,000**.
Open balance **0**, status "Paid", exposure back to **0** for this bill.

Now a credit note of **200** arrives (they returned goods after paying).

**Decision 4 — can a credit note be issued against a fully paid bill?**

- **Option A (recommended): yes.** The 200 cannot reduce the open balance
  (it is already 0, and a negative balance would be nonsense). Instead the
  200 becomes **customer credit** — money we owe them back, either refunded
  or used against their next bill. The bill stays "Paid". Exposure stays 0
  (it must **not** drop by 200 again — that would invent money). The total
  of all credit notes on this bill may never pass the bill total (1,000) —
  that cap already exists in the rules (FIN-CALC-13).
  *Risk:* someone could try to spend the same credit twice; we prevent that
  by tracking it as one balance that only goes down when used.
- **Option B: refuse credit notes on paid bills.** *Risk:* returns after
  payment are normal business. Staff would handle them outside the system,
  and the system would stop reflecting reality.
- **Option C: re-open the bill** (Paid → Partly paid). *Risk:* breaks the
  "statuses only move forward" rule and makes payment history hard to read.

### Example C — credit note bigger than what is still owed

Bill **1,000**, paid **600**, open balance **400**. Someone issues a credit
note of **500**.

**Decision 5 — what happens to the extra 100?**

- **Option A (recommended): refuse the whole credit note.** Nothing is
  recorded; staff issue a corrected one for 400 (and handle the extra 100
  separately if it is real). This matches the rule you already approved for
  payments ("reject the whole thing, record nothing"). *Risk:* slight
  inconvenience only.
- **Option B: accept 400 against the bill, park 100 as customer credit.**
  Flexible, but one action does two different things. *Risk:* confusion
  about where the 100 went; easier to misuse.
- **Option C: accept all 500 against the bill (balance −100).** **Never.**
  A negative amount owed hides mistakes and breaks every report that
  assumes balances are zero or more.

**My advice on Part 1:** approve Option A in decisions 2, 3, 4 and 5 — i.e.
credit notes reduce the open balance, never change the status label, reduce
exposure when applied to an unpaid balance, are allowed on paid bills as
customer credit, and are refused whole when they exceed what is still owed
(or the bill total, cumulatively).

---

## Part 2 — B-12: who may use Finance over the web (HTTP)

**What is HTTP here?** Other programs (a future screen, a phone app, another
system) talk to us by sending requests to web addresses. Fulfilment and
Shipping already answer at such addresses. **Finance and Inbound do not** —
their insides work, but there is no door on the outside. B-12 is the decision
that hangs the door and says who gets a key.

**What keys exist today?** The system already has 11 named roles, for
example: Company Administrator (full access), Company Executive,
Branch Manager, Accountant, Warehouse Manager, Warehouse Operator,
Sales Representative, Procurement Manager/Officer, Quality Inspector,
Integration Client (for other programs). Finance already has named
permissions in code — record a payment, match a payment to bills, approve an
invoice, create/apply/cancel a credit note, and so on. What is missing is
only the list that says **which role gets which permission**, plus the
outside doors themselves.

**What is waiting behind this door?**

- **Finance:** create/process/retry/skip a customer invoice; record, match
  and reverse a customer payment; supplier bills and supplier payments;
  check a customer's credit exposure. (Credit-note doors would be added
  when Part 1 is built.)
- **Inbound:** receiving goods and the related supplier-return doors
  (the A2 work list item "B5 HTTP endpoints").

**Options:**

- **Option A: open the door now with a role list.** Administrator gets
  everything; Accountant gets the Finance permissions; warehouse roles get
  the Inbound permissions. *Benefit:* Finance and Inbound become usable and
  testable end-to-end. *Risk:* if the list is wrong, the wrong people can
  move money — but every action is still checked and written to the audit log.
- **Option B: open the door for Administrators only, widen later.** This is
  exactly what we did for Fulfilment and Shipping, so it is proven.
  *Benefit:* fastest and safest first step. *Risk:* your accountant still
  cannot use it day-to-day until we widen it — a second small decision later.
- **Option C: keep the door closed.** *Benefit:* none, beyond postponement.
  *Risk:* Finance stays a demo that only programmers can touch; every month
  of delay makes the eventual role list harder to reconstruct.

**My advice on Part 2:** Option B now (Administrators only, the proven
pattern), with Option A's wider list as a follow-up decision once you have
seen it working. If you prefer your accountant to use it immediately, choose
Option A — but choose it consciously, role by role.

---

## Part 3 — Which to decide first?

**Decide Part 1 (credit notes) first.** Three reasons:

1. It is the only one of the two that changes money numbers. The web-door
   decision (Part 2) changes who may press buttons, not the amounts.
2. Credit-note doors belong in the Part 2 role list. Deciding the role list
   first means deciding it twice — once without credit notes, once with.
3. Part 1's answers above are mostly "the sensible option", so approving the
   FIN-025 slice (build it in three small steps, service level only, web
   door later) unblocks real work immediately. Part 2 can then include the
   finished credit-note doors in one go.

**Suggested order:** today — approve Part 1 Option A set and the FIN-025
build; next — approve Part 2 Option B (administrator-only door) so Finance
becomes reachable while credit notes are being built.
