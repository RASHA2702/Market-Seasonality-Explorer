-- Rupee settlement (milestone M9), first part: the states a payment made in crypto passes through when the merchant is paid
-- in rupees. The customer's stablecoin is SOLD for rupees, the payout is sent (PAYOUT_INITIATED), and the network either
-- confirms it (COMPLETED) or it fails (PAYOUT_FAILED) and is tried again. A payment can be given up on (FAILED) after the
-- sale or after a failed payout, never while a payout is still unconfirmed: the money may already be on its way.
--
-- Only the state machine changes here. Storing a payment settled in rupees (its figures, its sale and its payout) comes with
-- a later migration; until then the payments table still refuses anything but stablecoin settlement. One transaction;
-- records itself in ops.schema_migration. A test compares the tables with CryptoPaymentOrder's, so they cannot drift apart.

BEGIN;

INSERT INTO gateway.crypto_payment_status (status, is_terminal) VALUES
    ('SOLD', FALSE),
    ('PAYOUT_INITIATED', FALSE),
    ('PAYOUT_FAILED', FALSE);

INSERT INTO gateway.crypto_payment_transition (from_status, to_status) VALUES
    ('READY_TO_SETTLE', 'SOLD'),
    ('SOLD', 'PAYOUT_INITIATED'),
    ('SOLD', 'FAILED'),
    ('PAYOUT_INITIATED', 'COMPLETED'),
    ('PAYOUT_INITIATED', 'PAYOUT_FAILED'),
    ('PAYOUT_FAILED', 'PAYOUT_INITIATED'),
    ('PAYOUT_FAILED', 'FAILED');

INSERT INTO ops.schema_migration (version) VALUES ('018_rupee_payment_states');

COMMIT;
