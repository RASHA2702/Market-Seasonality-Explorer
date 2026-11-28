-- GST on the gateway's service fee (a working assumption pending the accountant: charged on top of the fee, so it is
-- taken from the amount that is converted). A quote keeps it as its own figure, so every order shows the fee and the GST
-- as separate lines. Quotes made before this migration carry none. One transaction.

BEGIN;

ALTER TABLE gateway.quote
    ADD COLUMN gst_amount NUMERIC(38, 18) NOT NULL DEFAULT 0 CHECK (gst_amount >= 0);

ALTER TABLE gateway.quote DROP CONSTRAINT ck_quote_source_adds_up;
ALTER TABLE gateway.quote
    ADD CONSTRAINT ck_quote_source_adds_up CHECK (source_amount = service_fee + gst_amount + net_source_amount);

INSERT INTO ops.schema_migration (version) VALUES ('015_quote_gst');

COMMIT;
