-- Rupee settlement (milestone M9), second part: storing a payment whose merchant is paid in rupees. Its figures (the spread,
-- the fee, the GST on it, the payout network's charge and the merchant's share, adding up to the price exactly), the bank
-- account or UPI address of its own merchant it is paid into, the sale of the customer's stablecoin, and every payout sent for
-- it, the failed ones included. One transaction; records itself in ops.schema_migration.
--
-- What a payment's quote says (the price, its figures and where the merchant is paid) can no longer change once stored: the
-- merchant's share is fixed when the customer is given the price. A sale, once recorded, never changes either.

BEGIN;

-- 1. How the merchant is paid: in the stablecoin the customer sent (as before), or in rupees. Each kind has its own figures,
--    and they must add up: the stablecoin's to what the customer sends, the rupees' to the price.
ALTER TABLE gateway.crypto_payment DROP CONSTRAINT crypto_payment_settlement_kind_check;
ALTER TABLE gateway.crypto_payment DROP CONSTRAINT ck_crypto_payment_adds_up;

-- A destination belongs to one merchant. A payment names the pair, so it can only ever name a destination of its own merchant.
ALTER TABLE gateway.payout_destination ADD CONSTRAINT uq_payout_destination_owner UNIQUE (destination_id, client_id);

ALTER TABLE gateway.crypto_payment
    ADD COLUMN spread NUMERIC(38, 18) CHECK (spread >= 0),
    ADD COLUMN payout_fee NUMERIC(38, 18) CHECK (payout_fee >= 0),
    ADD COLUMN payout_rail TEXT CHECK (payout_rail IN ('UPI', 'IMPS', 'NEFT', 'RTGS')),
    ADD COLUMN payout_destination_id UUID,
    -- The sale of everything the customer sent (pay_amount), for rupees, on an exchange.
    ADD COLUMN sale_provider TEXT CHECK (btrim(sale_provider) <> '' AND length(sale_provider) <= 64),
    ADD COLUMN sale_execution_id TEXT CHECK (btrim(sale_execution_id) <> '' AND length(sale_execution_id) <= 128),
    ADD COLUMN sale_proceeds NUMERIC(38, 18) CHECK (sale_proceeds > 0),
    -- Rupees for one unit of the stablecoin. Unconstrained NUMERIC, like the market rate.
    ADD COLUMN sale_rate NUMERIC CHECK (sale_rate > 0),
    ADD COLUMN sold_at TIMESTAMPTZ,
    ADD CONSTRAINT ck_crypto_payment_settlement_kind CHECK (settlement_kind IN ('STABLECOIN', 'RUPEES')),
    ADD CONSTRAINT ck_crypto_payment_stablecoin_terms CHECK (settlement_kind <> 'STABLECOIN' OR (
        spread IS NULL AND payout_fee IS NULL AND payout_rail IS NULL AND payout_destination_id IS NULL
        AND btrim(merchant_address) <> ''
        AND pay_amount = service_fee + gst_amount + network_fee + settlement_amount)),
    -- Paid in rupees: the price is in rupees, nothing is sent on the chain to the merchant (no wallet, no network fee), and the
    -- spread, the fee, the GST, the payout network's charge and the merchant's share make up the price.
    ADD CONSTRAINT ck_crypto_payment_rupee_terms CHECK (settlement_kind <> 'RUPEES' OR (
        spread IS NOT NULL AND payout_fee IS NOT NULL AND payout_rail IS NOT NULL AND payout_destination_id IS NOT NULL
        AND merchant_address = '' AND network_fee = 0 AND price_asset_key = 'INR'
        AND settlement_transfer IS NULL
        AND price_amount = spread + service_fee + gst_amount + payout_fee + settlement_amount)),
    ADD CONSTRAINT fk_crypto_payment_payout_destination FOREIGN KEY (payout_destination_id, client_id)
        REFERENCES gateway.payout_destination (destination_id, client_id),
    ADD CONSTRAINT ck_crypto_payment_sale_complete CHECK (
        (sale_execution_id IS NULL) = (sale_provider IS NULL) AND (sale_execution_id IS NULL) = (sale_proceeds IS NULL)
        AND (sale_execution_id IS NULL) = (sale_rate IS NULL) AND (sale_execution_id IS NULL) = (sold_at IS NULL)),
    ADD CONSTRAINT ck_crypto_payment_sale_for_rupees CHECK (sale_execution_id IS NULL OR settlement_kind = 'RUPEES'),
    -- Nothing is paid out before the stablecoin is sold, and a payment paid in rupees is not complete without its sale.
    ADD CONSTRAINT ck_crypto_payment_sold_first CHECK (sale_execution_id IS NOT NULL OR NOT (
        status IN ('SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED') OR (settlement_kind = 'RUPEES' AND status = 'COMPLETED'))),
    -- An exchange's trade sells one payment's crypto only.
    ADD CONSTRAINT uq_crypto_payment_sale UNIQUE (sale_provider, sale_execution_id);

