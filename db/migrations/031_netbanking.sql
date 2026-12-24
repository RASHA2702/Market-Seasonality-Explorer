-- Netbanking and bank transfer (milestone M5), first part: netbanking. A payment attempt may now be made by netbanking, and may wait for
-- the customer to approve it at their own bank. All that is kept of a netbanking payment is the name of the bank, as the instrument's label:
-- no brand, no last digits and no issuing country (that last was already so, for anything but a card), and never a bank login, which the
-- customer enters only at their own bank. Only a netbanking payment waits for a bank's approval. The attempts already stored are unchanged.
-- One transaction; records itself in ops.schema_migration.

BEGIN;

ALTER TABLE gateway.payment_attempt
    DROP CONSTRAINT payment_attempt_method_check,
    DROP CONSTRAINT payment_attempt_challenge_kind_check,
    ADD CONSTRAINT payment_attempt_method_check CHECK (method IN ('CARD', 'UPI', 'NETBANKING')),
    ADD CONSTRAINT payment_attempt_challenge_kind_check CHECK (challenge_kind IN ('OTP', 'UPI_APPROVAL', 'BANK_APPROVAL')),
    ADD CONSTRAINT ck_payment_attempt_netbanking_is_a_bank_name CHECK (method <> 'NETBANKING' OR (instrument_brand IS NULL AND instrument_last4 IS NULL)),
    ADD CONSTRAINT ck_payment_attempt_bank_approval_is_netbanking CHECK (challenge_kind IS DISTINCT FROM 'BANK_APPROVAL' OR method = 'NETBANKING');

INSERT INTO ops.schema_migration (version) VALUES ('031_netbanking');

COMMIT;
