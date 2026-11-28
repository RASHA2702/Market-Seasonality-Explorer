-- The risk rules look up, for every payment a customer starts, how often this card or UPI address was tried and what the
-- merchant has taken lately. These indexes keep those two look-ups cheap however many attempts the table holds. One
-- transaction.

BEGIN;

CREATE INDEX ix_payment_attempt_instrument ON gateway.payment_attempt (method, instrument_label, created_at);
CREATE INDEX ix_payment_attempt_client_recent ON gateway.payment_attempt (client_id, created_at);

INSERT INTO ops.schema_migration (version) VALUES ('016_payment_attempt_risk_indexes');

COMMIT;