CREATE INDEX ix_crypto_payment_payout_destination ON gateway.crypto_payment (payout_destination_id) WHERE payout_destination_id IS NOT NULL;

-- What the sweep looks at now includes the steps of paying a merchant in rupees.
DROP INDEX gateway.ix_crypto_payment_actionable;
CREATE INDEX ix_crypto_payment_actionable ON gateway.crypto_payment (status, updated_at)
    WHERE status IN ('AWAITING_DEPOSIT', 'CONFIRMING', 'RECEIVED', 'READY_TO_SETTLE', 'SETTLEMENT_SENT', 'REFUND_PENDING', 'EXPIRED',
                     'SOLD', 'PAYOUT_INITIATED', 'PAYOUT_FAILED');

-- 2. The quote cannot change once stored, and a sale cannot change once recorded. Only the payment's progress is updated.
CREATE FUNCTION gateway.guard_crypto_payment_terms() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.client_id, NEW.customer_id, NEW.merchant_address, NEW.price_asset_key, NEW.price_amount, NEW.pay_asset_key,
        NEW.pay_amount, NEW.market_rate, NEW.settlement_kind, NEW.service_fee, NEW.gst_amount, NEW.network_fee,
        NEW.settlement_amount, NEW.spread, NEW.payout_fee, NEW.payout_rail, NEW.payout_destination_id, NEW.pivot_amount,
        NEW.pivot_asset_key, NEW.price_path, NEW.pricing_policy_version, NEW.quote_created_at, NEW.pay_by, NEW.created_at)
       IS DISTINCT FROM
       (OLD.client_id, OLD.customer_id, OLD.merchant_address, OLD.price_asset_key, OLD.price_amount, OLD.pay_asset_key,
        OLD.pay_amount, OLD.market_rate, OLD.settlement_kind, OLD.service_fee, OLD.gst_amount, OLD.network_fee,
        OLD.settlement_amount, OLD.spread, OLD.payout_fee, OLD.payout_rail, OLD.payout_destination_id, OLD.pivot_amount,
        OLD.pivot_asset_key, OLD.price_path, OLD.pricing_policy_version, OLD.quote_created_at, OLD.pay_by, OLD.created_at) THEN
        RAISE EXCEPTION 'crypto payment %: its quote cannot change', OLD.payment_id USING ERRCODE = 'LG004';
    END IF;

    IF OLD.sale_execution_id IS NOT NULL
       AND (NEW.sale_provider, NEW.sale_execution_id, NEW.sale_proceeds, NEW.sale_rate, NEW.sold_at)
           IS DISTINCT FROM (OLD.sale_provider, OLD.sale_execution_id, OLD.sale_proceeds, OLD.sale_rate, OLD.sold_at) THEN
        RAISE EXCEPTION 'crypto payment %: its sale cannot change', OLD.payment_id USING ERRCODE = 'LG004';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER crypto_payment_terms_guard BEFORE UPDATE ON gateway.crypto_payment
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_crypto_payment_terms();

-- 3. Every payout sent for a payment, numbered in order: what was sent, over which network, to which destination (in a form safe
--    to show) and when the network confirmed it. A failed payout stays, with the network's own reference, so it can be checked
--    against the network's records. Only the confirmation of the latest payout is ever added, once.
CREATE TABLE gateway.crypto_payment_payout (
    payment_id UUID NOT NULL REFERENCES gateway.crypto_payment (payment_id),
    attempt INTEGER NOT NULL CHECK (attempt >= 1),
    provider TEXT NOT NULL CHECK (btrim(provider) <> '' AND length(provider) <= 64),
    reference TEXT NOT NULL CHECK (btrim(reference) <> '' AND length(reference) <= 128),
    rail TEXT NOT NULL CHECK (rail IN ('UPI', 'IMPS', 'NEFT', 'RTGS')),
    amount NUMERIC(38, 18) NOT NULL CHECK (amount > 0),
    network_fee_paid NUMERIC(38, 18) NOT NULL CHECK (network_fee_paid >= 0),
    destination_label TEXT NOT NULL
        CHECK (btrim(destination_label) <> '' AND length(destination_label) <= 100 AND destination_label !~ '[0-9]{5}'),
    initiated_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ,
    PRIMARY KEY (payment_id, attempt),
    -- A network's reference names one payout.
    CONSTRAINT uq_crypto_payment_payout_reference UNIQUE (provider, reference),
    CONSTRAINT ck_crypto_payment_payout_times CHECK (completed_at IS NULL OR completed_at >= initiated_at)
);

