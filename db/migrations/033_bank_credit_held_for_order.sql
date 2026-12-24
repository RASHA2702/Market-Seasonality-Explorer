-- Netbanking and bank transfer (milestone M5), third part: a customer's page tells them about money that arrived for their order
-- and pays nothing (it is being sent back, or was sent back), so the latest such credit of an order is looked up by it. One
-- index; no rule or data changes. One transaction; records itself in ops.schema_migration.

BEGIN;

CREATE INDEX ix_bank_credit_held_for_order ON gateway.bank_credit (order_id, received_at, credit_id)
    WHERE status IN ('TO_RETURN', 'RETURNED');

INSERT INTO ops.schema_migration (version) VALUES ('033_bank_credit_held_for_order');

COMMIT;
