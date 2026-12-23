-- Regression checks for db/migrations/039_merchant_refund_list.sql. Requires migrations 001-039.
-- Runs in one transaction and rolls back; raises an exception on the first broken expectation.

BEGIN;

DO $test$
BEGIN
    -- The page of a merchant's refunds is read by merchant, newest first, and those of one moment by their identifier.
    IF NOT EXISTS (SELECT 1 FROM pg_indexes
                    WHERE schemaname = 'gateway' AND tablename = 'merchant_refund' AND indexname = 'ix_merchant_refund_client_recent'
                      AND indexdef LIKE '%USING btree (client_id, created_at DESC, refund_id DESC)') THEN
        RAISE EXCEPTION 'FAILED: a merchant''s refunds, newest first, have no index of their own';
    END IF;
    RAISE NOTICE 'ok: a merchant''s refunds of all its payments, newest first, are indexed';
END
$test$;

ROLLBACK;