-- A payment is paid out once: at most one of its payouts is ever confirmed.
CREATE UNIQUE INDEX uq_crypto_payment_payout_completed ON gateway.crypto_payment_payout (payment_id) WHERE completed_at IS NOT NULL;

-- A payout is of a sold payment paid in rupees, exactly the merchant's share over the network the quote chose, numbered after
-- the one before it, and never sent once a payout has been confirmed.
CREATE FUNCTION gateway.assert_crypto_payment_payout_fits() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    payment RECORD;
    previous INTEGER;
BEGIN
    SELECT settlement_amount, payout_rail, sale_execution_id INTO payment
      FROM gateway.crypto_payment
     WHERE payment_id = NEW.payment_id;

    -- Only a payment paid in rupees is ever sold (the table says so), so a sale is all there is to check.
    IF payment.sale_execution_id IS NULL THEN
        RAISE EXCEPTION 'crypto payment % has not been sold for rupees, so nothing is paid out for it', NEW.payment_id
            USING ERRCODE = 'LG004';
    END IF;

    IF NEW.amount <> payment.settlement_amount OR NEW.rail <> payment.payout_rail THEN
        RAISE EXCEPTION 'payout % of crypto payment % is not the merchant''s share over the network the quote chose', NEW.attempt, NEW.payment_id
            USING ERRCODE = 'LG004';
    END IF;

    SELECT max(attempt) INTO previous FROM gateway.crypto_payment_payout WHERE payment_id = NEW.payment_id;
    IF NEW.attempt <> coalesce(previous, 0) + 1 THEN
        RAISE EXCEPTION 'payout % of crypto payment % does not follow the one before it', NEW.attempt, NEW.payment_id
            USING ERRCODE = 'LG004';
    END IF;

    IF EXISTS (SELECT 1 FROM gateway.crypto_payment_payout WHERE payment_id = NEW.payment_id AND completed_at IS NOT NULL) THEN
        RAISE EXCEPTION 'crypto payment % has already been paid out', NEW.payment_id USING ERRCODE = 'LG004';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER crypto_payment_payout_fits BEFORE INSERT ON gateway.crypto_payment_payout
    FOR EACH ROW EXECUTE FUNCTION gateway.assert_crypto_payment_payout_fits();

CREATE FUNCTION gateway.guard_crypto_payment_payout() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF (NEW.payment_id, NEW.attempt, NEW.provider, NEW.reference, NEW.rail, NEW.amount, NEW.network_fee_paid, NEW.destination_label,
        NEW.initiated_at)
       IS DISTINCT FROM
       (OLD.payment_id, OLD.attempt, OLD.provider, OLD.reference, OLD.rail, OLD.amount, OLD.network_fee_paid, OLD.destination_label,
        OLD.initiated_at)
       OR OLD.completed_at IS NOT NULL OR NEW.completed_at IS NULL THEN
        RAISE EXCEPTION 'payout % of crypto payment %: only its confirmation can be added, once', OLD.attempt, OLD.payment_id
            USING ERRCODE = 'LG004';
    END IF;

    IF EXISTS (SELECT 1 FROM gateway.crypto_payment_payout WHERE payment_id = OLD.payment_id AND attempt > OLD.attempt) THEN
        RAISE EXCEPTION 'payout % of crypto payment % was followed by another, so it cannot be confirmed', OLD.attempt, OLD.payment_id
            USING ERRCODE = 'LG004';
    END IF;

    RETURN NEW;
END $$;

CREATE TRIGGER crypto_payment_payout_guard BEFORE UPDATE ON gateway.crypto_payment_payout
    FOR EACH ROW EXECUTE FUNCTION gateway.guard_crypto_payment_payout();
CREATE TRIGGER crypto_payment_payout_no_delete BEFORE DELETE ON gateway.crypto_payment_payout
    FOR EACH ROW EXECUTE FUNCTION ops.reject_history_change();
CREATE TRIGGER crypto_payment_payout_no_truncate BEFORE TRUNCATE ON gateway.crypto_payment_payout
    FOR EACH STATEMENT EXECUTE FUNCTION ops.reject_history_change();

INSERT INTO ops.schema_migration (version) VALUES ('020_rupee_payments');

COMMIT;
