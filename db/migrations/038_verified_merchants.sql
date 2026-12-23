-- Only a merchant whose business is verified takes payments, or gets the higher limits (milestone M6). One transaction; records itself in
-- ops.schema_migration.
--
-- Merchants that are active, or on the higher limits, already stay so: the rule is for the step into either. One of them that is
-- suspended comes back only with a verified business.

BEGIN;

-- The guard of 034 with one rule more. The function must stay VOLATILE, which is the default: each of its queries then sees what was
-- committed before it ran. An approval that is being taken back locks the merchant's row (037), so this change waits for it, and must
-- then find the business as it was left and not as it was when the change began.
CREATE OR REPLACE FUNCTION gateway.guard_merchant() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        IF NEW.status <> 'ONBOARDING' OR NEW.tier <> 'STANDARD' OR NEW.row_version <> 1 THEN
            RAISE EXCEPTION 'merchant % must start onboarding, on the standard limits', NEW.client_id USING ERRCODE = 'LG004';
        END IF;
        RETURN NEW;
    END IF;
    IF NEW.client_id <> OLD.client_id OR NEW.opened_at <> OLD.opened_at THEN
        RAISE EXCEPTION 'merchant %: its ID and when it was opened cannot change', OLD.client_id USING ERRCODE = 'LG004';
    END IF;
    IF NEW.status <> OLD.status
       AND (OLD.status, NEW.status) NOT IN (('ONBOARDING', 'ACTIVE'), ('ACTIVE', 'SUSPENDED'), ('SUSPENDED', 'ACTIVE')) THEN
        RAISE EXCEPTION 'merchant % cannot go from % to %', OLD.client_id, OLD.status, NEW.status USING ERRCODE = 'LG004';
    END IF;
    IF NEW.row_version <> OLD.row_version + 1 THEN
        RAISE EXCEPTION 'merchant %: every change moves its version by one', OLD.client_id USING ERRCODE = 'LG004';
    END IF;
    IF ((NEW.status = 'ACTIVE' AND OLD.status <> 'ACTIVE') OR (NEW.tier <> 'STANDARD' AND NEW.tier <> OLD.tier))
       AND NOT EXISTS (SELECT FROM gateway.merchant_business_check WHERE client_id = NEW.client_id AND status = 'APPROVED') THEN
        RAISE EXCEPTION 'merchant %: its business must be verified first', OLD.client_id USING ERRCODE = 'LG004';
    END IF;
    RETURN NEW;
END $$;

INSERT INTO ops.schema_migration (version) VALUES ('038_verified_merchants');

COMMIT;
