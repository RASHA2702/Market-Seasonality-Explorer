-- Rupee settlement (milestone M9), third part: a person's decisions on a payout of rupees that waits for one. A payout that failed
-- can be sent again (RETRY_PAYOUT), and a payout can be sent to another of the merchant's destinations (REDIRECT_PAYOUT); each is a
-- review action with who decided and why. Where a payment is paid out may now change, but only that way: from a sold payment or a
-- failed payout, to an approved destination of the same merchant and of the same kind. Everything else in the quote stays fixed.
-- One transaction; records itself in ops.schema_migration.

BEGIN;

ALTER TABLE gateway.crypto_payment_review_action DROP CONSTRAINT crypto_payment_review_action_action_check;
ALTER TABLE gateway.crypto_payment_review_action ADD CONSTRAINT ck_crypto_review_action CHECK (
    action IN ('APPROVE', 'REJECT', 'FREEZE_AND_REPORT', 'RELEASE_FOR_REFUND', 'RETRY_PAYOUT', 'REDIRECT_PAYOUT'));

CREATE OR REPLACE FUNCTION gateway.guard_crypto_payment_terms() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    old_kind TEXT;
    new_kind TEXT;
    new_status TEXT;
BEGIN
    IF (NEW.client_id, NEW.customer_id, NEW.merchant_address, NEW.price_asset_key, NEW.price_amount, NEW.pay_asset_key,
        NEW.pay_amount, NEW.market_rate, NEW.settlement_kind, NEW.service_fee, NEW.gst_amount, NEW.network_fee,
        NEW.settlement_amount, NEW.spread, NEW.payout_fee, NEW.payout_rail, NEW.pivot_amount,
        NEW.pivot_asset_key, NEW.price_path, NEW.pricing_policy_version, NEW.quote_created_at, NEW.pay_by, NEW.created_at)
       IS DISTINCT FROM
       (OLD.client_id, OLD.customer_id, OLD.merchant_address, OLD.price_asset_key, OLD.price_amount, OLD.pay_asset_key,
        OLD.pay_amount, OLD.market_rate, OLD.settlement_kind, OLD.service_fee, OLD.gst_amount, OLD.network_fee,
        OLD.settlement_amount, OLD.spread, OLD.payout_fee, OLD.payout_rail, OLD.pivot_amount,
        OLD.pivot_asset_key, OLD.price_path, OLD.pricing_policy_version, OLD.quote_created_at, OLD.pay_by, OLD.created_at) THEN
        RAISE EXCEPTION 'crypto payment %: its quote cannot change', OLD.payment_id USING ERRCODE = 'LG004';
    END IF;

    -- Where the payout goes changes only by a person's decision on a payout that waits for one: from a sold payment or a failed
    -- payout, to another approved destination of the same merchant (the reference to the destination says whose) and of the same
    -- kind, since the quoted network pays into one kind only. No destination at all has no kind, so it is refused too.
    IF NEW.payout_destination_id IS DISTINCT FROM OLD.payout_destination_id THEN
        IF OLD.status NOT IN ('SOLD', 'PAYOUT_FAILED') THEN
            RAISE EXCEPTION 'crypto payment %: its payout can be sent elsewhere only while it waits for a person', OLD.payment_id
                USING ERRCODE = 'LG004';
        END IF;

        SELECT kind INTO old_kind FROM gateway.payout_destination WHERE destination_id = OLD.payout_destination_id;
        SELECT kind, status INTO new_kind, new_status FROM gateway.payout_destination WHERE destination_id = NEW.payout_destination_id;
        IF new_kind IS DISTINCT FROM old_kind OR new_status IS DISTINCT FROM 'APPROVED' THEN
            RAISE EXCEPTION 'crypto payment %: a payout is sent only to an approved destination of the same kind', OLD.payment_id
                USING ERRCODE = 'LG004';
        END IF;
    END IF;

    IF OLD.sale_execution_id IS NOT NULL
       AND (NEW.sale_provider, NEW.sale_execution_id, NEW.sale_proceeds, NEW.sale_rate, NEW.sold_at)
           IS DISTINCT FROM (OLD.sale_provider, OLD.sale_execution_id, OLD.sale_proceeds, OLD.sale_rate, OLD.sold_at) THEN
        RAISE EXCEPTION 'crypto payment %: its sale cannot change', OLD.payment_id USING ERRCODE = 'LG004';
    END IF;

    RETURN NEW;
END $$;

INSERT INTO ops.schema_migration (version) VALUES ('021_payout_decisions');

COMMIT;
