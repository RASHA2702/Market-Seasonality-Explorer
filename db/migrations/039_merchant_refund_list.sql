-- The merchant's dashboard (milestone M6, fourth part): a merchant reads its refunds of all its payments, newest first, a page at a time.
-- One index; no rule or data changes. One transaction; records itself in ops.schema_migration.

BEGIN;

CREATE INDEX ix_merchant_refund_client_recent ON gateway.merchant_refund (client_id, created_at DESC, refund_id DESC);

INSERT INTO ops.schema_migration (version) VALUES ('039_merchant_refund_list');

COMMIT;
